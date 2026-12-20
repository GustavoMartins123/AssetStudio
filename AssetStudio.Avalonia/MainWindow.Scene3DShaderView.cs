#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;

namespace AssetStudio.Avalonia;

public partial class MainWindow
{
    internal const int Scene3DShaderViewIntervalMs = 16;
    internal const int Scene3DShaderStreamingRedrawIntervalMs = 150;
    internal const int Scene3DShaderMaterialUploadBatchSize = 16;
    internal const int Scene3DShaderMeshUploadBatchSize = 32;
    private const int Scene3DShaderMaxInFlightMaterialBatches = 4;
    internal static readonly DispatcherPriority Scene3DShaderWaveCompletionPriority = DispatcherPriority.Normal;
    private const int Scene3DShaderPrepWaveLimit = 24;
    private const int Scene3DShaderMeshWaveLimit = 96;
    private const int Scene3DShaderMaxMultiSliceSourceMeshesPerWave = 6;
    private const int Scene3DShaderWaveSoftSliceBudget = 512;
    private const int Scene3DShaderStatusThrottleMs = 250;
    private const int Scene3DShaderAnimatedIdleIntervalMs = 33;
    private const int Scene3DShaderMaxLoggedWarningsPerSession = 12;
    private const int Scene3DShaderMaxSilentSharedBusyFrames = 8;
    private const long Scene3DShaderMaxPendingFastMeshBytes = 64L * 1024 * 1024;
    private const long Scene3DShaderWaveLohTrimAllocationIntervalBytes = 512L * 1024 * 1024;
    private PreviewGpuSurface? _sceneGpuSurface;
    private Task? _sceneGpuSurfaceInitialization;
    private ShaderPreviewBackendKind? _sceneGpuSurfaceBackend;

    internal enum Scene3DShaderAssetState { Pending, Ready, Unsupported, InvalidTexture }
    internal enum Scene3DShaderMeshTier { None, FastUploaded, FullReady, Unsupported, CompactOnly }

    private sealed class Scene3DShaderDeviceInitializationException(string message, Exception innerException)
        : InvalidOperationException(message, innerException);

    internal readonly record struct Scene3DReflectionProbeBounds(
        System.Numerics.Vector3 BoxMinUnity,
        System.Numerics.Vector3 BoxMaxUnity,
        System.Numerics.Vector3 WorldPositionUnity,
        int Importance,
        System.Numerics.Quaternion WorldToProbeRotationUnity = default,
        float BlendDistance = 1f);

    internal readonly record struct Scene3DDualReflectionProbeSelection(
        int PrimaryIndex,
        int SecondaryIndex,
        float BlendWeight);

    internal readonly record struct Scene3DFallbackTextureMetadata(
        int Width,
        int Height,
        bool HasTransparentPixels,
        bool PreserveAlpha,
        bool HasSrgbGpu,
        bool HasLinearGpu,
        int Version);

    internal readonly record struct Scene3DFallbackMaterialTextureSignature(
        int BaseTexVersion,
        int NormalTexVersion,
        int MaskTexVersion,
        int EmissionTexVersion,
        int HdrpTexVersion = 0);

    internal sealed class Scene3DStreamTextureUsageMap(
        Scene3DPreviewSnapshot snapshot,
        HashSet<int> srgbIndices,
        HashSet<int> linearIndices,
        HashSet<int> baseMapIndices)
    {
        public Scene3DPreviewSnapshot Snapshot { get; } = snapshot;
        public HashSet<int> SrgbIndices { get; } = srgbIndices;
        public HashSet<int> LinearIndices { get; } = linearIndices;
        public HashSet<int> BaseMapIndices { get; } = baseMapIndices;
    }

    private readonly record struct Scene3DRealMaterialVariantKey(
        Scene3DEditKey BaseKey,
        string TerrainDataId,
        bool Uses2DRenderer,
        bool IsLightmapped,
        bool HasDirLightmap,
        bool HasShadowMask);

    internal readonly record struct Scene3DShaderMaterialPrepWork(
        int MaterialKey,
        Scene3DRenderItem Item,
        Scene3DShaderPrepareOptions PrepareOptions);

    internal readonly record struct Scene3DShaderMeshPrepWork(
        int MeshIndex,
        string ItemName,
        string MeshSourceFileName,
        Scene3DMeshGeometryPayload? FallbackPayload,
        bool RequiresFullAttributes = false);

    internal readonly record struct Scene3DShaderMaterialPrepOutcome(
        int MaterialKey,
        Scene3DShaderAssetState State,
        bool IsAnimated,
        bool RequiresFullMeshAttributes = false);

    internal readonly record struct Scene3DSourceMeshGroupKey(string FileLeafUpper, long PathId);

    internal sealed class Scene3DShaderMaterialMeshIndex(
        Dictionary<int, int[]> activeMeshesByMaterialKey,
        Dictionary<int, int[]> allMeshesByMaterialKey,
        Dictionary<int, int[]> materialsByMeshIndex,
        HashSet<int> activeMeshIndices,
        Dictionary<Scene3DSourceMeshGroupKey, int[]>? slicesBySourceMesh = null)
    {
        public Dictionary<int, int[]> ActiveMeshesByMaterialKey { get; } = activeMeshesByMaterialKey;
        public Dictionary<int, int[]> AllMeshesByMaterialKey { get; } = allMeshesByMaterialKey;
        public Dictionary<int, int[]> MaterialsByMeshIndex { get; } = materialsByMeshIndex;
        public HashSet<int> ActiveMeshIndices { get; } = activeMeshIndices;
        public Dictionary<Scene3DSourceMeshGroupKey, int[]>? SlicesBySourceMesh { get; } = slicesBySourceMesh;
    }

    internal sealed class Scene3DShaderWaveSelectionResult(
        List<Scene3DShaderMaterialPrepWork> waveMaterials,
        List<Scene3DShaderMeshPrepWork> waveMeshes,
        List<int> consumedUrgentMeshUpgrades,
        int nextIndex,
        bool hasMore)
    {
        public List<Scene3DShaderMaterialPrepWork> WaveMaterials { get; } = waveMaterials;
        public List<Scene3DShaderMeshPrepWork> WaveMeshes { get; } = waveMeshes;
        public List<int> ConsumedUrgentMeshUpgrades { get; } = consumedUrgentMeshUpgrades;
        public int NextIndex { get; } = nextIndex;
        public bool HasMore { get; } = hasMore;
    }

    private sealed class Scene3DShaderItemDenseCache
    {
        public const int UncachedProbe = -2;

        public Scene3DShaderItemDenseCache(
            Scene3DPreviewSnapshot snapshot,
            FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
            bool uses2DRenderer,
            Scene3DReflectionProbeBounds[] reflectionProbes)
        {
            Snapshot = snapshot;
            DeclaredLightmaps = declaredLightmaps;
            Uses2DRenderer = uses2DRenderer;
            ReflectionProbes = reflectionProbes;

            int maxIndex = -1;
            var snapshotItems = snapshot.Items;
            for (int i = 0; i < snapshotItems.Count; i++)
            {
                var item = snapshotItems[i];
                if (item != null && item.Index > maxIndex)
                {
                    maxIndex = item.Index;
                }
            }

            int length = maxIndex >= 0 && maxIndex < 1_048_576 ? maxIndex + 1 : 0;
            RealMaterialKeys = length > 0 ? new int[length] : Array.Empty<int>();
            StaticDualProbesNoRot = length > 0 ? new Scene3DDualReflectionProbeSelection[length] : Array.Empty<Scene3DDualReflectionProbeSelection>();
            StaticDualProbesWithRot = length > 0 ? new Scene3DDualReflectionProbeSelection[length] : Array.Empty<Scene3DDualReflectionProbeSelection>();
            if (length > 0)
            {
                var uncached = new Scene3DDualReflectionProbeSelection(UncachedProbe, -1, 1f);
                Array.Fill(StaticDualProbesNoRot, uncached);
                Array.Fill(StaticDualProbesWithRot, uncached);
            }
        }

        public Scene3DPreviewSnapshot Snapshot { get; }
        public FrozenDictionary<int, Scene3DLightmapEntry> DeclaredLightmaps { get; }
        public bool Uses2DRenderer { get; }
        public Scene3DReflectionProbeBounds[] ReflectionProbes { get; }
        public int[] RealMaterialKeys { get; }
        public Scene3DDualReflectionProbeSelection[] StaticDualProbesNoRot { get; }
        public Scene3DDualReflectionProbeSelection[] StaticDualProbesWithRot { get; }
    }

    private sealed class Scene3DShaderDrawStateSnapshot
    {
        private const int DenseKeyLimit = 65536;
        public const byte MaterialFlagReady = 1;
        public const byte MaterialFlagAnimated = 2;
        public const byte MaterialFlagFullMesh = 4;
        private const byte MeshFlagReady = 1;
        private const byte MeshFlagFastUploaded = 2;
        private const byte MeshFlagSessionUploaded = 4;

        public static readonly Scene3DShaderDrawStateSnapshot Empty = new(
            new Dictionary<int, Scene3DShaderAssetState>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            new HashSet<int>(),
            environmentLoadCompleted: false,
            FrozenDictionary<int, Scene3DLightmapEntry>.Empty,
            Array.Empty<Scene3DReflectionProbeBounds>());

        private readonly byte[] _materialFlagsDense;
        private readonly byte[] _meshFlagsDense;
        private readonly bool[] _uploadedAnimatedMeshesDense;
        private readonly bool[] _validLightmapsDense;

        public Scene3DShaderDrawStateSnapshot(
            Dictionary<int, Scene3DShaderAssetState> materialStates,
            HashSet<int> animatedMaterials,
            HashSet<int> fastUploadedMeshes,
            HashSet<int> fullMeshMaterials,
            HashSet<int> readyLiveOverrideMaterials,
            HashSet<int> readyMeshes,
            HashSet<int> uploadedSessionMeshes,
            HashSet<int> uploadedAnimatedMeshes,
            HashSet<int> validLightmaps,
            HashSet<int> failedLightmaps,
            bool environmentLoadCompleted,
            FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
            Scene3DReflectionProbeBounds[] reflectionProbes)
        {
            MaterialStates = materialStates;
            AnimatedMaterials = animatedMaterials;
            FastUploadedMeshes = fastUploadedMeshes;
            FullMeshMaterials = fullMeshMaterials;
            ReadyLiveOverrideMaterials = readyLiveOverrideMaterials;
            ReadyMeshes = readyMeshes;
            UploadedSessionMeshes = uploadedSessionMeshes;
            UploadedAnimatedMeshes = uploadedAnimatedMeshes;
            ValidLightmaps = validLightmaps;
            FailedLightmaps = failedLightmaps;
            EnvironmentLoadCompleted = environmentLoadCompleted;
            DeclaredLightmaps = declaredLightmaps;
            ReflectionProbes = reflectionProbes;
            HasAnyRenderablePair = (materialStates.ContainsValue(Scene3DShaderAssetState.Ready)
                || readyLiveOverrideMaterials.Count > 0)
                && (readyMeshes.Count > 0 || uploadedSessionMeshes.Count > 0 || uploadedAnimatedMeshes.Count > 0);

            int maxMatKey = -1;
            foreach (var kvp in materialStates)
            {
                if (kvp.Key >= 0 && kvp.Key < DenseKeyLimit && kvp.Key > maxMatKey)
                {
                    maxMatKey = kvp.Key;
                }
            }
            if (maxMatKey >= 0)
            {
                var flags = new byte[maxMatKey + 1];
                foreach (var kvp in materialStates)
                {
                    if (kvp.Value == Scene3DShaderAssetState.Ready && (uint)kvp.Key < (uint)flags.Length)
                    {
                        flags[kvp.Key] |= MaterialFlagReady;
                    }
                }
                foreach (int key in animatedMaterials)
                {
                    if ((uint)key < (uint)flags.Length)
                    {
                        flags[key] |= MaterialFlagAnimated;
                    }
                }
                foreach (int key in fullMeshMaterials)
                {
                    if ((uint)key < (uint)flags.Length)
                    {
                        flags[key] |= MaterialFlagFullMesh;
                    }
                }
                _materialFlagsDense = flags;
            }
            else
            {
                _materialFlagsDense = Array.Empty<byte>();
            }

            int maxMeshKey = -1;
            foreach (int key in readyMeshes)
            {
                if (key >= 0 && key < DenseKeyLimit && key > maxMeshKey) maxMeshKey = key;
            }
            foreach (int key in fastUploadedMeshes)
            {
                if (key >= 0 && key < DenseKeyLimit && key > maxMeshKey) maxMeshKey = key;
            }
            foreach (int key in uploadedSessionMeshes)
            {
                if (key >= 0 && key < DenseKeyLimit && key > maxMeshKey) maxMeshKey = key;
            }
            if (maxMeshKey >= 0)
            {
                var meshFlags = new byte[maxMeshKey + 1];
                foreach (int key in readyMeshes)
                {
                    if ((uint)key < (uint)meshFlags.Length) meshFlags[key] |= MeshFlagReady;
                }
                foreach (int key in fastUploadedMeshes)
                {
                    if ((uint)key < (uint)meshFlags.Length) meshFlags[key] |= MeshFlagFastUploaded;
                }
                foreach (int key in uploadedSessionMeshes)
                {
                    if ((uint)key < (uint)meshFlags.Length) meshFlags[key] |= MeshFlagSessionUploaded;
                }
                _meshFlagsDense = meshFlags;
            }
            else
            {
                _meshFlagsDense = Array.Empty<byte>();
            }

            if (uploadedAnimatedMeshes.Count > 0)
            {
                int maxAnimIdx = -1;
                foreach (int idx in uploadedAnimatedMeshes)
                {
                    if (idx >= 0 && idx < DenseKeyLimit && idx > maxAnimIdx) maxAnimIdx = idx;
                }
                if (maxAnimIdx >= 0)
                {
                    var animDense = new bool[maxAnimIdx + 1];
                    foreach (int idx in uploadedAnimatedMeshes)
                    {
                        if ((uint)idx < (uint)animDense.Length) animDense[idx] = true;
                    }
                    _uploadedAnimatedMeshesDense = animDense;
                }
                else
                {
                    _uploadedAnimatedMeshesDense = Array.Empty<bool>();
                }
            }
            else
            {
                _uploadedAnimatedMeshesDense = Array.Empty<bool>();
            }

            if (validLightmaps.Count > 0)
            {
                int maxLmIdx = -1;
                foreach (int idx in validLightmaps)
                {
                    if (idx >= 0 && idx < 4096 && idx > maxLmIdx) maxLmIdx = idx;
                }
                if (maxLmIdx >= 0)
                {
                    var lmDense = new bool[maxLmIdx + 1];
                    foreach (int idx in validLightmaps)
                    {
                        if ((uint)idx < (uint)lmDense.Length) lmDense[idx] = true;
                    }
                    _validLightmapsDense = lmDense;
                }
                else
                {
                    _validLightmapsDense = Array.Empty<bool>();
                }
            }
            else
            {
                _validLightmapsDense = Array.Empty<bool>();
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public byte GetMaterialFlags(int materialKey)
        {
            var dense = _materialFlagsDense;
            if ((uint)materialKey < (uint)dense.Length)
            {
                return dense[materialKey];
            }
            byte flags = 0;
            if (MaterialStates.TryGetValue(materialKey, out var state) && state == Scene3DShaderAssetState.Ready)
            {
                flags |= MaterialFlagReady;
            }
            if (AnimatedMaterials.Contains(materialKey)) flags |= MaterialFlagAnimated;
            if (FullMeshMaterials.Contains(materialKey)) flags |= MaterialFlagFullMesh;
            return flags;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool HasUploadedAnimatedMesh(int itemIndex)
        {
            if (UploadedAnimatedMeshes.Count == 0) return false;
            var dense = _uploadedAnimatedMeshesDense;
            return (uint)itemIndex < (uint)dense.Length
                ? dense[itemIndex]
                : UploadedAnimatedMeshes.Contains(itemIndex);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool TryResolveMeshKey(int itemIndex, int meshIndex, out int meshKey)
        {
            if (HasUploadedAnimatedMesh(itemIndex))
            {
                meshKey = AnimatedShaderMeshKey(itemIndex);
                return true;
            }
            var dense = _meshFlagsDense;
            if ((uint)meshIndex < (uint)dense.Length)
            {
                byte f = dense[meshIndex];
                if ((f & MeshFlagSessionUploaded) != 0)
                {
                    meshKey = SessionShaderMeshKey(meshIndex);
                    return true;
                }
                if ((f & MeshFlagReady) != 0)
                {
                    meshKey = meshIndex;
                    return true;
                }
                meshKey = 0;
                return false;
            }
            if (UploadedSessionMeshes.Count > 0 && UploadedSessionMeshes.Contains(meshIndex))
            {
                meshKey = SessionShaderMeshKey(meshIndex);
                return true;
            }
            if (ReadyMeshes.Contains(meshIndex))
            {
                meshKey = meshIndex;
                return true;
            }
            meshKey = 0;
            return false;
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsFastUploadedMesh(int meshKey)
        {
            if (FastUploadedMeshes.Count == 0) return false;
            var dense = _meshFlagsDense;
            return (uint)meshKey < (uint)dense.Length
                ? (dense[meshKey] & MeshFlagFastUploaded) != 0
                : FastUploadedMeshes.Contains(meshKey);
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        public bool IsValidLightmap(int lightmapIndex)
        {
            if (lightmapIndex < 0 || ValidLightmaps.Count == 0) return false;
            var dense = _validLightmapsDense;
            return (uint)lightmapIndex < (uint)dense.Length
                ? dense[lightmapIndex]
                : ValidLightmaps.Contains(lightmapIndex);
        }

        public Dictionary<int, Scene3DShaderAssetState> MaterialStates { get; }
        public HashSet<int> AnimatedMaterials { get; }
        public HashSet<int> FastUploadedMeshes { get; }
        public HashSet<int> FullMeshMaterials { get; }
        public HashSet<int> ReadyLiveOverrideMaterials { get; }
        public HashSet<int> ReadyMeshes { get; }
        public HashSet<int> UploadedSessionMeshes { get; }
        public HashSet<int> UploadedAnimatedMeshes { get; }
        public HashSet<int> ValidLightmaps { get; }
        public HashSet<int> FailedLightmaps { get; }
        public bool EnvironmentLoadCompleted { get; }
        public FrozenDictionary<int, Scene3DLightmapEntry> DeclaredLightmaps { get; }
        public Scene3DReflectionProbeBounds[] ReflectionProbes { get; }

        public bool HasAnyRenderablePair { get; }
    }

    internal readonly record struct Scene3DShaderRenderOutcome(
        bool Skipped,
        Scene3DShaderFrame? Frame,
        bool HasAnimatedDraw,
        int Signature,
        int RealDrawCount,
        int FallbackDrawCount);

    internal sealed class Scene3DShaderTransitionGate
    {
        private readonly object _sync = new();
        private readonly Action _requestLohCompaction;
        private Task _tailTask = Task.CompletedTask;

        public Scene3DShaderTransitionGate(Action? requestLohCompaction = null)
        {
            _requestLohCompaction = requestLohCompaction ?? RequestNonBlockingLohCompaction;
        }

        public Task CurrentTeardownTask
        {
            get
            {
                lock (_sync)
                {
                    return _tailTask;
                }
            }
        }

        public Task EnqueueTeardown(
            Action? clearPending,
            Action? disposeResources,
            Func<Task>? awaitCompletion,
            bool requestLohCompaction)
        {
            if (clearPending != null)
            {
                try { clearPending(); } catch { }
            }

            if (disposeResources == null && awaitCompletion == null && !requestLohCompaction)
            {
                return CurrentTeardownTask;
            }

            lock (_sync)
            {
                var previous = _tailTask;
                var next = RunSerializedTeardownAsync(previous, disposeResources, awaitCompletion, requestLohCompaction);
                _tailTask = next;
                return next;
            }
        }

        public Task ScheduleAfterTeardownAsync(
            Task? teardownTask,
            CancellationToken cancellationToken,
            Action onReady)
        {
            ArgumentNullException.ThrowIfNull(onReady);
            if (cancellationToken.IsCancellationRequested)
            {
                return Task.CompletedTask;
            }

            var waitTask = teardownTask ?? CurrentTeardownTask;
            if (waitTask.IsCompleted)
            {
                if (!cancellationToken.IsCancellationRequested)
                {
                    onReady();
                }
                return Task.CompletedTask;
            }

            return waitTask.ContinueWith(
                _ =>
                {
                    if (!cancellationToken.IsCancellationRequested)
                    {
                        onReady();
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.RunContinuationsAsynchronously,
                TaskScheduler.Default);
        }

        public void DrainSynchronous(TimeSpan timeout)
        {
            var current = CurrentTeardownTask;
            if (!current.IsCompleted)
            {
                try { current.Wait(timeout); } catch { }
            }
        }

        private async Task RunSerializedTeardownAsync(
            Task previous,
            Action? disposeResources,
            Func<Task>? awaitCompletion,
            bool requestLohCompaction)
        {
            if (!previous.IsCompleted)
            {
                try { await previous.ConfigureAwait(false); } catch { }
            }

            await Task.Run(async () =>
            {
                if (disposeResources != null)
                {
                    try { disposeResources(); } catch { }
                }
                if (awaitCompletion != null)
                {
                    try { await awaitCompletion().ConfigureAwait(false); } catch { }
                }
                if (requestLohCompaction)
                {
                    try { _requestLohCompaction(); } catch { }
                }
            }).ConfigureAwait(false);
        }

        internal static void RequestNonBlockingLohCompaction()
        {
            // Strictly non-blocking background Gen2 collection on full Scene 3D exit:
            // never arm LOH CompactOnce or invoke blocking/compacting STW GC.
            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }
    }

    internal sealed class Scene3DShaderResizeDebouncer
    {
        public const double DefaultDebounceMs = 65.0;

        private readonly double _debounceMs;
        private int _lastRenderedWidth;
        private int _lastRenderedHeight;
        private int _lastObservedWidth;
        private int _lastObservedHeight;
        private double _lastSizeChangeTimeMs = double.NaN;
        private bool _continuousDragActive;

        public Scene3DShaderResizeDebouncer(double debounceMs = DefaultDebounceMs)
        {
            _debounceMs = double.IsFinite(debounceMs) && debounceMs >= 0.0 ? debounceMs : DefaultDebounceMs;
        }

        public bool IsResizePending => _continuousDragActive;

        public void Reset()
        {
            _lastRenderedWidth = 0;
            _lastRenderedHeight = 0;
            _lastObservedWidth = 0;
            _lastObservedHeight = 0;
            _lastSizeChangeTimeMs = double.NaN;
            _continuousDragActive = false;
        }

        public bool ShouldDeferResize(int pixelWidth, int pixelHeight, double nowMs)
        {
            if (pixelWidth <= 0 || pixelHeight <= 0)
            {
                return false;
            }

            if (_lastRenderedWidth <= 0 || _lastRenderedHeight <= 0)
            {
                _lastObservedWidth = pixelWidth;
                _lastObservedHeight = pixelHeight;
                _continuousDragActive = false;
                return false;
            }

            bool matchesLastRendered = pixelWidth == _lastRenderedWidth && pixelHeight == _lastRenderedHeight;
            bool sizeChangedSinceLastObserved = pixelWidth != _lastObservedWidth || pixelHeight != _lastObservedHeight;

            if (sizeChangedSinceLastObserved)
            {
                bool changedWithinWindow = !double.IsNaN(_lastSizeChangeTimeMs)
                    && (nowMs - _lastSizeChangeTimeMs) >= 0.0
                    && (nowMs - _lastSizeChangeTimeMs) < _debounceMs;
                _lastObservedWidth = pixelWidth;
                _lastObservedHeight = pixelHeight;
                _lastSizeChangeTimeMs = nowMs;

                if (changedWithinWindow && !matchesLastRendered)
                {
                    _continuousDragActive = true;
                    return true;
                }

                _continuousDragActive = false;
                return false;
            }

            if (matchesLastRendered)
            {
                _continuousDragActive = false;
                return false;
            }

            if (_continuousDragActive)
            {
                double elapsed = double.IsNaN(_lastSizeChangeTimeMs)
                    ? double.PositiveInfinity
                    : (nowMs - _lastSizeChangeTimeMs);
                if (elapsed >= 0.0 && elapsed < _debounceMs)
                {
                    return true;
                }

                _continuousDragActive = false;
            }

            return false;
        }

        public void MarkRenderScheduled(int pixelWidth, int pixelHeight, double nowMs)
        {
            if (pixelWidth <= 0 || pixelHeight <= 0)
            {
                return;
            }

            if (_lastObservedWidth <= 0 || _lastObservedHeight <= 0)
            {
                _lastObservedWidth = pixelWidth;
                _lastObservedHeight = pixelHeight;
            }

            bool targetSizeChanged = _lastRenderedWidth > 0 && _lastRenderedHeight > 0
                && (pixelWidth != _lastRenderedWidth || pixelHeight != _lastRenderedHeight);
            if (targetSizeChanged && double.IsNaN(_lastSizeChangeTimeMs))
            {
                _lastSizeChangeTimeMs = nowMs;
            }

            _lastRenderedWidth = pixelWidth;
            _lastRenderedHeight = pixelHeight;
            if (pixelWidth == _lastObservedWidth && pixelHeight == _lastObservedHeight)
            {
                _continuousDragActive = false;
            }
        }
    }

    private sealed class Scene3DShaderRecycleResetState(Scene3DShaderViewWorker worker)
    {
        public Scene3DShaderViewWorker Worker { get; } = worker;
        public bool Canceled { get; set; }
        public Exception? Fault { get; set; }
    }

    private readonly Scene3DShaderTransitionGate _scene3DShaderTransitionGate = new();
    private readonly Scene3DShaderResizeDebouncer _scene3DShaderResizeDebouncer = new();
    private bool _deferScene3DShaderViewStartDuringSceneLoad;
    private Scene3DPreviewSnapshot? _scene3DShaderPendingTransitionSnapshot;
    private int _scene3DShaderPendingTransitionGeneration;
    private Scene3DShaderViewWorker? _scene3DShaderWorker;
    private Scene3DShaderAssetSession? _scene3DShaderAssetSession;
    private DispatcherTimer? _scene3DShaderTimer;
    private bool _scene3DShaderRafActive;
    private long _scene3DShaderScheduledRafGeneration;
    private long _scene3DShaderRafGeneration;
    private int _scene3DShaderPresentedGeneration;
    private long _scene3DShaderLatestD3D11PresentSeq;
    private long _scene3DShaderLatestVulkanPresentSeq;
    private bool _scene3DShaderDeferredPresentRetry;
    private CancellationTokenSource? _scene3DShaderPrepCts;
    private Scene3DPreviewSnapshot? _scene3DShaderSnapshot;

    // Real Unity shader keys (dual-keyed by lightmap state) & states
    private readonly ConcurrentDictionary<Scene3DRealMaterialVariantKey, int> _scene3DShaderMaterialKeys = new();
    private readonly Dictionary<int, Scene3DShaderAssetState> _scene3DShaderMaterialStates = new();
    private readonly HashSet<int> _scene3DShaderAnimatedMaterials = new();
    private readonly HashSet<int> _scene3DShaderMaterialsRequiringFullMesh = new();

    // Live-override Fallback PBR material tracking (negative keys: -(itemIndex + 1))
    private readonly Dictionary<int, int> _scene3DShaderDispatchedLiveOverrideVersions = new();
    private readonly HashSet<int> _scene3DShaderReadyLiveOverrideMaterials = new();

    // Mesh states (FastUploaded -> FullReady upgrade only when needed) + dynamic meshes
    private readonly Dictionary<int, Scene3DShaderMeshTier> _scene3DShaderMeshTiers = new();
    private readonly HashSet<int> _scene3DShaderDispatchedFastMeshIndices = new();
    private readonly ConcurrentDictionary<int, byte> _scene3DShaderFastUploadedMeshIndices = new();
    private readonly SemaphoreSlim _scene3DShaderFastMeshConvertGate = new(
        Math.Max(2, Math.Min(4, Environment.ProcessorCount)),
        Math.Max(2, Math.Min(4, Environment.ProcessorCount)));
    private readonly Dictionary<int, Scene3DMeshGeometryPayload> _scene3DShaderDispatchedSessionMeshes = new();
    private readonly HashSet<int> _scene3DShaderUploadedSessionMeshKeys = new();
    private readonly Dictionary<int, Scene3DAnimatedMeshFrame> _scene3DShaderDispatchedAnimatedMeshes = new();
    private readonly HashSet<int> _scene3DShaderUploadedAnimatedMeshKeys = new();
    private readonly ConcurrentDictionary<int, long> _scene3DShaderLatestDynamicMeshSeq = new();
    private readonly ConcurrentDictionary<(string Key, string Reason), byte> _scene3DShaderLoggedWarnings = new();

    // Lightweight GPU-uploaded texture metadata (ZERO retained CPU RGBA arrays!) + synchronized stream cache
    private readonly object _scene3DStreamCacheLock = new();
    private volatile Scene3DStreamTextureUsageMap? _scene3DShaderStreamUsageMap;
    private readonly ConcurrentDictionary<int, Scene3DFallbackTextureMetadata> _scene3DShaderFallbackTextureMeta = new();
    private readonly HashSet<int> _scene3DEditTextureRequests = new();
    private volatile bool _scene3DShaderEnabledFlag;
    private readonly Dictionary<int, Scene3DMeshGeometryPayload> _scene3DShaderPendingFastMeshes = new();
    private long _scene3DShaderPendingFastMeshBytes;
    private int _scene3DShaderFallbackTextureSeq;

    // Scene environment GPU state (lightmaps, reflection probes, skybox)
    private FrozenDictionary<int, Scene3DLightmapEntry> _scene3DShaderLightmaps = FrozenDictionary<int, Scene3DLightmapEntry>.Empty;
    private readonly HashSet<int> _scene3DShaderLoadedLightmapIndices = new();
    private readonly HashSet<int> _scene3DShaderFailedLightmapIndices = new();
    private List<Scene3DLightmapEntry>? _scene3DShaderDeferredInactiveLightmaps;
    private bool _scene3DShaderDeferredLightmapLoading;
    private bool _scene3DShaderEnvironmentLoadCompleted;
    private Scene3DReflectionProbeBounds[] _scene3DShaderReflectionProbeBounds = Array.Empty<Scene3DReflectionProbeBounds>();
    private bool _scene3DShaderHasSkybox;

    private readonly Stopwatch _scene3DShaderClock = new();
    private Scene3DShaderDrawStateSnapshot _scene3DShaderDrawStateSnapshot = Scene3DShaderDrawStateSnapshot.Empty;
    private volatile Scene3DShaderItemDenseCache? _scene3DShaderItemDenseCache;
    private List<Scene3DShaderDraw>? _scene3DShaderDrawsPool;
    private bool _scene3DShaderDrawStateDirty = true;
    private int _scene3DShaderNextMaterialKey;
    private int _scene3DShaderEmittedWarningCount;
    private int _scene3DShaderConsecutiveSharedBusyCount;
    private long _scene3DShaderLastWaveLohTrimAllocatedBytes;
    private int _scene3DShaderIdleCompactedGeneration = -1;
    private long _scene3DShaderDynamicMeshSeq;
    private bool _scene3DShaderHooksAttached;
    private bool _scene3DShaderGlHooksAttached;
    private bool _scene3DShaderPreparing;
    private bool _scene3DShaderDeviceFailed;
    private bool _scene3DShaderAssetsChanged;
    private bool _scene3DShaderHasMoreToPrepare;
    private Lazy<IReadOnlyList<Scene3DRenderItem>>? _scene3DShaderPreparationOrder;
    private readonly HashSet<int> _scene3DShaderUrgentFullMeshUpgrades = new();
    private Scene3DShaderMaterialMeshIndex? _scene3DShaderMaterialMeshIndex;
    private int _scene3DShaderNextPrepItem;
    private bool? _scene3DShaderPrepUses2DRenderer;
    private bool? _scene3DShaderPrepShowInactive;
    private bool _scene3DShaderHasAnimatedVisibleDraws;
    private bool _scene3DShaderHasRenderedUnifiedFrame;
    private bool _scene3DShaderNeedsFrameRefresh;
    private bool _scene3DShaderPendingOccluderDirtyFromWave;
    private bool _scene3DShaderWorkerCreatedWithSharedPresent;
    private bool _scene3DShaderWorkerUsesVulkanZeroCopy;
    private ShaderPreviewBackendKind? _scene3DShaderWorkerBackendKind;
    private long? _scene3DShaderWorkerAdapterLuid;
    private int _scene3DShaderGeneration;
    private long _scene3DShaderRenderSequence;
    private long _scene3DShaderLastAppliedRenderSequence;
    private long _scene3DShaderLastCapturedDirtyVersion = -1;
    private int _scene3DShaderLastCapturedOverrideVersion;
    private System.Numerics.Matrix4x4 _scene3DShaderLastCapturedView;
    private System.Numerics.Matrix4x4 _scene3DShaderLastCapturedProj;
    private int _scene3DShaderLastCapturedWidth;
    private int _scene3DShaderLastCapturedHeight;
    private bool _scene3DShaderLastCapturedGpuOcclusion;
    private long _scene3DShaderLastAnimatedRenderTimestamp;
    private long _scene3DShaderLastStreamingRenderTimestamp;
    private long _scene3DShaderLastStatusUpdateTimestamp;
    private int _scene3DShaderLastRenderedSignature;
    private int _scene3DShaderLastRenderedCount;
    private int _scene3DShaderLastRealDrawCount;
    private int _scene3DShaderLastFallbackDrawCount;
    private Scene3DDisplayMode _scene3DShaderLastDisplayMode = Scene3DDisplayMode.LitPbr;

    internal static int ResolveScene3DShaderPrepConcurrency(bool isAssetStreamingActive, int processorCount)
    {
        int cores = Math.Max(1, processorCount);
        return isAssetStreamingActive
            ? (cores <= 1 ? 1 : Math.Clamp(cores / 2, 2, 8))
            : Math.Clamp(cores, 1, 8);
    }

    private static int Scene3DShaderMaxPrepConcurrency =>
        ResolveScene3DShaderPrepConcurrency(isAssetStreamingActive: false, Environment.ProcessorCount);

    private void InitializeScene3DShaderViewHooks()
    {
        if (_scene3DShaderHooksAttached)
        {
            EnsureScene3DShaderGlHooksAttached();
            return;
        }

        _scene3DShaderHooksAttached = true;
        _scene3DShaderEnabledFlag = ViewModel.Scene3DPreview.IsShaderViewEnabled;
        ViewModel.Scene3DPreview.ShaderViewToggled += enabled =>
        {
            _scene3DShaderEnabledFlag = enabled;
            if (enabled)
            {
                StartScene3DShaderView();
            }
            else
            {
                StopScene3DShaderView();
            }
        };

        ViewModel.Scene3DPreview.ShaderViewSceneResetRequested += OnScene3DShaderViewSceneResetRequested;
        ViewModel.Scene3DPreview.ShaderOptionsChanged += OnScene3DShaderOptionsChanged;
        ViewModel.Scene3DPreview.MeshDebugModeChanged += _ => OnScene3DShaderOptionsChanged();
        ViewModel.Scene3DPreview.WalkModeChanged += enabled =>
        {
            GLPreviewControl?.SyncScene3DSettingsFromViewModel();
            if (ViewModel.Scene3DPreview.IsShaderViewEnabled)
            {
                OnScene3DShaderOptionsChanged();
            }
            if (enabled)
            {
                Dispatcher.UIThread.Post(() => GLPreviewControl?.Focus(), DispatcherPriority.Input);
            }
        };
        ViewModel.Scene3DPreview.WalkSettingsChanged += () =>
        {
            if (ViewModel.Scene3DPreview.IsWalkModeEnabled)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (ViewModel.Scene3DPreview.IsWalkModeEnabled)
                    {
                        GLPreviewControl?.Focus();
                    }
                }, DispatcherPriority.Input);
            }
        };
        EnsureScene3DShaderGlHooksAttached();

        if (ViewModel.Scene3DPreview.IsSceneModeActive && ViewModel.Scene3DPreview.IsShaderViewEnabled)
        {
            StartScene3DShaderView();
        }
    }

    private void EnsureScene3DShaderGlHooksAttached()
    {
        if (_scene3DShaderGlHooksAttached || GLPreviewControl == null)
        {
            return;
        }

        _scene3DShaderGlHooksAttached = true;
        GLPreviewControl.SceneShaderLiveUpdateRequested += OnScene3DShaderLiveUpdateRequested;
        GLPreviewControl.Scene3DMeshBatchReceived += OnScene3DShaderStreamedMeshBatch;
        GLPreviewControl.Scene3DGlFallbackSyncRequested += OnScene3DGlFallbackSyncRequested;
        GLPreviewControl.Scene3DGpuPickAsync = PickScene3DItemOnGpuAsync;
        GLPreviewControl.Scene3DResolveTerrainData = ResolveScene3DTerrainDataEphemeral;
        GLPreviewControl.Scene3DResolveMeshForDebug = ResolveScene3DMeshForDebugEphemeral;
    }

    private TerrainData? ResolveScene3DTerrainDataEphemeral(string sourceFileName, long pathId)
    {
        if (string.IsNullOrEmpty(sourceFileName) || pathId == 0)
        {
            return null;
        }

        var files = assetsManager.assetsFileList;
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.Equals(sf.fileName, sourceFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(pathId, out var obj) && obj is TerrainData td)
            {
                return td;
            }
        }
        return null;
    }

    private Mesh? ResolveScene3DMeshForDebugEphemeral(Scene3DUniqueMesh unique)
    {
        if (unique == null || string.IsNullOrEmpty(unique.MeshSourceFileName) || unique.MeshPathId == 0)
        {
            return null;
        }

        var files = assetsManager.assetsFileList;
        for (int i = 0; i < files.Count; i++)
        {
            var sf = files[i];
            if (!string.Equals(sf.fileName, unique.MeshSourceFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            if (sf.ObjectsDic != null && sf.ObjectsDic.TryGetValue(unique.MeshPathId, out var obj) && obj is Mesh m)
            {
                return m;
            }
        }
        return null;
    }

    private async Task<MeshPreviewControl.Scene3DGpuPickOutcome?> PickScene3DItemOnGpuAsync(
        MeshPreviewControl.Scene3DGpuPickRequest request,
        CancellationToken cancellationToken)
    {
        var worker = _scene3DShaderWorker;
        if (worker == null
            || _scene3DShaderDeviceFailed
            || !ReferenceEquals(_scene3DShaderSnapshot, request.Snapshot)
            || request.Candidates.Count == 0)
        {
            return null;
        }

        var drawState = GetOrBuildScene3DShaderDrawStateSnapshot();
        var gpuCandidates = new List<Scene3DGpuPickCandidate>(request.Candidates.Count);
        var itemsByIndex = new Dictionary<int, Scene3DRenderItem>(request.Candidates.Count);
        HashSet<int>? unresolvedIndices = null;

        var environment = request.Snapshot.Environment;
        bool enableFog = ViewModel.Scene3DPreview.EnableSceneFog;

        for (int i = 0; i < request.Candidates.Count; i++)
        {
            var cand = request.Candidates[i];
            var item = cand.Item;
            if (item == null || ShouldSkipHeightFogItem(environment, item, enableFog, out _))
            {
                continue;
            }

            if (item.IsCollider || !drawState.TryResolveMeshKey(item.Index, item.MeshIndex, out int meshKey))
            {
                unresolvedIndices ??= new HashSet<int>();
                unresolvedIndices.Add(item.Index);
                continue;
            }

            int materialKey = 0;
            bool isFallbackPbr = false;
            int liveKey = LiveOverrideFallbackMaterialKey(item.Index);
            if (drawState.ReadyLiveOverrideMaterials.Contains(liveKey))
            {
                materialKey = liveKey;
                isFallbackPbr = true;
            }
            else if (TryGetScene3DShaderRealMaterialKey(item, drawState.DeclaredLightmaps, request.Uses2DRenderer, out int realMatKey, out _, out _, out _))
            {
                materialKey = realMatKey;
                isFallbackPbr = false;
            }

            bool fallbackDoubleSided = item.IsDoubleSided || item.AlphaMode != 0;
            var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(cand.World);
            gpuCandidates.Add(new Scene3DGpuPickCandidate(
                ItemIndex: item.Index,
                MeshKey: meshKey,
                MaterialKey: materialKey,
                IsFallbackPbr: isFallbackPbr,
                WorldUnity: worldUnity,
                FallbackDoubleSided: fallbackDoubleSided));
            itemsByIndex[item.Index] = item;
        }

        if (gpuCandidates.Count == 0)
        {
            return new MeshPreviewControl.Scene3DGpuPickOutcome(
                Hit: null,
                UsedGpuPick: false,
                UnresolvedCandidateIndices: unresolvedIndices);
        }

        try
        {
            var pickResult = await worker.ScheduleInteractiveAsync(
                renderer => renderer.PickItemAtPixel(
                    gpuCandidates,
                    request.ClickX,
                    request.ClickY,
                    request.ViewportWidth,
                    request.ViewportHeight,
                    request.ViewRightHanded,
                    request.ProjectionOpenGl,
                    request.EyeRightHanded,
                    request.NearPlane,
                    request.FarPlane,
                    cancellationToken),
                cancellationToken).ConfigureAwait(false);

            Scene3DPickHit? hit = null;
            if (pickResult.HasValue && itemsByIndex.TryGetValue(pickResult.Value.ItemIndex, out var hitItem))
            {
                hit = new Scene3DPickHit(
                    hitItem,
                    pickResult.Value.Distance,
                    pickResult.Value.WorldHitRH,
                    UsedTriangleTest: true);
            }

            return new MeshPreviewControl.Scene3DGpuPickOutcome(
                Hit: hit,
                UsedGpuPick: true,
                UnresolvedCandidateIndices: unresolvedIndices);
        }
        catch (OperationCanceledException)
        {
            return null;
        }
        catch (Exception ex)
        {
            LogScene3DShaderWarningOnce(
                "gpu-pick",
                ex.Message,
                $"Scene 3D GPU picking fell back to CPU ray picker: {ex.Message}");
            return null;
        }
    }

    private void OnScene3DShaderOptionsChanged()
    {
        _scene3DShaderNeedsFrameRefresh = true;
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        GLPreviewControl?.NotifySceneShaderOptionsChanged();
        UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: true);
        TickScene3DShaderView();
    }

    internal static bool ShouldDeferLiveUpdateToArmedRaf(
        bool rafActive,
        bool rafScheduled,
        bool workerRenderBusy) =>
        rafActive && rafScheduled && workerRenderBusy;

    internal static bool CanRecycleScene3DShaderWorker(
        bool hasWorker,
        bool workerExited,
        bool deviceFailed,
        ShaderPreviewBackendKind? workerBackendKind,
        ShaderPreviewBackendKind? preferredBackend,
        bool workerOpenGlViewportMatches,
        bool workerUsesVulkanZeroCopy,
        bool workerCreatedWithSharedPresent,
        bool desiredEnableSharedPresent,
        long? workerAdapterLuid,
        long? desiredAdapterLuid)
    {
        if (!hasWorker || workerExited || deviceFailed)
        {
            return false;
        }

        if (workerBackendKind != preferredBackend)
        {
            return false;
        }

        if (preferredBackend == ShaderPreviewBackendKind.OpenGL)
        {
            return workerOpenGlViewportMatches && !workerUsesVulkanZeroCopy;
        }

        if (!workerOpenGlViewportMatches)
        {
            return false;
        }

        if (preferredBackend == ShaderPreviewBackendKind.Vulkan)
        {
            return workerUsesVulkanZeroCopy && workerAdapterLuid == desiredAdapterLuid;
        }

        return !workerUsesVulkanZeroCopy
            && workerCreatedWithSharedPresent == desiredEnableSharedPresent
            && workerAdapterLuid == desiredAdapterLuid;
    }

    private void PauseScene3DShaderViewForSceneTransition()
    {
        _deferScene3DShaderViewStartDuringSceneLoad = true;
        _scene3DShaderGeneration++;
        _scene3DShaderPresentedGeneration = 0;
        _scene3DShaderLatestD3D11PresentSeq = 0;
        _scene3DShaderLatestVulkanPresentSeq = 0;
        _scene3DShaderPendingTransitionSnapshot = null;
        _scene3DShaderPendingTransitionGeneration = 0;
        _scene3DShaderDeferredPresentRetry = false;
        _scene3DShaderPreparing = false;
        StopScene3DShaderFrameLoop();
        GLPreviewControl?.SuspendScene3DForHiddenTab();

        var previousCts = Interlocked.Exchange(ref _scene3DShaderPrepCts, null);
        if (previousCts != null)
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
            previousCts.Dispose();
        }

        _scene3DShaderWorker?.ClearPendingWork();
        GLPreviewControl?.SetScene3DShaderFrame(null);
        GLPreviewControl?.NativeScenePresentationActive = false;
        if (SceneGpuPreviewHost != null)
        {
            SceneGpuPreviewHost.IsVisible = false;
        }
        if (SceneOverlayHost != null)
        {
            SceneOverlayHost.IsVisible = false;
        }
        _sceneGpuSurface?.InvalidatePendingPresents();
    }

    private void BeginScene3DShaderViewSceneTransition()
    {
        // Pause the outgoing scene's RAF loop and background prep without destroying the healthy
        // GPU worker/device or imported present slots; ResetWorkerForNewSnapshot recycles them in place.
        PauseScene3DShaderViewForSceneTransition();
    }

    private void EndScene3DShaderViewSceneTransition()
    {
        _deferScene3DShaderViewStartDuringSceneLoad = false;
        if (ViewModel.Scene3DPreview.IsSceneModeActive
            && ViewModel.Scene3DPreview.IsShaderViewEnabled
            && ViewModel.Scene3DPreview.IsShaderViewAvailable
            && !IsWindowClosingOrClosed)
        {
            StartScene3DShaderView();
        }
    }

    private void ResumeScene3DShaderViewAfterAbortedTransition()
    {
        _deferScene3DShaderViewStartDuringSceneLoad = false;
        if (!IsWindowClosingOrClosed
            && ViewModel.Scene3DPreview.IsSceneModeActive
            && ViewModel.Scene3DPreview.CurrentSnapshot != null)
        {
            GLPreviewControl?.ResumeScene3DAfterHiddenTab();
            if (ViewModel.Scene3DPreview.IsShaderViewEnabled
                && ViewModel.Scene3DPreview.IsShaderViewAvailable)
            {
                StartScene3DShaderView();
            }
            return;
        }

        StopScene3DShaderView();
    }

    private bool IsScene3DShaderRafScheduled =>
        _scene3DShaderRafActive
        && _scene3DShaderRafGeneration > 0
        && _scene3DShaderScheduledRafGeneration == _scene3DShaderRafGeneration;

    internal static bool TryArmScene3DShaderRafGeneration(
        bool rafActive,
        long currentGeneration,
        ref long scheduledGeneration)
    {
        if (!rafActive || currentGeneration <= 0 || scheduledGeneration == currentGeneration)
        {
            return false;
        }

        scheduledGeneration = currentGeneration;
        return true;
    }

    internal static bool TryConsumeScene3DShaderRafCallback(
        bool rafActive,
        long callbackGeneration,
        long currentGeneration,
        ref long scheduledGeneration)
    {
        if (!rafActive || callbackGeneration != currentGeneration)
        {
            if (scheduledGeneration == callbackGeneration)
            {
                scheduledGeneration = 0;
            }
            return false;
        }

        scheduledGeneration = 0;
        return true;
    }

    private void OnScene3DShaderLiveUpdateRequested()
    {
        if (_deferScene3DShaderViewStartDuringSceneLoad
            || !ViewModel.Scene3DPreview.IsShaderViewEnabled
            || !ViewModel.Scene3DPreview.IsSceneModeActive
            || IsWindowClosingOrClosed)
        {
            return;
        }

        var worker = _scene3DShaderWorker;
        if (ShouldDeferLiveUpdateToArmedRaf(
            _scene3DShaderRafActive,
            IsScene3DShaderRafScheduled,
            worker is { IsRenderBusy: true }))
        {
            // Keep 1000 Hz mouse-look from re-capturing/wrapping the 8-slot item & walk-skin rings
            // while a render is in flight; the armed VSync RAF tick or worker completion continuation
            // will capture one fresh frame with zero idle bubble.
            worker!.NotifyInteractiveMotion();
            _scene3DShaderNeedsFrameRefresh = true;
            return;
        }

        worker?.NotifyInteractiveMotion();
        EnsureScene3DShaderFrameLoopRunning();
        TickScene3DShaderView();
    }

    private void OnScene3DShaderViewSceneResetRequested()
    {
        if (_deferScene3DShaderViewStartDuringSceneLoad)
        {
            return;
        }

        StopScene3DShaderView();
        if (ViewModel.Scene3DPreview.IsSceneModeActive
            && ViewModel.Scene3DPreview.IsShaderViewEnabled
            && ViewModel.Scene3DPreview.IsShaderViewAvailable
            && !IsWindowClosingOrClosed)
        {
            StartScene3DShaderView();
        }
    }

    private void StartScene3DShaderView()
    {
        EnsureScene3DShaderGlHooksAttached();
        if (!ViewModel.Scene3DPreview.IsShaderViewAvailable || IsWindowClosingOrClosed)
        {
            _scene3DShaderEnabledFlag = false;
            return;
        }

        _scene3DShaderEnabledFlag = ViewModel.Scene3DPreview.IsShaderViewEnabled;
        if (!ViewModel.Scene3DPreview.IsSceneModeActive)
        {
            return;
        }

        _scene3DShaderClock.Restart();
        _scene3DShaderDeviceFailed = false;
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        _scene3DShaderLastCapturedDirtyVersion = -1;
        _scene3DShaderLastAnimatedRenderTimestamp = 0;
        _scene3DShaderLastStatusUpdateTimestamp = 0;
        _scene3DShaderNeedsFrameRefresh = true;
        _scene3DShaderDeferredPresentRetry = false;
        _scene3DShaderHasAnimatedVisibleDraws = false;
        _scene3DShaderLastDisplayMode = GetActiveScene3DDisplayMode();
        StartScene3DShaderFrameLoop();
        GLPreviewControl?.SetSceneShaderGpuHiZActive(true);
        ViewModel.Scene3DPreview.ShaderViewStatusText = "Preparing unified shaders...";
        TickScene3DShaderView();

        if (_scene3DShaderSnapshot == null)
        {
            Dispatcher.UIThread.Post(TickScene3DShaderView, DispatcherPriority.Render);
        }
    }

    private void StartScene3DShaderFrameLoop()
    {
        _scene3DShaderRafActive = true;
        _scene3DShaderRafGeneration++;
        ScheduleNextScene3DShaderFrame();
    }

    private void EnsureScene3DShaderFrameLoopRunning()
    {
        if (!_scene3DShaderRafActive)
        {
            StartScene3DShaderFrameLoop();
            return;
        }

        ScheduleNextScene3DShaderFrame();
    }

    private void StopScene3DShaderFrameLoop()
    {
        _scene3DShaderRafActive = false;
        _scene3DShaderScheduledRafGeneration = 0;
        _scene3DShaderRafGeneration++;
        _scene3DShaderTimer?.Stop();
    }

    private void ScheduleNextScene3DShaderFrame()
    {
        if (!_scene3DShaderRafActive || IsWindowClosingOrClosed)
        {
            return;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel != null)
        {
            if (_scene3DShaderTimer != null && _scene3DShaderTimer.IsEnabled)
            {
                _scene3DShaderTimer.Stop();
            }

            long generation = _scene3DShaderRafGeneration;
            if (TryArmScene3DShaderRafGeneration(_scene3DShaderRafActive, generation, ref _scene3DShaderScheduledRafGeneration))
            {
                topLevel.RequestAnimationFrame(_ => OnScene3DShaderAnimationFrame(generation));
            }
            return;
        }

        // Detached/headless fallback when no TopLevel compositor is attached.
        _scene3DShaderTimer ??= CreateScene3DShaderTimer();
        if (!_scene3DShaderTimer.IsEnabled)
        {
            _scene3DShaderTimer.Start();
        }
    }

    private void OnScene3DShaderAnimationFrame(long generation)
    {
        if (IsWindowClosingOrClosed
            || !TryConsumeScene3DShaderRafCallback(
                _scene3DShaderRafActive,
                generation,
                _scene3DShaderRafGeneration,
                ref _scene3DShaderScheduledRafGeneration))
        {
            return;
        }

        if (GLPreviewControl is { IsScene3DRenderingPaused: true })
        {
            StopScene3DShaderFrameLoop();
            return;
        }

        // Deterministic single-VSync order:
        // 1) Step walk physics / fly camera / avatar animation + Foot IK
        // 2) Capture cached camera pose + latest avatar snapshot & submit to GPU worker
        GLPreviewControl?.StepActiveNavigationFrameFromHost();
        TickScene3DShaderView();

        if (_scene3DShaderRafActive && generation == _scene3DShaderRafGeneration)
        {
            ScheduleNextScene3DShaderFrame();
        }
    }

    private bool ShouldRequestLohCompactionOnSceneTeardown(
        Scene3DShaderViewWorker? worker,
        Scene3DShaderAssetSession? session)
    {
        if (worker == null && session == null)
        {
            return false;
        }

        return _scene3DShaderMaterialStates.Count > 0
            || _scene3DShaderMeshTiers.Count > 0
            || _scene3DShaderHasRenderedUnifiedFrame
            || (session != null && session.TotalBundleOpenCount > 0)
            || GC.GetTotalMemory(forceFullCollection: false) >= 128L * 1024 * 1024;
    }

    private void StopScene3DShaderView(bool synchronousDispose = false)
    {
        _deferScene3DShaderViewStartDuringSceneLoad = false;
        _scene3DShaderEnabledFlag = ViewModel.Scene3DPreview.IsShaderViewEnabled;
        _scene3DShaderGeneration++;
        _scene3DShaderPresentedGeneration = 0;
        _scene3DShaderLatestD3D11PresentSeq = 0;
        _scene3DShaderLatestVulkanPresentSeq = 0;
        _scene3DShaderPendingTransitionSnapshot = null;
        _scene3DShaderPendingTransitionGeneration = 0;
        _scene3DShaderDeferredPresentRetry = false;
        StopScene3DShaderFrameLoop();
        _sceneGpuSurface?.InvalidatePendingPresents();

        var previousCts = Interlocked.Exchange(ref _scene3DShaderPrepCts, null);
        if (previousCts != null)
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
            previousCts.Dispose();
        }

        var worker = _scene3DShaderWorker;
        _scene3DShaderWorker = null;
        _scene3DShaderWorkerCreatedWithSharedPresent = false;
        _scene3DShaderWorkerUsesVulkanZeroCopy = false;
        _scene3DShaderWorkerBackendKind = null;
        _scene3DShaderWorkerAdapterLuid = null;
        var session = _scene3DShaderAssetSession;
        _scene3DShaderAssetSession = null;
        bool shouldCompactLoh = !ViewModel.Scene3DPreview.IsSceneModeActive
            && ShouldRequestLohCompactionOnSceneTeardown(worker, session);

        // Clear the GL control's pending frame synchronously BEFORE disposing the worker
        // so the GL render thread never dereferences a shared present handle from a torn-down device.
        GLPreviewControl?.SetScene3DShaderFrame(null);
        GLPreviewControl?.NativeScenePresentationActive = false;
        if (SceneGpuPreviewHost != null)
        {
            SceneGpuPreviewHost.IsVisible = false;
        }
        if (SceneOverlayHost != null)
        {
            SceneOverlayHost.IsVisible = false;
        }
        if (synchronousDispose)
        {
            _ = ResetSceneGpuSurfaceAsync();
        }
        else
        {
            _ = ResetSceneGpuSurfaceImportsAsync();
        }
        GLPreviewControl?.ClearVulkanZeroCopyCallbacks();
        GLPreviewControl?.SetSceneShaderGpuHiZActive(false);
        if (ViewModel.Scene3DPreview.IsSceneModeActive && !ViewModel.Scene3DPreview.IsShaderViewEnabled)
        {
            GLPreviewControl?.RequestDeferredGlFallbackSyncIfNeeded();
        }

        if (worker != null)
        {
            worker.ClearPendingWork();
        }

        if (synchronousDispose)
        {
            _scene3DShaderTransitionGate.DrainSynchronous(TimeSpan.FromSeconds(5));
            if (worker != null)
            {
                try { worker.Dispose(); } catch { }
            }
            if (session != null)
            {
                try { session.Dispose(); } catch { }
            }
        }
        else if (worker != null || session != null)
        {
            _ = _scene3DShaderTransitionGate.EnqueueTeardown(
                clearPending: null,
                disposeResources: () =>
                {
                    if (worker != null)
                    {
                        try { worker.Dispose(); } catch { }
                    }
                },
                awaitCompletion: async () =>
                {
                    if (worker != null)
                    {
                        try { await worker.Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                    }
                    if (session != null)
                    {
                        try { session.Dispose(); } catch { }
                    }
                },
                requestLohCompaction: shouldCompactLoh);
        }

        ClearScene3DShaderSceneState(clearStreamCaches: !ViewModel.Scene3DPreview.IsSceneModeActive);
        _scene3DShaderClock.Reset();
        ViewModel.Scene3DPreview.ShaderViewStatusText = string.Empty;
    }

    private void ClearScene3DShaderSceneState(bool clearStreamCaches = true)
    {
        _scene3DShaderSnapshot = null;
        _scene3DShaderMaterialKeys.Clear();
        _scene3DShaderMaterialStates.Clear();
        _scene3DShaderAnimatedMaterials.Clear();
        _scene3DShaderMaterialsRequiringFullMesh.Clear();
        _scene3DShaderDispatchedLiveOverrideVersions.Clear();
        _scene3DShaderReadyLiveOverrideMaterials.Clear();
        _scene3DShaderMeshTiers.Clear();
        _scene3DShaderDispatchedFastMeshIndices.Clear();
        _scene3DShaderFastUploadedMeshIndices.Clear();
        _scene3DShaderDispatchedSessionMeshes.Clear();
        _scene3DShaderUploadedSessionMeshKeys.Clear();
        _scene3DShaderDispatchedAnimatedMeshes.Clear();
        _scene3DShaderUploadedAnimatedMeshKeys.Clear();
        _scene3DShaderLatestDynamicMeshSeq.Clear();
        _scene3DShaderLoggedWarnings.Clear();
        _scene3DShaderLightmaps = FrozenDictionary<int, Scene3DLightmapEntry>.Empty;
        _scene3DShaderLoadedLightmapIndices.Clear();
        _scene3DShaderFailedLightmapIndices.Clear();
        _scene3DShaderDeferredInactiveLightmaps = null;
        _scene3DShaderDeferredLightmapLoading = false;
        _scene3DShaderEnvironmentLoadCompleted = false;
        _scene3DShaderReflectionProbeBounds = Array.Empty<Scene3DReflectionProbeBounds>();
        _scene3DShaderHasSkybox = false;
        _scene3DShaderFallbackTextureMeta.Clear();
        _scene3DEditTextureRequests.Clear();
        Volatile.Write(ref _scene3DShaderFallbackTextureSeq, 0);

        if (clearStreamCaches)
        {
            lock (_scene3DStreamCacheLock)
            {
                _scene3DShaderStreamUsageMap = null;
                _scene3DShaderPendingFastMeshes.Clear();
                _scene3DShaderPendingFastMeshBytes = 0;
            }
        }

        _scene3DShaderDrawStateSnapshot = Scene3DShaderDrawStateSnapshot.Empty;
        _scene3DShaderItemDenseCache = null;
        Interlocked.Exchange(ref _scene3DShaderDrawsPool, null);
        _scene3DShaderDrawStateDirty = true;
        Volatile.Write(ref _scene3DShaderNextMaterialKey, 0);
        Volatile.Write(ref _scene3DShaderEmittedWarningCount, 0);
        _scene3DShaderConsecutiveSharedBusyCount = 0;
        _scene3DShaderPreparing = false;
        _scene3DShaderAssetsChanged = false;
        _scene3DShaderHasMoreToPrepare = false;
        _scene3DShaderPreparationOrder = null;
        _scene3DShaderUrgentFullMeshUpgrades.Clear();
        _scene3DShaderMaterialMeshIndex = null;
        _scene3DShaderNextPrepItem = 0;
        _scene3DShaderPrepUses2DRenderer = null;
        _scene3DShaderPrepShowInactive = null;
        _scene3DShaderHasAnimatedVisibleDraws = false;
        _scene3DShaderHasRenderedUnifiedFrame = false;
        _scene3DShaderNeedsFrameRefresh = false;
        _scene3DShaderPendingOccluderDirtyFromWave = false;
        _scene3DShaderRenderSequence = 0;
        _scene3DShaderLastAppliedRenderSequence = 0;
        _scene3DShaderLastCapturedDirtyVersion = -1;
        _scene3DShaderLastCapturedOverrideVersion = 0;
        _scene3DShaderLastCapturedView = default;
        _scene3DShaderLastCapturedProj = default;
        _scene3DShaderLastCapturedWidth = 0;
        _scene3DShaderLastCapturedHeight = 0;
        _scene3DShaderLastCapturedGpuOcclusion = false;
        _scene3DShaderResizeDebouncer.Reset();
        _scene3DShaderLastAnimatedRenderTimestamp = 0;
        _scene3DShaderLastStreamingRenderTimestamp = 0;
        _scene3DShaderLastStatusUpdateTimestamp = 0;
        Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        _scene3DShaderLastRenderedCount = 0;
        _scene3DShaderLastRealDrawCount = 0;
        _scene3DShaderLastFallbackDrawCount = 0;
        _scene3DShaderLastDisplayMode = Scene3DDisplayMode.LitPbr;
    }

    private Scene3DDisplayMode GetActiveScene3DDisplayMode()
    {
        if (GLPreviewControl != null)
        {
            return GLPreviewControl.ResolveCurrentScene3DDisplayMode();
        }

        int modeIndex = Math.Clamp(
            ViewModel.Scene3DPreview.SelectedDisplayModeIndex,
            0,
            (int)Scene3DDisplayMode.ShadingHeatmap);
        return (Scene3DDisplayMode)modeIndex;
    }

    private DispatcherTimer CreateScene3DShaderTimer()
    {
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(Scene3DShaderViewIntervalMs) };
        timer.Tick += (_, _) =>
        {
            // When MainWindow.PreviewRouting restarts _scene3DShaderTimer on tab return,
            // promote cleanly onto VSync-aligned RequestAnimationFrame when attached.
            if (TopLevel.GetTopLevel(this) != null)
            {
                timer.Stop();
                EnsureScene3DShaderFrameLoopRunning();
                GLPreviewControl?.StepActiveNavigationFrameFromHost();
                TickScene3DShaderView();
                return;
            }

            GLPreviewControl?.StepActiveNavigationFrameFromHost();
            TickScene3DShaderView();
        };
        return timer;
    }

    private void SyncSceneOverlayHostVisibility(bool allowOverlay, bool invalidate = true)
    {
        if (SceneOverlayHost == null)
        {
            return;
        }

        bool hasOverlay = allowOverlay && GLPreviewControl?.HasActiveSceneOverlayContent() == true;
        bool visibilityChanged = SceneOverlayHost.IsVisible != hasOverlay;
        if (visibilityChanged)
        {
            SceneOverlayHost.IsVisible = hasOverlay;
        }
        if (hasOverlay && (invalidate || visibilityChanged))
        {
            GLPreviewControl?.InvalidateSceneOverlay();
        }
    }

    private void WakeDeferredPresentRetryIfNeeded(int generation)
    {
        if (!IsScenePresentGenerationCurrent(generation))
        {
            return;
        }

        bool needsWake = _scene3DShaderDeferredPresentRetry
            || _scene3DShaderNeedsFrameRefresh
            || _scene3DShaderConsecutiveSharedBusyCount > 0
            || (GLPreviewControl != null && GLPreviewControl.SceneShaderDirtyVersion != _scene3DShaderLastCapturedDirtyVersion);
        if (!needsWake)
        {
            return;
        }

        _scene3DShaderDeferredPresentRetry = false;
        TickScene3DShaderView();
    }

    private static D3D11ShaderPreviewRenderer.SceneRenderer CreateScene3DShaderRenderer(
        long? preferredAdapterLuid,
        bool enableSharedPresent)
    {
        try
        {
            return new D3D11ShaderPreviewRenderer.SceneRenderer(preferredAdapterLuid, enableSharedPresent, singleThreaded: true);
        }
        catch (Exception ex)
        {
            throw new Scene3DShaderDeviceInitializationException(ex.Message, ex);
        }
    }

    private static bool IsFatalShaderDeviceException(Exception ex)
    {
        for (Exception? current = ex; current != null; current = current.InnerException)
        {
            if (current is Scene3DShaderDeviceInitializationException
                or PlatformNotSupportedException
                or DllNotFoundException)
            {
                return true;
            }
        }

        return false;
    }

    private void HandleFatalScene3DShaderDeviceFailure(int generation, string reason)
    {
        if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
        {
            return;
        }

        LogScene3DShaderWarningOnce("device-init", reason, $"Scene shader view device initialization failed: {reason}");
        _scene3DShaderDeviceFailed = true;
        StopScene3DShaderView();
        _scene3DShaderEnabledFlag = false;
        ViewModel.Scene3DPreview.ShaderViewStatusText = "Real shaders unavailable: GPU shader backend could not be initialized.";
    }

    private void LogScene3DShaderWarningOnce(string key, string reason, string message)
    {
        if (!_scene3DShaderLoggedWarnings.TryAdd((key ?? string.Empty, reason ?? string.Empty), 0))
        {
            return;
        }

        if (Interlocked.Increment(ref _scene3DShaderEmittedWarningCount) <= Scene3DShaderMaxLoggedWarningsPerSession)
        {
            Logger.Warning(message);
        }
    }

    private Scene3DShaderDrawStateSnapshot GetOrBuildScene3DShaderDrawStateSnapshot()
    {
        if (!_scene3DShaderDrawStateDirty)
        {
            return _scene3DShaderDrawStateSnapshot;
        }

        var readyMeshes = new HashSet<int>();
        var fastUploadedMeshes = new HashSet<int>();
        foreach (var kvp in _scene3DShaderMeshTiers)
        {
            if (kvp.Value is Scene3DShaderMeshTier.FastUploaded or Scene3DShaderMeshTier.FullReady or Scene3DShaderMeshTier.CompactOnly)
            {
                readyMeshes.Add(kvp.Key);
            }
            if (kvp.Value == Scene3DShaderMeshTier.FastUploaded)
            {
                fastUploadedMeshes.Add(kvp.Key);
            }
        }

        _scene3DShaderDrawStateSnapshot = new Scene3DShaderDrawStateSnapshot(
            new Dictionary<int, Scene3DShaderAssetState>(_scene3DShaderMaterialStates),
            new HashSet<int>(_scene3DShaderAnimatedMaterials),
            fastUploadedMeshes,
            new HashSet<int>(_scene3DShaderMaterialsRequiringFullMesh),
            new HashSet<int>(_scene3DShaderReadyLiveOverrideMaterials),
            readyMeshes,
            new HashSet<int>(_scene3DShaderUploadedSessionMeshKeys),
            new HashSet<int>(_scene3DShaderUploadedAnimatedMeshKeys),
            new HashSet<int>(_scene3DShaderLoadedLightmapIndices),
            new HashSet<int>(_scene3DShaderFailedLightmapIndices),
            _scene3DShaderEnvironmentLoadCompleted,
            _scene3DShaderLightmaps,
            _scene3DShaderReflectionProbeBounds);
        _scene3DShaderDrawStateDirty = false;
        return _scene3DShaderDrawStateSnapshot;
    }

    private void DispatchFallbackTextureGpuUploads(
        Scene3DShaderViewWorker worker,
        Scene3DPreviewSnapshot snapshot,
        Scene3DStreamTextureUsageMap usageMap,
        IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)> batch,
        int generation,
        CancellationToken prepToken)
    {
        if (batch == null || batch.Count == 0)
        {
            return;
        }

        var srgbIndices = usageMap.SrgbIndices;
        var linearIndices = usageMap.LinearIndices;
        var baseMapIndices = usageMap.BaseMapIndices;
        int snapshotHash = RuntimeHelpers.GetHashCode(snapshot);

        _ = Task.Run(async () =>
        {
            var prepared = new List<(int TextureIndex, int Width, int Height, bool HasTransparentPixels, bool PreserveAlpha, ShaderPreviewTexture? SrgbTex, ShaderPreviewTexture? LinearTex)>(batch.Count);
            for (int i = 0; i < batch.Count; i++)
            {
                if (prepToken.IsCancellationRequested)
                {
                    return;
                }

                var entry = batch[i];
                bool isBaseMap = baseMapIndices.Contains(entry.TextureIndex);
                bool needSrgb = srgbIndices.Contains(entry.TextureIndex);
                bool needLinear = linearIndices.Contains(entry.TextureIndex);
                if (!needSrgb && !needLinear)
                {
                    needSrgb = true;
                }

                bool hasTransparent = (entry.PreserveAlpha || isBaseMap)
                    && MeshPreviewControl.HasTransparentPixels(entry.Rgba);

                string baseKey = $"scene-fb-tex:{snapshotHash}:{entry.TextureIndex}";
                byte[] bottomUp = FlipRgbaRowsVertically(entry.Rgba, entry.Width, entry.Height);
                ShaderPreviewTexture? srgbTex = needSrgb
                    ? CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, entry.Width, entry.Height, srgb: true, $"{baseKey}:srgb")
                    : null;
                ShaderPreviewTexture? linTex = needLinear
                    ? CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, entry.Width, entry.Height, srgb: false, $"{baseKey}:lin")
                    : null;
                prepared.Add((entry.TextureIndex, entry.Width, entry.Height, hasTransparent, entry.PreserveAlpha, srgbTex, linTex));
            }

            if (prepared.Count == 0)
            {
                return;
            }

            try
            {
                await worker.EnqueueUploadAsync(renderer =>
                {
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        var item = prepared[i];
                        if (item.SrgbTex != null)
                        {
                            renderer.UploadFallbackSceneTexture(item.TextureIndex, item.SrgbTex, srgb: true);
                        }
                        if (item.LinearTex != null)
                        {
                            renderer.UploadFallbackSceneTexture(item.TextureIndex, item.LinearTex, srgb: false);
                        }
                    }
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
            {
                Dispatcher.UIThread.Post(() => HandleFatalScene3DShaderDeviceFailure(generation, ex.Message), Scene3DShaderWaveCompletionPriority);
                return;
            }
            catch (Exception ex)
            {
                LogScene3DShaderWarningOnce("fallback-tex-upload", ex.Message, $"Fallback PBR texture upload skipped: {ex.Message}");
                return;
            }

            // Retain ONLY lightweight metadata after GPU upload completes; CPU RGBA arrays are GC-eligible immediately.
            var uploadedMeta = new (int TextureIndex, Scene3DFallbackTextureMetadata Meta)[prepared.Count];
            for (int i = 0; i < prepared.Count; i++)
            {
                var item = prepared[i];
                int version = Interlocked.Increment(ref _scene3DShaderFallbackTextureSeq);
                uploadedMeta[i] = (
                    item.TextureIndex,
                    new Scene3DFallbackTextureMetadata(
                        Width: item.Width,
                        Height: item.Height,
                        HasTransparentPixels: item.HasTransparentPixels,
                        PreserveAlpha: item.PreserveAlpha,
                        HasSrgbGpu: item.SrgbTex != null,
                        HasLinearGpu: item.LinearTex != null,
                        Version: version));
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                for (int i = 0; i < uploadedMeta.Length; i++)
                {
                    _scene3DShaderFallbackTextureMeta[uploadedMeta[i].TextureIndex] = uploadedMeta[i].Meta;
                }

                _scene3DShaderAssetsChanged = true;
                TickScene3DShaderView();
            }, Scene3DShaderWaveCompletionPriority);
        }, prepToken);
    }

    internal void OnScene3DShaderStreamedMeshBatch(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch)
    {
        if (snapshot == null || batch == null || batch.Count == 0 || IsWindowClosingOrClosed)
        {
            return;
        }

        EnsureStreamCacheBoundToSnapshot(snapshot);
        if (!_scene3DShaderEnabledFlag)
        {
            return;
        }

        var toUpload = new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(batch.Count);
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
            return;
        }

        bool workerReadyForSnapshot = _scene3DShaderWorker != null && ReferenceEquals(_scene3DShaderSnapshot, snapshot);
        if (!workerReadyForSnapshot) StagePendingFastMeshes(snapshot, toUpload);

        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed
                || !ReferenceEquals(snapshot, _scene3DShaderStreamUsageMap?.Snapshot))
            {
                return;
            }

            if (!ViewModel.Scene3DPreview.IsShaderViewEnabled)
            {
                _scene3DShaderEnabledFlag = false;
                return;
            }

            if (_scene3DShaderWorker == null || !ReferenceEquals(snapshot, _scene3DShaderSnapshot))
            {
                if (workerReadyForSnapshot)
                {
                    StagePendingFastMeshes(snapshot, toUpload);
                }
                TickScene3DShaderView();
                if (_scene3DShaderWorker == null || !ReferenceEquals(snapshot, _scene3DShaderSnapshot))
                {
                    return;
                }
            }

            DispatchFastFallbackMeshUploads(
                _scene3DShaderWorker,
                toUpload,
                _scene3DShaderGeneration,
                _scene3DShaderPrepCts?.Token ?? CancellationToken.None);
        }, DispatcherPriority.Render);
    }

    private void StagePendingFastMeshes(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> entries)
    {
        lock (_scene3DStreamCacheLock)
        {
            if (!ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot))
            {
                return;
            }

            for (int i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                if (_scene3DShaderPendingFastMeshes.ContainsKey(entry.MeshIndex))
                {
                    continue;
                }

                long bytes = entry.Payload.EstimatedCpuBytes;
                if (_scene3DShaderPendingFastMeshBytes + bytes <= Scene3DShaderMaxPendingFastMeshBytes)
                {
                    _scene3DShaderPendingFastMeshes[entry.MeshIndex] = entry.Payload;
                    _scene3DShaderPendingFastMeshBytes += bytes;
                }
            }
        }

    }

    internal static Scene3DStreamTextureUsageMap BuildStreamTextureUsageMap(Scene3DPreviewSnapshot snapshot)
    {
        var srgb = new HashSet<int>();
        var linear = new HashSet<int>();
        var baseMaps = new HashSet<int>();
        var items = snapshot.Items;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item == null) continue;
            if (item.TextureIndex >= 0)
            {
                baseMaps.Add(item.TextureIndex);
                srgb.Add(item.TextureIndex);
            }
            if (item.EmissionTextureIndex >= 0)
            {
                srgb.Add(item.EmissionTextureIndex);
            }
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
                    (map.Srgb ? srgb : linear).Add(map.TextureIndex);
                    if (map.Srgb) baseMaps.Add(map.TextureIndex);
                }
            }
        }

        return new Scene3DStreamTextureUsageMap(snapshot, srgb, linear, baseMaps);
    }

    internal Scene3DStreamTextureUsageMap EnsureStreamCacheBoundToSnapshot(Scene3DPreviewSnapshot snapshot)
    {
        var existing = _scene3DShaderStreamUsageMap;
        if (existing != null && ReferenceEquals(existing.Snapshot, snapshot))
        {
            return existing;
        }

        lock (_scene3DStreamCacheLock)
        {
            existing = _scene3DShaderStreamUsageMap;
            if (existing != null && ReferenceEquals(existing.Snapshot, snapshot))
            {
                return existing;
            }

            // Build immutable texture classification sets BEFORE publishing the new snapshot binding
            // so concurrent streaming threads never observe empty/stale sRGB/Linear sets.
            var built = BuildStreamTextureUsageMap(snapshot);
            _scene3DShaderPendingFastMeshes.Clear();
            _scene3DShaderPendingFastMeshBytes = 0;
            _scene3DShaderStreamUsageMap = built;
            return built;
        }
    }

    private bool TryGetPendingFastMesh(Scene3DPreviewSnapshot snapshot, int meshIndex, out Scene3DMeshGeometryPayload? payload)
    {
        lock (_scene3DStreamCacheLock)
        {
            if (ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot)
                && _scene3DShaderPendingFastMeshes.TryGetValue(meshIndex, out payload))
            {
                return true;
            }
        }

        payload = null;
        return false;
    }

    private void RemovePendingFastMesh(Scene3DPreviewSnapshot snapshot, int meshIndex)
    {
        lock (_scene3DStreamCacheLock)
        {
            if (ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot)
                && _scene3DShaderPendingFastMeshes.Remove(meshIndex, out var removedPayload))
            {
                _scene3DShaderPendingFastMeshBytes = Math.Max(0L, _scene3DShaderPendingFastMeshBytes - removedPayload.EstimatedCpuBytes);
            }
        }
    }

    private void RemovePendingFastMeshes(
        Scene3DPreviewSnapshot? snapshot,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> entries)
    {
        if (snapshot == null || entries.Count == 0)
        {
            return;
        }

        lock (_scene3DStreamCacheLock)
        {
            if (!ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot) || _scene3DShaderPendingFastMeshes.Count == 0)
            {
                return;
            }

            for (int i = 0; i < entries.Count; i++)
            {
                if (_scene3DShaderPendingFastMeshes.Remove(entries[i].MeshIndex, out var removedPayload))
                {
                    _scene3DShaderPendingFastMeshBytes = Math.Max(0L, _scene3DShaderPendingFastMeshBytes - removedPayload.EstimatedCpuBytes);
                }
            }
        }
    }

    private List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> SnapshotPendingFastMeshes(Scene3DPreviewSnapshot snapshot)
    {
        lock (_scene3DStreamCacheLock)
        {
            if (!ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot) || _scene3DShaderPendingFastMeshes.Count == 0)
            {
                return new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(0);
            }

            var list = new List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>(_scene3DShaderPendingFastMeshes.Count);
            foreach (var kvp in _scene3DShaderPendingFastMeshes)
            {
                list.Add((kvp.Key, kvp.Value));
            }
            return list;
        }
    }

    internal static void UploadPreparedScene3DShaderMesh(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        int meshKey,
        PreparedScene3DShaderMesh preparedMesh)
    {
        ArgumentNullException.ThrowIfNull(renderer);
        ArgumentNullException.ThrowIfNull(preparedMesh);

        if (preparedMesh.PrepackedSplit is { } prepacked)
        {
            renderer.AddPrepackedMesh(
                meshKey,
                prepacked.Stream0,
                prepacked.Stream1,
                prepacked.Stream2,
                prepacked.Indices,
                prepacked.LocalMin,
                prepacked.LocalMax);
        }
        else
        {
            renderer.AddMesh(meshKey, preparedMesh.Vertices, preparedMesh.Indices);
        }
    }

    internal static PreparedScene3DShaderMesh BuildPrepackedFromPayload(Scene3DMeshGeometryPayload payload)
    {
        ArgumentNullException.ThrowIfNull(payload);
        try
        {
            if (payload.SourceMesh != null)
            {
                var fromSource = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(
                    payload.SourceMesh,
                    payload.FirstSubMesh,
                    payload.SubMeshCount);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), fromSource.Indices)
                {
                    HasFullVertexData = true,
                    Occluder = payload.OccluderMesh,
                    PrepackedSplit = fromSource
                };
            }

            var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMeshFromInterleaved(
                payload.InterleavedPosNormUv,
                payload.Indices,
                payload.Uv1);
            return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
            {
                HasFullVertexData = false,
                Occluder = payload.OccluderMesh,
                PrepackedSplit = prepacked
            };
        }
        catch
        {
            return Scene3DShaderAssetSession.ConvertPayloadToVertices(payload);
        }
    }

    internal static PreparedScene3DShaderMesh BuildPrepackedFromAnimatedFrame(Scene3DAnimatedMeshFrame frame)
    {
        try
        {
            if (frame.SourceMesh != null && frame.UnityPositions != null)
            {
                var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(
                    frame.SourceMesh,
                    frame.FirstSubMesh,
                    frame.SubMeshCount,
                    frame.UnityPositions,
                    frame.UnityNormals);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
                {
                    HasFullVertexData = true,
                    PrepackedSplit = prepacked
                };
            }

            if (frame.SourceMesh != null && (frame.Vertices == null || frame.Vertices.Length == 0))
            {
                var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMesh(
                    frame.SourceMesh,
                    frame.FirstSubMesh,
                    frame.SubMeshCount);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
                {
                    HasFullVertexData = true,
                    PrepackedSplit = prepacked
                };
            }

            if (frame.Vertices != null && frame.Indices != null)
            {
                var prepacked = ShaderPreviewRenderer.BuildDirectSplitSceneMeshFromInterleaved(frame.Vertices, frame.Indices);
                return new PreparedScene3DShaderMesh(Array.Empty<ShaderPreviewRenderer.Vertex>(), prepacked.Indices)
                {
                    HasFullVertexData = false,
                    PrepackedSplit = prepacked
                };
            }
        }
        catch
        {
        }

        return Scene3DShaderAssetSession.BuildAnimatedMeshVertices(frame);
    }

    private void DispatchFastFallbackMeshUploads(
        Scene3DShaderViewWorker worker,
        IReadOnlyList<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> batch,
        int generation,
        CancellationToken prepToken)
    {
        if (_scene3DShaderSnapshot is not { } activeSnap) return;
        List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)>? eligible = null;
        for (int i = 0; i < batch.Count; i++)
        {
            var item = batch[i];
            if ((!_scene3DShaderMeshTiers.TryGetValue(item.MeshIndex, out var tier) || tier == Scene3DShaderMeshTier.None)
                && _scene3DShaderDispatchedFastMeshIndices.Add(item.MeshIndex))
            {
                eligible ??= new List<(int, Scene3DMeshGeometryPayload)>(batch.Count);
                eligible.Add(item);
            }
        }

        if (eligible == null || eligible.Count == 0)
        {
            RemovePendingFastMeshes(activeSnap, batch);
            return;
        }

        _ = Task.Run(async () =>
        {
            List<int>? uploadedIndices = null;
            try
            {
                prepToken.ThrowIfCancellationRequested();
                var builtBatch = new List<(int MeshIndex, PreparedScene3DShaderMesh Built)>(eligible.Count);
                await _scene3DShaderFastMeshConvertGate.WaitAsync(prepToken).ConfigureAwait(false);
                try
                {
                    for (int i = 0; i < eligible.Count; i++)
                    {
                        if (prepToken.IsCancellationRequested)
                        {
                            return;
                        }

                        var (meshIndex, payload) = eligible[i];
                        try
                        {
                            var built = BuildPrepackedFromPayload(payload);
                            builtBatch.Add((meshIndex, built));
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch
                        {
                        }
                    }
                }
                finally
                {
                    _scene3DShaderFastMeshConvertGate.Release();
                }

                if (builtBatch.Count == 0)
                {
                    return;
                }

                // Enqueue the entire incoming mesh batch in ONE worker upload item instead of 1 per mesh.
                uploadedIndices = await worker.EnqueueUploadAsync(renderer =>
                {
                    var applied = new List<int>(builtBatch.Count);
                    for (int i = 0; i < builtBatch.Count; i++)
                    {
                        var (meshIndex, built) = builtBatch[i];
                        if (!renderer.HasMesh(meshIndex))
                        {
                            UploadPreparedScene3DShaderMesh(renderer, meshIndex, built);
                            applied.Add(meshIndex);
                        }
                    }
                    return applied;
                }, prepToken).ConfigureAwait(false);

            }
            catch (OperationCanceledException)
            {
            }
            catch
            {
            }
            finally
            {
                RemovePendingFastMeshes(activeSnap, eligible);

                var capturedUploaded = uploadedIndices;
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                    {
                        return;
                    }

                    for (int i = 0; i < eligible.Count; i++)
                    {
                        _scene3DShaderDispatchedFastMeshIndices.Remove(eligible[i].MeshIndex);
                    }

                    if (capturedUploaded == null || capturedUploaded.Count == 0)
                    {
                        return;
                    }

                    bool anyAdded = false;
                    bool showInactive = ViewModel.Scene3DPreview.ShowInactiveObjects;
                    var matMeshIndex = _scene3DShaderMaterialMeshIndex;
                    for (int i = 0; i < capturedUploaded.Count; i++)
                    {
                        int idx = capturedUploaded[i];
                        _scene3DShaderFastUploadedMeshIndices[idx] = 0;
                        if (!_scene3DShaderMeshTiers.TryGetValue(idx, out var tier) || tier == Scene3DShaderMeshTier.None)
                        {
                            var assignedTier = activeSnap.UniqueMeshes[idx].TerrainPatch.HasValue
                                ? Scene3DShaderMeshTier.FullReady : Scene3DShaderMeshTier.FastUploaded;
                            _scene3DShaderMeshTiers[idx] = assignedTier;
                            anyAdded = true;

                            // If an already-ready material using this mesh requires full vertex attributes,
                            // queue an immediate full-mesh upgrade on the very next prep wave.
                            if (assignedTier == Scene3DShaderMeshTier.FastUploaded
                                && matMeshIndex != null
                                && (showInactive || matMeshIndex.ActiveMeshIndices.Contains(idx))
                                && matMeshIndex.MaterialsByMeshIndex.TryGetValue(idx, out var matKeys))
                            {
                                for (int m = 0; m < matKeys.Length; m++)
                                {
                                    if (_scene3DShaderMaterialsRequiringFullMesh.Contains(matKeys[m]))
                                    {
                                        _scene3DShaderUrgentFullMeshUpgrades.Add(idx);
                                        _scene3DShaderHasMoreToPrepare = true;
                                        break;
                                    }
                                }
                            }
                        }
                    }

                    if (anyAdded)
                    {
                        _scene3DShaderDrawStateDirty = true;
                        _scene3DShaderAssetsChanged = true;
                        TickScene3DShaderView();
                    }
                }, DispatcherPriority.Render);
            }
        });
    }

    private void TickScene3DShaderView()
    {
        if (!ViewModel.Scene3DPreview.IsShaderViewEnabled
            || _scene3DShaderDeviceFailed
            || !ViewModel.Scene3DPreview.IsSceneModeActive
            || IsWindowClosingOrClosed
            || WindowState == WindowState.Minimized
            || GLPreviewControl == null
            || GLPreviewControl.IsScene3DRenderingPaused)
        {
            return;
        }

        var activeDisplayMode = GetActiveScene3DDisplayMode();
        bool meshDebugBlocksComposite = ViewModel.Scene3DPreview.IsMeshDebugModeActive;
        bool displayModeChanged = activeDisplayMode != _scene3DShaderLastDisplayMode;
        if (!MeshPreviewControl.IsSceneShaderCompositeAllowed(activeDisplayMode) || meshDebugBlocksComposite)
        {
            _scene3DShaderLastDisplayMode = activeDisplayMode;
            _scene3DShaderNeedsFrameRefresh = true;
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
            if (displayModeChanged || meshDebugBlocksComposite || _scene3DShaderLastRenderedCount != 0 || _scene3DShaderHasRenderedUnifiedFrame)
            {
                _scene3DShaderHasRenderedUnifiedFrame = false;
                GLPreviewControl.NativeScenePresentationActive = false;
                GLPreviewControl.SetScene3DShaderFrame(null);
                if (SceneGpuPreviewHost != null)
                {
                    SceneGpuPreviewHost.IsVisible = false;
                }
                if (SceneOverlayHost != null)
                {
                    SceneOverlayHost.IsVisible = false;
                }
                UpdateScene3DShaderStatus(0, force: false);
            }
            return;
        }

        if (displayModeChanged)
        {
            _scene3DShaderLastDisplayMode = activeDisplayMode;
            _scene3DShaderNeedsFrameRefresh = true;
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        }

        // True live 60 FPS on camera/user input; coalesce streaming redraws while actively loading; stay 0% CPU when static.
        long dirtyVersion = GLPreviewControl.SceneShaderDirtyVersion;
        bool showInactiveObjects = ViewModel.Scene3DPreview.ShowInactiveObjects;
        bool needsAnimatedRefresh = _scene3DShaderHasAnimatedVisibleDraws
            && ElapsedMillisecondsSince(_scene3DShaderLastAnimatedRenderTimestamp) >= Scene3DShaderAnimatedIdleIntervalMs;
        bool needsMorePrep = !_scene3DShaderPreparing && (_scene3DShaderHasMoreToPrepare
            || _scene3DShaderUrgentFullMeshUpgrades.Count > 0
            || _scene3DShaderPrepUses2DRenderer != ViewModel.Scene3DPreview.Uses2DRenderer
            || (showInactiveObjects && _scene3DShaderPrepShowInactive != true));
        bool isStreamingActiveBeforeTick = _scene3DShaderPreparing || needsMorePrep;
        bool streamingRedrawReady = !isStreamingActiveBeforeTick
            || !_scene3DShaderHasRenderedUnifiedFrame
            || ElapsedMillisecondsSince(_scene3DShaderLastStreamingRenderTimestamp) >= Scene3DShaderStreamingRedrawIntervalMs;

        if (_scene3DShaderSnapshot != null
            && _scene3DShaderWorker != null
            && dirtyVersion == _scene3DShaderLastCapturedDirtyVersion
            && !(_scene3DShaderAssetsChanged && streamingRedrawReady)
            && !_scene3DShaderNeedsFrameRefresh
            && !(needsAnimatedRefresh && streamingRedrawReady)
            && !needsMorePrep)
        {
            if (_scene3DShaderHasRenderedUnifiedFrame)
            {
                SyncSceneOverlayHostVisibility(
                    allowOverlay: GLPreviewControl.NativeScenePresentationActive,
                    invalidate: false);
            }
            return;
        }

        // Coalesce GPU target & present-ring reallocations during continuous window/splitter drags:
        // discrete size changes render immediately, while rapid consecutive changes defer until 65 ms settle.
        if (_scene3DShaderWorker != null
            && _scene3DShaderAssetSession != null
            && _scene3DShaderSnapshot != null
            && ReferenceEquals(_scene3DShaderSnapshot, ViewModel.Scene3DPreview.CurrentSnapshot)
            && _scene3DShaderPendingTransitionSnapshot == null)
        {
            double renderScale = TopLevel.GetTopLevel(GLPreviewControl)?.RenderScaling ?? 1.0;
            var (pendingW, pendingH) = MeshPreviewControl.ComputeSceneShaderTargetSize(
                GLPreviewControl.Bounds.Width,
                GLPreviewControl.Bounds.Height,
                renderScale,
                isInteractiveQuality: false);
            double nowMs = Stopwatch.GetTimestamp() * (1000.0 / Stopwatch.Frequency);
            if (_scene3DShaderResizeDebouncer.ShouldDeferResize(pendingW, pendingH, nowMs))
            {
                _scene3DShaderNeedsFrameRefresh = true;
                EnsureScene3DShaderFrameLoopRunning();
                return;
            }
        }

        // Mailbox coalescing: do NOT stall on worker.IsRenderBusy!
        // Capture the latest camera + Walk Avatar pose immediately and supersede _pendingRender
        // so the worker starts the newest frame with zero idle bubble as soon as the active frame finishes.
        // (_shaderViewItemsRing and _nativeWalkAvatarSkinRing have 8 slots for safe concurrent access.)
        var request = GLPreviewControl.CaptureScene3DShaderViewRequest();
        if (request == null || !ReferenceEquals(request.Snapshot, ViewModel.Scene3DPreview.CurrentSnapshot))
        {
            return;
        }

        var worker = _scene3DShaderWorker;
        if (_scene3DShaderPendingTransitionSnapshot != null
            && ReferenceEquals(request.Snapshot, _scene3DShaderPendingTransitionSnapshot)
            && _scene3DShaderPendingTransitionGeneration == _scene3DShaderGeneration)
        {
            // Serialized teardown or in-place GPU reset of the previous scene is still draining off the UI thread;
            // initialization will resume automatically via the continuation once ready.
            return;
        }

        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        bool isOpenGlPrimary = preferredBackend == ShaderPreviewBackendKind.OpenGL;
        bool isNativeD3D11Primary = preferredBackend == ShaderPreviewBackendKind.Direct3D11;
        if (worker == null && isOpenGlPrimary
            && GLPreviewControl.SharedOpenGlViewport == null)
            return;

        bool backendChanged = worker != null && _scene3DShaderWorkerBackendKind != preferredBackend;
        bool zeroCopyUpgradedAfterGlInit = worker != null
            && !_scene3DShaderWorkerUsesVulkanZeroCopy
            && !isNativeD3D11Primary
            && GLPreviewControl.SupportsZeroCopyD3D11Interop
            && (!_scene3DShaderWorkerCreatedWithSharedPresent
                || _scene3DShaderWorkerAdapterLuid != GLPreviewControl.PreferredD3D11AdapterLuid);
        bool isNewSnapshot = false;
        if (worker == null
            || _scene3DShaderAssetSession == null
            || !ReferenceEquals(request.Snapshot, _scene3DShaderSnapshot)
            || backendChanged
            || (isOpenGlPrimary && !ReferenceEquals(worker.OpenGlViewport, GLPreviewControl.SharedOpenGlViewport))
            || zeroCopyUpgradedAfterGlInit)
        {
            isNewSnapshot = true;
            ResetWorkerForNewSnapshot(request);
            worker = _scene3DShaderWorker;
            if (worker == null || _scene3DShaderAssetSession == null)
            {
                return;
            }
        }

        var session = _scene3DShaderAssetSession!;
        bool dirtyChanged = isNewSnapshot || dirtyVersion != _scene3DShaderLastCapturedDirtyVersion;
        bool occluderDirtyFromWave = _scene3DShaderPendingOccluderDirtyFromWave;
        _scene3DShaderPendingOccluderDirtyFromWave = false;
        bool gpuOcclusionChanged = isNewSnapshot || request.EnableGpuOcclusionCulling != _scene3DShaderLastCapturedGpuOcclusion;
        bool cameraOrViewportChanged = isNewSnapshot
            || request.ViewRightHanded != _scene3DShaderLastCapturedView
            || request.ProjectionOpenGl != _scene3DShaderLastCapturedProj
            || request.PixelWidth != _scene3DShaderLastCapturedWidth
            || request.PixelHeight != _scene3DShaderLastCapturedHeight;
        bool overrideVersionChanged = isNewSnapshot || request.OverrideVersion != _scene3DShaderLastCapturedOverrideVersion;
        bool isImmediateUserOrCameraInput = isNewSnapshot
            || _scene3DShaderNeedsFrameRefresh
            || !_scene3DShaderHasRenderedUnifiedFrame
            || cameraOrViewportChanged
            || gpuOcclusionChanged
            || overrideVersionChanged
            || (dirtyChanged && !occluderDirtyFromWave);

        if (cameraOrViewportChanged || (dirtyChanged && !occluderDirtyFromWave && GLPreviewControl.IsWalkModeActive))
        {
            worker.NotifyInteractiveMotion();
        }

        _scene3DShaderLastCapturedDirtyVersion = dirtyVersion;
        _scene3DShaderLastCapturedOverrideVersion = request.OverrideVersion;
        _scene3DShaderLastCapturedView = request.ViewRightHanded;
        _scene3DShaderLastCapturedProj = request.ProjectionOpenGl;
        _scene3DShaderLastCapturedWidth = request.PixelWidth;
        _scene3DShaderLastCapturedHeight = request.PixelHeight;
        _scene3DShaderLastCapturedGpuOcclusion = request.EnableGpuOcclusionCulling;
        var prepToken = _scene3DShaderPrepCts?.Token ?? CancellationToken.None;
        int generation = _scene3DShaderGeneration;

        SyncLiveOverrideFallbackMaterials(worker, request, generation, prepToken);

        // If a live transform override activated previously hidden items, make sure the prep loop picks them up.
        if (overrideVersionChanged && !_scene3DShaderHasMoreToPrepare && HasUnpreparedVisibleItem(request))
        {
            _scene3DShaderHasMoreToPrepare = true;
        }

        bool shouldStartPrepWave = !_scene3DShaderPreparing
            && (_scene3DShaderHasMoreToPrepare
                || _scene3DShaderUrgentFullMeshUpgrades.Count > 0
                || _scene3DShaderPrepUses2DRenderer != request.Uses2DRenderer
                || (showInactiveObjects && _scene3DShaderPrepShowInactive != true));
        if (shouldStartPrepWave)
        {
            TryStartNextScene3DShaderPrepWave(worker, session, request, showInactiveObjects, generation, prepToken);
        }

        SyncDynamicScene3DShaderMeshes(worker, request, generation, prepToken);

        if (!dirtyChanged
            && !_scene3DShaderAssetsChanged
            && !_scene3DShaderNeedsFrameRefresh
            && !needsAnimatedRefresh)
        {
            return;
        }

        bool isStreamingActive = _scene3DShaderPreparing || _scene3DShaderHasMoreToPrepare || _scene3DShaderUrgentFullMeshUpgrades.Count > 0;
        if (!ShouldScheduleScene3DShaderRender(
                isStreamingActive,
                isImmediateUserOrCameraInput,
                _scene3DShaderHasRenderedUnifiedFrame,
                worker.IsRenderBusy,
                ElapsedMillisecondsSince(_scene3DShaderLastStreamingRenderTimestamp)))
        {
            // Keep _scene3DShaderAssetsChanged armed so the coalesced redraw runs as soon as the window elapses or streaming finishes.
            return;
        }

        var drawState = GetOrBuildScene3DShaderDrawStateSnapshot();
        bool canRenderUnified = drawState.HasAnyRenderablePair || _scene3DShaderHasSkybox || _scene3DShaderHasRenderedUnifiedFrame;
        if (!canRenderUnified)
        {
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
            _scene3DShaderAssetsChanged = false;
            _scene3DShaderNeedsFrameRefresh = false;
            _scene3DShaderHasAnimatedVisibleDraws = false;
            UpdateScene3DShaderStatus(0, force: false);
            return;
        }

        bool forceRender = _scene3DShaderAssetsChanged || _scene3DShaderNeedsFrameRefresh || needsAnimatedRefresh;
        if (_scene3DShaderNeedsFrameRefresh)
        {
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, 0);
        }
        _scene3DShaderAssetsChanged = false;
        _scene3DShaderNeedsFrameRefresh = false;
        long nowTs = Stopwatch.GetTimestamp();
        _scene3DShaderLastStreamingRenderTimestamp = nowTs;
        if (needsAnimatedRefresh)
        {
            _scene3DShaderLastAnimatedRenderTimestamp = nowTs;
        }

        bool enableShadows = ViewModel.Scene3DPreview.EnableShadows;
        bool enableSkybox = ViewModel.Scene3DPreview.EnableSkybox;
        bool enableFog = ViewModel.Scene3DPreview.EnableSceneFog;
        bool allowSharedPresent = ShaderPreviewRendererFactory.Default.PreferredBackend == ShaderPreviewBackendKind.Direct3D11
            || GLPreviewControl.SupportsZeroCopyD3D11Interop
            || worker.OpenGlViewport != null;
        bool requireVulkanPresent = _scene3DShaderWorkerUsesVulkanZeroCopy;

        long renderSequence = ++_scene3DShaderRenderSequence;
        _scene3DShaderResizeDebouncer.MarkRenderScheduled(
            request.PixelWidth,
            request.PixelHeight,
            nowTs * (1000.0 / Stopwatch.Frequency));
        float time = (float)_scene3DShaderClock.Elapsed.TotalSeconds;
        var renderedViewProj = request.ViewRightHanded * request.ProjectionOpenGl;

        Task<Scene3DShaderRenderOutcome> renderTask = requireVulkanPresent
            ? worker.ScheduleVulkanSceneRenderAsync(
                request.PixelWidth,
                request.PixelHeight,
                (renderer, renderToken) => BuildAndRenderScene3DShaderFrame(
                    renderer,
                    request,
                    drawState,
                    activeDisplayMode,
                    enableShadows,
                    enableSkybox,
                    enableFog,
                    allowSharedPresent,
                    forceRender,
                    time,
                    renderToken,
                    requireVulkanPresent),
                prepToken)
            : worker.ScheduleRender(
                (renderer, renderToken) => BuildAndRenderScene3DShaderFrame(
                    renderer,
                    request,
                    drawState,
                    activeDisplayMode,
                    enableShadows,
                    enableSkybox,
                    enableFog,
                    allowSharedPresent,
                    forceRender,
                    time,
                renderToken,
                requireVulkanPresent),
                prepToken);
        renderTask.ContinueWith(task =>
            {
                if (task.IsCanceled)
                {
                    return;
                }

                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _scene3DShaderGeneration
                        || IsWindowClosingOrClosed
                        || !ViewModel.Scene3DPreview.IsShaderViewEnabled)
                    {
                        if (task.IsCompletedSuccessfully) ReleaseUnpresentedFrame(worker, task.Result.Frame);
                        return;
                    }

                    if (task.IsCompletedSuccessfully)
                    {
                        var outcome = task.Result;
                        _scene3DShaderHasAnimatedVisibleDraws = outcome.HasAnimatedDraw;
                        if (outcome.HasAnimatedDraw && !outcome.Skipped)
                        {
                            _scene3DShaderLastAnimatedRenderTimestamp = Stopwatch.GetTimestamp();
                        }

                        if (outcome.Skipped)
                        {
                            if (ReferenceEquals(worker, _scene3DShaderWorker)
                                && !worker.IsRenderBusy
                                && (_scene3DShaderNeedsFrameRefresh
                                    || (GLPreviewControl != null && GLPreviewControl.SceneShaderDirtyVersion != _scene3DShaderLastCapturedDirtyVersion)))
                            {
                                TickScene3DShaderView();
                            }
                            return;
                        }

                        if (renderSequence < _scene3DShaderLastAppliedRenderSequence)
                        {
                            ReleaseUnpresentedFrame(worker, outcome.Frame);
                            return;
                        }

                        bool hasNativeVulkanFrame = outcome.Frame?.VulkanPresentPacket is { IsZeroCopy: true };
                        bool hasNativeD3D11Frame = outcome.Frame is { SharedPresentHandle: not 0 };
                        bool hasOpenGlFrame = GLPreviewControl != null
                            && ReferenceEquals(worker.OpenGlViewport, GLPreviewControl.SharedOpenGlViewport)
                            && (outcome.Frame?.VulkanPresentPacket is not { } packet
                                || GLPreviewControl.IsRequestedVulkanSize(packet));
                        if (!MeshPreviewControl.IsSceneShaderCompositeAllowed(GetActiveScene3DDisplayMode())
                            || ViewModel.Scene3DPreview.IsMeshDebugModeActive
                            || (!hasNativeVulkanFrame && !hasNativeD3D11Frame && !hasOpenGlFrame))
                        {
                            ReleaseUnpresentedFrame(worker, outcome.Frame);
                            _scene3DShaderNeedsFrameRefresh = true;
                            return;
                        }

                        _scene3DShaderLastAppliedRenderSequence = renderSequence;
                        _scene3DShaderConsecutiveSharedBusyCount = 0;
                        if (outcome.Frame != null)
                        {
                            _scene3DShaderHasRenderedUnifiedFrame = true;
                        }
                        _scene3DShaderLastRealDrawCount = outcome.RealDrawCount;
                        _scene3DShaderLastFallbackDrawCount = outcome.FallbackDrawCount;
                        if (hasNativeD3D11Frame
                            && ShaderPreviewRendererFactory.Default.PreferredBackend
                                == ShaderPreviewBackendKind.Direct3D11)
                        {
                            GLPreviewControl?.NativeScenePresentationActive = true;
                            GLPreviewControl?.SetScene3DShaderFrame(null);
                            if (_scene3DShaderPresentedGeneration == generation)
                            {
                                if (!SceneGpuPreviewHost.IsVisible)
                                {
                                    SceneGpuPreviewHost.IsVisible = true;
                                }
                                SyncSceneOverlayHostVisibility(allowOverlay: true);
                            }
                            long presentSeq = ++_scene3DShaderLatestD3D11PresentSeq;
                            _ = PresentSceneD3D11FrameAsync(
                                outcome.Frame!,
                                worker.DeviceAdapterLuid,
                                generation,
                                presentSeq).ContinueWith(
                                static task => _ = task.Exception,
                                TaskContinuationOptions.OnlyOnFaulted);
                        }
                        else if (hasNativeVulkanFrame
                            && ShaderPreviewRendererFactory.Default.PreferredBackend
                                == ShaderPreviewBackendKind.Vulkan
                            && outcome.Frame?.VulkanPresentPacket is { } vulkanPacket)
                        {
                            GLPreviewControl?.NativeScenePresentationActive = true;
                            GLPreviewControl?.SetScene3DShaderFrame(null);
                            if (_scene3DShaderPresentedGeneration == generation)
                            {
                                if (!SceneGpuPreviewHost.IsVisible)
                                {
                                    SceneGpuPreviewHost.IsVisible = true;
                                }
                                SyncSceneOverlayHostVisibility(allowOverlay: true);
                            }
                            long presentSeq = ++_scene3DShaderLatestVulkanPresentSeq;
                            _ = PresentSceneVulkanFrameAsync(vulkanPacket, worker, generation, presentSeq).ContinueWith(
                                static task => _ = task.Exception,
                                TaskContinuationOptions.OnlyOnFaulted);
                        }
                        else
                        {
                            GLPreviewControl?.NativeScenePresentationActive = false;
                            GLPreviewControl?.SetScene3DShaderFrame(outcome.Frame, renderedViewProj);
                            if (SceneGpuPreviewHost.IsVisible)
                            {
                                SceneGpuPreviewHost.IsVisible = false;
                            }
                            SyncSceneOverlayHostVisibility(allowOverlay: false);
                        }
                        UpdateScene3DShaderStatus(outcome.Frame?.RenderedItemIndices.Count ?? 0, force: false);
                        if (ReferenceEquals(worker, _scene3DShaderWorker)
                            && !worker.IsRenderBusy
                            && (_scene3DShaderNeedsFrameRefresh
                                || (GLPreviewControl != null && GLPreviewControl.SceneShaderDirtyVersion != _scene3DShaderLastCapturedDirtyVersion)))
                        {
                            TickScene3DShaderView();
                        }
                    }
                    else if (task.Exception != null)
                    {
                        var baseEx = task.Exception.GetBaseException();
                        if (baseEx is OperationCanceledException)
                        {
                            return;
                        }

                        if (baseEx is OpenGlPreviewDevice.OpenGlPresentBusyException or VulkanPresentBusyException)
                        {
                            _scene3DShaderNeedsFrameRefresh = true;
                            _scene3DShaderDeferredPresentRetry = true;
                            return;
                        }

                        if (baseEx is D3D11SharedPresentBusyException)
                        {
                            // Normal 60 Hz keyed-mutex backpressure: stay 100% fail-closed (never CPU readback),
                            // keep the previously presented frame visible, and re-arm the next render tick without
                            // emitting transient warning toasts unless contention persists across many consecutive frames.
                            _scene3DShaderNeedsFrameRefresh = true;
                            _scene3DShaderDeferredPresentRetry = true;
                            _scene3DShaderConsecutiveSharedBusyCount++;
                            if (_scene3DShaderConsecutiveSharedBusyCount >= Scene3DShaderMaxSilentSharedBusyFrames)
                            {
                                LogScene3DShaderWarningOnce(
                                    "render-shared-busy",
                                    "keyed-mutex-stalled",
                                    $"Scene shader view zero-copy shared present remained busy for {_scene3DShaderConsecutiveSharedBusyCount} consecutive frames.");
                            }
                            return;
                        }

                        if (IsFatalShaderDeviceException(baseEx))
                        {
                            HandleFatalScene3DShaderDeviceFailure(generation, baseEx.Message);
                        }
                        else
                        {
                            LogScene3DShaderWarningOnce(
                                "render-transient",
                                baseEx.Message,
                                $"Scene shader view frame skipped after transient error: {baseEx.Message}");
                        }
                    }
                }, DispatcherPriority.Render);
            }, TaskScheduler.Default);
    }

    internal static int ComputeScene3DShaderRenderSignature(
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode displayMode,
        IReadOnlyList<Scene3DShaderDraw> draws) =>
        ComputeScene3DShaderRenderSignature(request, displayMode, draws, Scene3DShaderRenderOptions.LegacyDefault);

    internal static int ComputeScene3DShaderRenderSignature(
        Scene3DShaderViewRequest request,
        Scene3DDisplayMode displayMode,
        IReadOnlyList<Scene3DShaderDraw> draws,
        Scene3DShaderRenderOptions renderOptions)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(draws);

        var hash = new HashCode();
        hash.Add(request.ViewRightHanded);
        hash.Add(request.ProjectionOpenGl);
        hash.Add(request.PixelWidth);
        hash.Add(request.PixelHeight);
        hash.Add(request.OverrideVersion);
        hash.Add(displayMode);
        hash.Add(request.NearPlane);
        hash.Add(request.FarPlane);
        hash.Add(renderOptions.EnableShadows);
        hash.Add(renderOptions.EnableSkybox);
        hash.Add(renderOptions.EnableFog);
        hash.Add(renderOptions.UseSharedPresent);
        hash.Add(renderOptions.UnifiedMode);
        hash.Add(renderOptions.EnableGpuOcclusionCulling);

        var lighting = request.EffectiveLighting;
        if (lighting != null)
        {
            hash.Add(1);
            hash.Add(lighting.UsingSceneLights);
            hash.Add(lighting.UseSceneLights);
            hash.Add(lighting.KeyLightDirection);
            hash.Add(lighting.KeyLightColor);
            hash.Add(lighting.FillLightDirection);
            hash.Add(lighting.FillLightColor);
            hash.Add(lighting.AmbientColor);
            hash.Add(lighting.AdditionalLights.Count);
        }
        else
        {
            hash.Add(0);
        }

        if (request.WalkAvatar is { } walkAvatarSig)
        {
            hash.Add(1);
            hash.Add(walkAvatarSig.GeometryVersion);
            hash.Add(walkAvatarSig.WorldUnity);
            hash.Add((int)walkAvatarSig.ShadingMode);
            hash.Add(walkAvatarSig.OutlineWidthMeters);
            hash.Add(walkAvatarSig.SkinPoseHash);
            hash.Add(walkAvatarSig.HasExplicitLighting);
            if (walkAvatarSig.HasExplicitLighting)
            {
                hash.Add(walkAvatarSig.LightDirUnity);
                hash.Add(walkAvatarSig.LightColor);
                hash.Add(walkAvatarSig.AmbientSky);
                hash.Add(walkAvatarSig.AmbientGround);
                hash.Add(walkAvatarSig.LocalLightCount);
                if (walkAvatarSig.LocalLights is { } localLightsSig)
                {
                    int sigCount = Math.Min(Math.Min(walkAvatarSig.LocalLightCount, localLightsSig.Length), 4);
                    for (int li = 0; li < sigCount; li++)
                    {
                        hash.Add(localLightsSig[li].PositionLH);
                        hash.Add(localLightsSig[li].Range);
                        hash.Add(localLightsSig[li].Color);
                    }
                }
            }
            if (walkAvatarSig.ContactShadow is { } contactShadowSig)
            {
                hash.Add(1);
                hash.Add(contactShadowSig.WorldUnity);
                hash.Add(contactShadowSig.Opacity);
                hash.Add(contactShadowSig.LeftFootLocalXZ);
                hash.Add(contactShadowSig.RightFootLocalXZ);
                hash.Add(contactShadowSig.LeftFootStrength);
                hash.Add(contactShadowSig.RightFootStrength);
            }
            else
            {
                hash.Add(0);
            }
        }
        else
        {
            hash.Add(0);
        }

        for (int i = 0; i < draws.Count; i++)
        {
            var draw = draws[i];
            hash.Add(draw.ItemIndex);
            hash.Add(draw.MaterialKey);
            hash.Add(draw.MeshKey);
            hash.Add(draw.IsFallbackPbr);
            hash.Add(draw.CastShadows);
            hash.Add(draw.ReceiveShadows);
            hash.Add(draw.LightmapIndex);
            hash.Add(draw.ReflectionProbeIndex);
            hash.Add(draw.SecondaryReflectionProbeIndex);
            hash.Add(draw.ReflectionProbeBlendWeight);
            hash.Add(draw.ShadowPassOnly);
            hash.Add(draw.RenderingLayerMask);
            hash.Add(draw.WorldUnity);
        }

        return hash.ToHashCode();
    }

    private Scene3DShaderItemDenseCache GetOrCreateScene3DShaderItemDenseCache(
        Scene3DPreviewSnapshot snapshot,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        Scene3DReflectionProbeBounds[] reflectionProbes)
    {
        var existing = _scene3DShaderItemDenseCache;
        if (existing != null
            && ReferenceEquals(existing.Snapshot, snapshot)
            && ReferenceEquals(existing.DeclaredLightmaps, declaredLightmaps)
            && existing.Uses2DRenderer == uses2DRenderer
            && ReferenceEquals(existing.ReflectionProbes, reflectionProbes))
        {
            return existing;
        }

        var created = new Scene3DShaderItemDenseCache(snapshot, declaredLightmaps, uses2DRenderer, reflectionProbes);
        _scene3DShaderItemDenseCache = created;
        return created;
    }

    private Scene3DShaderRenderOutcome BuildAndRenderScene3DShaderFrame(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer,
        Scene3DShaderViewRequest request,
        Scene3DShaderDrawStateSnapshot drawState,
        Scene3DDisplayMode displayMode,
        bool enableShadows,
        bool enableSkybox,
        bool enableFog,
        bool allowSharedPresent,
        bool forceRender,
        float time,
        CancellationToken renderToken,
        bool requireVulkanPresent = false)
    {
        renderToken.ThrowIfCancellationRequested();

        var items = request.Items;
        var draws = Interlocked.Exchange(ref _scene3DShaderDrawsPool, null) ?? new List<Scene3DShaderDraw>(items.Count);
        draws.Clear();
        if (draws.Capacity < items.Count)
        {
            draws.Capacity = items.Count;
        }

        try
        {
            bool hasAnimatedDraw = false;
            int realDrawCount = 0;
            int fallbackDrawCount = 0;
            var probes = drawState.ReflectionProbes;
            var environment = request.Snapshot.Environment;
            bool shadowsSupported = AreShadowsSupportedForEnvironment(environment);
            var denseCache = GetOrCreateScene3DShaderItemDenseCache(
                request.Snapshot,
                drawState.DeclaredLightmaps,
                request.Uses2DRenderer,
                probes);
            var denseMatKeys = denseCache.RealMaterialKeys;
            var denseProbesNoRot = denseCache.StaticDualProbesNoRot;
            var denseProbesWithRot = denseCache.StaticDualProbesWithRot;
            var liveEdited = request.LiveEditedItemIndices;
            bool hasLiveEdited = liveEdited != null && liveEdited.Count > 0;
            bool hasProbes = probes.Length > 0;

            renderer.SetWalkAvatar(request.WalkAvatar);

            for (int i = 0; i < items.Count; i++)
            {
                var visible = items[i];
                var item = visible.Item;

                if (ShouldSkipHeightFogItem(environment, item, enableFog, out var itemHeightFog))
                {
                    continue;
                }

                if (!drawState.TryResolveMeshKey(item.Index, item.MeshIndex, out int meshKey))
                {
                    continue;
                }

                int selectedMaterialKey;
                bool isFallbackPbr;
                byte matFlags = 0;
                bool isShadowOnly = item.IsShadowsOnly || visible.IsShadowOnlyCapture;
                if (!shadowsSupported && isShadowOnly)
                {
                    continue;
                }
                bool isLiveEdited = !isShadowOnly
                    && hasLiveEdited
                    && liveEdited!.Contains(item.Index);

                bool isSpriteFallback = !isShadowOnly && IsSpriteFallbackRenderItem(item);
                if (isLiveEdited || isSpriteFallback)
                {
                    int liveKey = LiveOverrideFallbackMaterialKey(item.Index);
                    if (drawState.ReadyLiveOverrideMaterials.Contains(liveKey))
                    {
                        selectedMaterialKey = liveKey;
                        isFallbackPbr = true;
                    }
                    else
                    {
                        continue;
                    }
                }
                else
                {
                    int realMatKey;
                    bool hasRealKey;
                    if ((uint)item.Index < (uint)denseMatKeys.Length)
                    {
                        int cachedKey = denseMatKeys[item.Index];
                        if (cachedKey > 0)
                        {
                            realMatKey = cachedKey;
                            hasRealKey = true;
                        }
                        else if (cachedKey < 0)
                        {
                            continue;
                        }
                        else
                        {
                            hasRealKey = TryGetScene3DShaderRealMaterialKey(item, drawState.DeclaredLightmaps, request.Uses2DRenderer, out realMatKey, out _, out _, out _);
                            denseMatKeys[item.Index] = hasRealKey ? realMatKey : -1;
                        }
                    }
                    else
                    {
                        hasRealKey = TryGetScene3DShaderRealMaterialKey(item, drawState.DeclaredLightmaps, request.Uses2DRenderer, out realMatKey, out _, out _, out _);
                    }

                    if (!hasRealKey)
                    {
                        continue;
                    }

                    matFlags = drawState.GetMaterialFlags(realMatKey);
                    if ((matFlags & Scene3DShaderDrawStateSnapshot.MaterialFlagReady) == 0)
                    {
                        continue;
                    }

                    var meshTier = drawState.IsFastUploadedMesh(meshKey)
                        ? Scene3DShaderMeshTier.FastUploaded
                        : Scene3DShaderMeshTier.FullReady;
                    if (ShouldDeferDrawForFullMeshUpgrade(
                            meshKey,
                            item.MeshIndex,
                            (matFlags & Scene3DShaderDrawStateSnapshot.MaterialFlagFullMesh) != 0,
                            meshTier))
                    {
                        continue;
                    }
                    selectedMaterialKey = realMatKey;
                    isFallbackPbr = false;
                }

                var worldUnity = Scene3DSceneBuilder.ConvertLeftHandedMatrixToRightHanded(visible.WorldRightHanded);
                bool hasEffectiveBounds = (visible.EffectiveWorldMaxRH - visible.EffectiveWorldMinRH).LengthSquared() > 1e-10f;
                var minRh = hasEffectiveBounds ? visible.EffectiveWorldMinRH : item.WorldMin;
                var maxRh = hasEffectiveBounds ? visible.EffectiveWorldMaxRH : item.WorldMax;
                var centerRh = (minRh + maxRh) * 0.5f;
                var worldCenterUnity = new System.Numerics.Vector3(-centerRh.X, centerRh.Y, centerRh.Z);
                var worldBoundsExtentUnity = System.Numerics.Vector3.Abs(maxRh - minRh) * 0.5f;

                int lightmapIdx = drawState.IsValidLightmap(item.LightmapIndex)
                    ? item.LightmapIndex
                    : -1;
                if (item.LightmapIndex >= 0
                    && lightmapIdx < 0
                    && ShouldDeferDrawForPendingLightmap(
                        isFallbackPbr,
                        item.LightmapIndex,
                        drawState.ValidLightmaps,
                        drawState.DeclaredLightmaps,
                        drawState.FailedLightmaps,
                        drawState.EnvironmentLoadCompleted))
                {
                    continue;
                }

                Scene3DDualReflectionProbeSelection probeSel;
                if (item.ReflectionProbeUsage == 0 || !hasProbes)
                {
                    probeSel = new Scene3DDualReflectionProbeSelection(-1, -1, 1f);
                }
                else
                {
                    bool useProbeRotation = !isFallbackPbr && renderer.UsesProbeRotation(selectedMaterialKey);
                    if (!hasEffectiveBounds && (uint)item.Index < (uint)denseProbesNoRot.Length)
                    {
                        var probeArr = useProbeRotation ? denseProbesWithRot : denseProbesNoRot;
                        var cachedProbe = probeArr[item.Index];
                        if (cachedProbe.PrimaryIndex != Scene3DShaderItemDenseCache.UncachedProbe)
                        {
                            probeSel = cachedProbe;
                        }
                        else
                        {
                            probeSel = SelectDualReflectionProbes(worldCenterUnity, probes, useProbeRotation);
                            probeArr[item.Index] = probeSel;
                        }
                    }
                    else
                    {
                        probeSel = SelectDualReflectionProbes(worldCenterUnity, probes, useProbeRotation);
                    }
                }

                draws.Add(new Scene3DShaderDraw(
                    ItemIndex: item.Index,
                    MaterialKey: selectedMaterialKey,
                    MeshKey: meshKey,
                    WorldUnity: worldUnity,
                    ViewDepth: visible.ViewDepth,
                    IsFallbackPbr: isFallbackPbr,
                    CastShadows: item.CastShadows,
                    ReceiveShadows: item.ReceiveShadows,
                    LightmapIndex: lightmapIdx,
                    LightmapScaleOffset: item.LightmapScaleOffset,
                    ReflectionProbeIndex: probeSel.PrimaryIndex,
                    WorldCenterUnity: worldCenterUnity,
                    WorldBoundsExtentUnity: worldBoundsExtentUnity,
                    ShadowPassOnly: visible.IsShadowOnlyCapture,
                    RenderingLayerMask: item.RenderingLayerMask,
                    HeightFog: itemHeightFog,
                    SecondaryReflectionProbeIndex: probeSel.SecondaryIndex,
                    ReflectionProbeBlendWeight: probeSel.BlendWeight,
                    UseHdrpProbeVolumes: isFallbackPbr && environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition));

                if (!isShadowOnly)
                {
                    if (isFallbackPbr)
                    {
                        fallbackDrawCount++;
                    }
                    else
                    {
                        realDrawCount++;
                        if ((matFlags & Scene3DShaderDrawStateSnapshot.MaterialFlagAnimated) != 0)
                        {
                            hasAnimatedDraw = true;
                        }
                    }
                }
            }

        bool useSharedPresent = requireVulkanPresent || (allowSharedPresent && renderer.SupportsSharedPresent);
            var renderOptions = new Scene3DShaderRenderOptions(
                EnableShadows: enableShadows && shadowsSupported,
                EnableSkybox: enableSkybox,
                EnableFog: enableFog,
            UseSharedPresent: useSharedPresent,
                RequireCpuReadback: !useSharedPresent,
                UnifiedMode: true,
                ReuseReadbackBuffer: !useSharedPresent,
                EnableGpuOcclusionCulling: request.EnableGpuOcclusionCulling);

            int signature = ComputeScene3DShaderRenderSignature(request, displayMode, draws, renderOptions);
            if (draws.Count == 0 && !renderer.HasSkyboxMaterial && !_scene3DShaderHasRenderedUnifiedFrame)
            {
                Volatile.Write(ref _scene3DShaderLastRenderedSignature, signature);
                return new Scene3DShaderRenderOutcome(Skipped: false, Frame: null, HasAnimatedDraw: false, Signature: signature, RealDrawCount: 0, FallbackDrawCount: 0);
            }

            if (!forceRender && signature == Volatile.Read(ref _scene3DShaderLastRenderedSignature))
            {
                return new Scene3DShaderRenderOutcome(Skipped: true, Frame: null, HasAnimatedDraw: hasAnimatedDraw, Signature: signature, RealDrawCount: realDrawCount, FallbackDrawCount: fallbackDrawCount);
            }

            renderToken.ThrowIfCancellationRequested();
            var (view, projection, eye) = D3D11ShaderPreviewRenderer.ConvertSceneCamera(
                request.ViewRightHanded,
                request.ProjectionOpenGl,
                request.EyeRightHanded);
            var frame = renderer.Render(
                draws,
                view,
                projection,
                eye,
                request.PixelWidth,
                request.PixelHeight,
                time,
                renderToken,
                renderOptions,
                sceneLighting: request.EffectiveLighting,
                cameraNear: request.NearPlane,
                cameraFar: request.FarPlane);
            Volatile.Write(ref _scene3DShaderLastRenderedSignature, signature);
            return new Scene3DShaderRenderOutcome(
                Skipped: false,
                Frame: frame,
                HasAnimatedDraw: hasAnimatedDraw,
                Signature: signature,
                RealDrawCount: realDrawCount,
                FallbackDrawCount: fallbackDrawCount);
        }
        finally
        {
            draws.Clear();
            Interlocked.Exchange(ref _scene3DShaderDrawsPool, draws);
        }
    }

    private void ResetWorkerForNewSnapshot(Scene3DShaderViewRequest request)
    {
        var snapshot = request.Snapshot;
        _scene3DShaderGeneration++;
        int generation = _scene3DShaderGeneration;
        _scene3DShaderPresentedGeneration = 0;
        _scene3DShaderLatestD3D11PresentSeq = 0;
        _scene3DShaderLatestVulkanPresentSeq = 0;
        _sceneGpuSurface?.InvalidatePendingPresents();

        var previousCts = Interlocked.Exchange(ref _scene3DShaderPrepCts, new CancellationTokenSource());
        if (previousCts != null)
        {
            try { previousCts.Cancel(); } catch (ObjectDisposedException) { }
            previousCts.Dispose();
        }
        var prepToken = _scene3DShaderPrepCts!.Token;

        // Clear GL's pending frame synchronously BEFORE scheduling async reset or disposal so
        // the GL render thread never attempts to wrap or bind a stale shared handle.
        GLPreviewControl?.SetScene3DShaderFrame(null);

        var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
        Task<PreviewGpuSurface?>? surfaceInitTask = null;
        if (preferredBackend is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Vulkan
            && !IsSceneGpuSurfaceReadyForBackend(preferredBackend.Value)
            && SceneGpuPreviewHost is { } gpuHost
            && gpuHost.IsAttachedToVisualTree())
        {
            surfaceInitTask = TryPrepareSceneGpuSurfaceAsync(preferredBackend.Value);
        }

        bool useVulkan = preferredBackend == ShaderPreviewBackendKind.Vulkan;
        long? desiredPreferredLuid = preferredBackend.HasValue
            && _sceneGpuSurface is { AdapterLuid: > 0 } readyGpuSurface
            && readyGpuSurface.BackendKind == preferredBackend
            ? readyGpuSurface.AdapterLuid
            : (useVulkan ? null : GLPreviewControl?.PreferredD3D11AdapterLuid);
        bool desiredEnableSharedPresent = preferredBackend == ShaderPreviewBackendKind.Direct3D11
            || GLPreviewControl?.SupportsZeroCopyD3D11Interop == true;
        var currentOpenGlViewport = GLPreviewControl?.SharedOpenGlViewport;

        var oldWorker = _scene3DShaderWorker;
        var oldSession = _scene3DShaderAssetSession;
        _scene3DShaderAssetSession = null;

        bool canRecycleWorker = surfaceInitTask == null
            && CanRecycleScene3DShaderWorker(
                hasWorker: oldWorker != null,
                workerExited: oldWorker?.Completion.IsCompleted == true,
                deviceFailed: _scene3DShaderDeviceFailed,
                workerBackendKind: _scene3DShaderWorkerBackendKind,
                preferredBackend: preferredBackend,
                workerOpenGlViewportMatches: preferredBackend != ShaderPreviewBackendKind.OpenGL
                    ? oldWorker?.OpenGlViewport == null
                    : (currentOpenGlViewport is { IsActive: true } && ReferenceEquals(oldWorker?.OpenGlViewport, currentOpenGlViewport)),
                workerUsesVulkanZeroCopy: _scene3DShaderWorkerUsesVulkanZeroCopy,
                workerCreatedWithSharedPresent: _scene3DShaderWorkerCreatedWithSharedPresent,
                desiredEnableSharedPresent: desiredEnableSharedPresent,
                workerAdapterLuid: _scene3DShaderWorkerAdapterLuid,
                desiredAdapterLuid: desiredPreferredLuid);

        Scene3DShaderRecycleResetState? recycleResetState = null;
        Task? surfaceResetTask = null;
        Task teardownTask;
        if (canRecycleWorker && oldWorker != null)
        {
            // Keep the healthy GPU worker, device, pipeline cache, builtin pipelines, and imported
            // compositor present slots alive across scene-to-scene switches; reset only scene-scoped GPU state.
            var recycledWorker = oldWorker;
            recycleResetState = new Scene3DShaderRecycleResetState(recycledWorker);
            var capturedResetState = recycleResetState;
            teardownTask = _scene3DShaderTransitionGate.EnqueueTeardown(
                clearPending: recycledWorker.ClearPendingWork,
                disposeResources: null,
                awaitCompletion: async () =>
                {
                    try
                    {
                        await recycledWorker.ResetSceneAsync().ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        capturedResetState.Canceled = true;
                    }
                    catch (Exception ex)
                    {
                        capturedResetState.Fault = ex;
                    }

                    if (oldSession != null)
                    {
                        try { oldSession.Dispose(); } catch { }
                    }
                },
                requestLohCompaction: false);
        }
        else
        {
            GLPreviewControl?.ClearVulkanZeroCopyCallbacks();
            _scene3DShaderWorker = null;
            _scene3DShaderWorkerCreatedWithSharedPresent = false;
            _scene3DShaderWorkerUsesVulkanZeroCopy = false;
            _scene3DShaderWorkerBackendKind = null;
            _scene3DShaderWorkerAdapterLuid = null;

            if (oldWorker != null)
            {
                surfaceResetTask = ResetSceneGpuSurfaceImportsAsync();
            }

            if (oldWorker != null || oldSession != null)
            {
                teardownTask = _scene3DShaderTransitionGate.EnqueueTeardown(
                    clearPending: oldWorker != null ? oldWorker.ClearPendingWork : null,
                    disposeResources: () =>
                    {
                        if (oldWorker != null)
                        {
                            try { oldWorker.Dispose(); } catch { }
                        }
                    },
                    awaitCompletion: async () =>
                    {
                        if (oldWorker != null)
                        {
                            try { await oldWorker.Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                        }
                        if (oldSession != null)
                        {
                            try { oldSession.Dispose(); } catch { }
                        }
                    },
                    requestLohCompaction: false);
            }
            else
            {
                teardownTask = _scene3DShaderTransitionGate.CurrentTeardownTask;
            }
        }

        bool preserveStreamCache = ReferenceEquals(_scene3DShaderStreamUsageMap?.Snapshot, snapshot);
        ClearScene3DShaderSceneState(clearStreamCaches: !preserveStreamCache);
        EnsureStreamCacheBoundToSnapshot(snapshot);

        // Serialize new worker & session construction strictly AFTER previous scene teardown/reset
        // and native compositor surface LUID initialization complete (zero UI thread blocking).
        if (teardownTask.IsCompleted
            && surfaceInitTask == null
            && (surfaceResetTask == null || surfaceResetTask.IsCompleted)
            && recycleResetState == null)
        {
            _scene3DShaderPendingTransitionSnapshot = null;
            _scene3DShaderPendingTransitionGeneration = 0;
            CompleteWorkerInitializationForSnapshot(request, generation, prepToken);
            return;
        }

        _scene3DShaderPendingTransitionSnapshot = snapshot;
        _scene3DShaderPendingTransitionGeneration = generation;
        ViewModel.Scene3DPreview.ShaderViewStatusText = "Switching scene...";

        _ = CompleteSceneTransitionAsync(teardownTask, surfaceInitTask, surfaceResetTask, snapshot, request, generation, prepToken, recycleResetState)
            .ContinueWith(static task => _ = task.Exception, TaskContinuationOptions.OnlyOnFaulted);
    }

    private async Task CompleteSceneTransitionAsync(
        Task teardownTask,
        Task<PreviewGpuSurface?>? surfaceInitTask,
        Task? surfaceResetTask,
        Scene3DPreviewSnapshot snapshot,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken,
        Scene3DShaderRecycleResetState? recycleResetState = null)
    {
        if (!teardownTask.IsCompleted)
        {
            try { await teardownTask.ConfigureAwait(true); } catch { }
        }
        if (surfaceResetTask != null && !surfaceResetTask.IsCompleted)
        {
            try { await surfaceResetTask.ConfigureAwait(true); } catch { }
        }
        if (surfaceInitTask != null)
        {
            try { await surfaceInitTask.ConfigureAwait(true); } catch { }
        }

        if (generation != _scene3DShaderGeneration
            || prepToken.IsCancellationRequested
            || IsWindowClosingOrClosed
            || !ViewModel.Scene3DPreview.IsSceneModeActive
            || !ViewModel.Scene3DPreview.IsShaderViewEnabled)
        {
            return;
        }

        _scene3DShaderPendingTransitionSnapshot = null;
        _scene3DShaderPendingTransitionGeneration = 0;
        if (!ReferenceEquals(ViewModel.Scene3DPreview.CurrentSnapshot, snapshot))
        {
            return;
        }

        Scene3DShaderViewWorker? recycledWorker = null;
        if (recycleResetState != null)
        {
            if (recycleResetState.Fault != null)
            {
                if (IsFatalShaderDeviceException(recycleResetState.Fault))
                {
                    HandleFatalScene3DShaderDeviceFailure(generation, recycleResetState.Fault.Message);
                    return;
                }

                LogScene3DShaderWarningOnce(
                    "scene-recycle-reset",
                    recycleResetState.Fault.Message,
                    $"Scene shader view worker recycle reset failed, recreating worker: {recycleResetState.Fault.Message}");
                if (ReferenceEquals(_scene3DShaderWorker, recycleResetState.Worker))
                {
                    _scene3DShaderWorker = null;
                    _scene3DShaderWorkerCreatedWithSharedPresent = false;
                    _scene3DShaderWorkerUsesVulkanZeroCopy = false;
                    _scene3DShaderWorkerBackendKind = null;
                    _scene3DShaderWorkerAdapterLuid = null;
                    await ResetSceneGpuSurfaceImportsAsync().ConfigureAwait(true);
                    var failedWorker = recycleResetState.Worker;
                    _ = _scene3DShaderTransitionGate.EnqueueTeardown(
                        clearPending: failedWorker.ClearPendingWork,
                        disposeResources: () =>
                        {
                            try { failedWorker.Dispose(); } catch { }
                        },
                        awaitCompletion: async () =>
                        {
                            try { await failedWorker.Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                        },
                        requestLohCompaction: false);
                }
            }
            else if (!recycleResetState.Canceled
                && ReferenceEquals(_scene3DShaderWorker, recycleResetState.Worker)
                && !recycleResetState.Worker.Completion.IsCompleted)
            {
                recycledWorker = recycleResetState.Worker;
            }
            else if (ReferenceEquals(_scene3DShaderWorker, recycleResetState.Worker))
            {
                _scene3DShaderWorker = null;
                _scene3DShaderWorkerCreatedWithSharedPresent = false;
                _scene3DShaderWorkerUsesVulkanZeroCopy = false;
                _scene3DShaderWorkerBackendKind = null;
                _scene3DShaderWorkerAdapterLuid = null;
                await ResetSceneGpuSurfaceImportsAsync().ConfigureAwait(true);
                var retiredWorker = recycleResetState.Worker;
                if (!retiredWorker.Completion.IsCompleted)
                {
                    _ = _scene3DShaderTransitionGate.EnqueueTeardown(
                        clearPending: retiredWorker.ClearPendingWork,
                        disposeResources: () =>
                        {
                            try { retiredWorker.Dispose(); } catch { }
                        },
                        awaitCompletion: async () =>
                        {
                            try { await retiredWorker.Completion.WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false); } catch { }
                        },
                        requestLohCompaction: false);
                }
            }
        }

        if (generation != _scene3DShaderGeneration
            || prepToken.IsCancellationRequested
            || IsWindowClosingOrClosed
            || !ReferenceEquals(ViewModel.Scene3DPreview.CurrentSnapshot, snapshot))
        {
            return;
        }

        var freshRequest = GLPreviewControl?.CaptureScene3DShaderViewRequest();
        CompleteWorkerInitializationForSnapshot(
            freshRequest != null && ReferenceEquals(freshRequest.Snapshot, snapshot) ? freshRequest : request,
            generation,
            prepToken,
            recycledWorker);
        TickScene3DShaderView();
    }

    private void CompleteWorkerInitializationForSnapshot(
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken,
        Scene3DShaderViewWorker? recycledWorker = null)
    {
        if (generation != _scene3DShaderGeneration || prepToken.IsCancellationRequested || IsWindowClosingOrClosed)
        {
            return;
        }

        var snapshot = request.Snapshot;
        if (recycledWorker != null
            && ReferenceEquals(_scene3DShaderWorker, recycledWorker)
            && !recycledWorker.Completion.IsCompleted)
        {
            // Reuse the healthy worker and its GPU device/pipelines/present slots directly.
        }
        else
        {
            var preferredBackend = ShaderPreviewRendererFactory.Default.PreferredBackend;
            bool useVulkan = preferredBackend == ShaderPreviewBackendKind.Vulkan;
            long? preferredLuid = preferredBackend.HasValue
                && _sceneGpuSurface is { AdapterLuid: > 0 } gpuSurface
                && gpuSurface.BackendKind == preferredBackend
                ? gpuSurface.AdapterLuid
                : (useVulkan ? null : GLPreviewControl?.PreferredD3D11AdapterLuid);
            bool enableSharedPresent = preferredBackend == ShaderPreviewBackendKind.Direct3D11
                || GLPreviewControl?.SupportsZeroCopyD3D11Interop == true;
            if (useVulkan)
            {
                var vulkanWorker = Scene3DShaderViewWorker.CreateForVulkan(
                    new VulkanContextOptions(PreferredAdapterLuid: preferredLuid),
                    enableZeroCopyPresent: true);
                _scene3DShaderWorker = vulkanWorker;
                _scene3DShaderWorkerBackendKind = ShaderPreviewBackendKind.Vulkan;
                _scene3DShaderWorkerCreatedWithSharedPresent = false;
                _scene3DShaderWorkerAdapterLuid = preferredLuid;
                _scene3DShaderWorkerUsesVulkanZeroCopy = true;
            }
            else if (preferredBackend == ShaderPreviewBackendKind.OpenGL)
            {
                if (GLPreviewControl?.SharedOpenGlViewport is not { IsActive: true } viewport)
                    return;
                _scene3DShaderWorker = new Scene3DShaderViewWorker(viewport);
                _scene3DShaderWorkerBackendKind = ShaderPreviewBackendKind.OpenGL;
                _scene3DShaderWorkerCreatedWithSharedPresent = false;
                _scene3DShaderWorkerUsesVulkanZeroCopy = false;
                _scene3DShaderWorkerAdapterLuid = null;
            }
            else
            {
                _scene3DShaderWorkerBackendKind = preferredBackend;
                _scene3DShaderWorkerCreatedWithSharedPresent = enableSharedPresent;
                _scene3DShaderWorkerUsesVulkanZeroCopy = false;
                _scene3DShaderWorkerAdapterLuid = preferredLuid;
                _scene3DShaderWorker = new Scene3DShaderViewWorker(() => CreateScene3DShaderRenderer(preferredLuid, enableSharedPresent));
            }
        }
        _scene3DShaderAssetSession = new Scene3DShaderAssetSession(
            assetsManager,
            ResolveSceneDependencyDiskPath,
            Scene3DShaderAssetSession.DefaultMaxOpenBundles,
            isProjectScanComplete: () => currentScanResult != null && !isBuildingAssetStructures && !isBuildingLazyConnections);
        _scene3DShaderSnapshot = snapshot;
        var initialView = request.Items;
        _scene3DShaderPreparationOrder = new(() => BuildSceneShaderPreparationOrder(snapshot, initialView));

        // Pre-index declared lightmap capabilities synchronously so wave-1 shaders pick exact keywords.
        var allReferencedLightmaps = CollectReferencedLightmapIndices(snapshot, includeInactive: true);
        _scene3DShaderLightmaps = snapshot.Lightmaps
            .Where(lm => lm != null && lm.Index >= 0 && lm.ColorLightmap.IsValid && allReferencedLightmaps.Contains(lm.Index))
            .ToFrozenDictionary(lm => lm.Index);

        var initialFastBatch = SnapshotPendingFastMeshes(snapshot);
        if (initialFastBatch.Count > 0)
        {
            DispatchFastFallbackMeshUploads(_scene3DShaderWorker, initialFastBatch, generation, prepToken);
        }

        // Load Skybox, Environment Reflection, Lightmaps, and ReflectionProbes off the UI thread.
        StartScene3DShaderEnvironmentLoadAsync(_scene3DShaderWorker, _scene3DShaderAssetSession, request, generation, prepToken);
    }

    private bool IsSceneGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) =>
        _sceneGpuSurface is { Ready: true } surface
        && surface.BackendKind == backend
        && _sceneGpuSurfaceBackend == backend
        && _sceneGpuSurfaceInitialization is { IsCompletedSuccessfully: true };

    private async Task<PreviewGpuSurface?> TryPrepareSceneGpuSurfaceAsync(ShaderPreviewBackendKind backend)
    {
        try
        {
            return await EnsureSceneGpuSurfaceAsync(backend).ConfigureAwait(true);
        }
        catch (Exception ex)
        {
            LogScene3DShaderWarningOnce(
                "gpu-surface-preinit",
                ex.Message,
                $"Native {backend} preview surface pre-initialization failed: {ex.Message}");
            return null;
        }
    }

    private async Task<PreviewGpuSurface> EnsureSceneGpuSurfaceAsync(ShaderPreviewBackendKind backend)
    {
        var host = SceneGpuPreviewHost;
        if (host == null)
            throw new InvalidOperationException("Native preview host is unavailable.");

        var surface = _sceneGpuSurface;
        var initialization = _sceneGpuSurfaceInitialization;
        bool needsReset = surface != null
            && (_sceneGpuSurfaceBackend != backend
                || initialization is { IsFaulted: true } or { IsCanceled: true }
                || (initialization is { IsCompletedSuccessfully: true } && !surface.Ready));
        if (needsReset)
        {
            await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
            surface = null;
            initialization = null;
        }

        surface = _sceneGpuSurface;
        if (surface == null)
        {
            surface = new PreviewGpuSurface(host);
            _sceneGpuSurface = surface;
            _sceneGpuSurfaceBackend = backend;
            initialization = surface.InitializeAsync(backend);
            _sceneGpuSurfaceInitialization = initialization;
        }
        else
        {
            initialization = _sceneGpuSurfaceInitialization;
            if (initialization == null)
            {
                initialization = surface.InitializeAsync(backend);
                _sceneGpuSurfaceInitialization = initialization;
            }
        }

        try
        {
            await initialization.ConfigureAwait(true);
            if (!ReferenceEquals(_sceneGpuSurface, surface) || !surface.Ready)
                throw new InvalidOperationException("The native preview surface was reset during initialization.");
            return surface;
        }
        catch
        {
            await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
            throw;
        }
    }

    private bool IsScenePresentGenerationCurrent(int generation) =>
        generation == _scene3DShaderGeneration
        && !IsWindowClosingOrClosed
        && ViewModel.Scene3DPreview.IsShaderViewEnabled
        && ViewModel.Scene3DPreview.IsSceneModeActive
        && MeshPreviewControl.IsSceneShaderCompositeAllowed(GetActiveScene3DDisplayMode())
        && !ViewModel.Scene3DPreview.IsMeshDebugModeActive;

    private async Task PresentSceneD3D11FrameAsync(
        Scene3DShaderFrame frame,
        long? rendererAdapterLuid,
        int generation,
        long presentSeq)
    {
        var host = SceneGpuPreviewHost;
        if (host == null
            || !IsScenePresentGenerationCurrent(generation)
            || presentSeq != _scene3DShaderLatestD3D11PresentSeq)
        {
            return;
        }

        PreviewGpuSurface? surface = null;
        try
        {
            surface = await EnsureSceneGpuSurfaceAsync(ShaderPreviewBackendKind.Direct3D11).ConfigureAwait(true);
            if (!IsScenePresentGenerationCurrent(generation)
                || presentSeq != _scene3DShaderLatestD3D11PresentSeq)
            {
                return;
            }

            if (rendererAdapterLuid is not > 0
                || surface.AdapterLuid is not > 0
                || rendererAdapterLuid.Value != surface.AdapterLuid.Value)
            {
                throw new InvalidOperationException(
                    rendererAdapterLuid is > 0 && surface.AdapterLuid is > 0
                        ? $"The Direct3D 11 preview adapter does not match the compositor adapter (renderer 0x{rendererAdapterLuid.Value:X16}, compositor 0x{surface.AdapterLuid.Value:X16})."
                        : "The Direct3D 11 preview adapter or compositor adapter LUID is unavailable.");
            }

            bool presented = await surface.PresentSharedHandleAsync(
                frame.SharedPresentHandle,
                frame.Width,
                frame.Height,
                frame.PresentSlotIndex >= 0 ? frame.PresentSlotIndex : 0,
                isCurrent: () => IsScenePresentGenerationCurrent(generation),
                isSuperseded: () => presentSeq != _scene3DShaderLatestD3D11PresentSeq).ConfigureAwait(true);
            if (presented && IsScenePresentGenerationCurrent(generation))
            {
                _scene3DShaderPresentedGeneration = generation;
                if (!host.IsVisible)
                {
                    host.IsVisible = true;
                }
                surface.Resize();
                SyncSceneOverlayHostVisibility(allowOverlay: true);
                WakeDeferredPresentRetryIfNeeded(generation);
            }
        }
        catch (Exception ex)
        {
            if (!IsScenePresentGenerationCurrent(generation))
            {
                return;
            }
            LogScene3DShaderWarningOnce(
                "d3d11-present",
                ex.Message,
                $"Direct3D 11 scene present failed: {ex.Message}");
            GLPreviewControl?.NativeScenePresentationActive = false;
            GLPreviewControl?.InvalidateSceneOverlay();
            host.IsVisible = false;
            if (SceneOverlayHost != null)
            {
                SceneOverlayHost.IsVisible = false;
            }
            await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
        }
    }

    private async Task ResetSceneGpuSurfaceImportsAsync()
    {
        var surface = _sceneGpuSurface;
        if (surface == null)
        {
            return;
        }
        if (surface.CachedSlotCount == 0)
        {
            surface.SetVisible(false);
            return;
        }
        try
        {
            await surface.ResetAsync().ConfigureAwait(true);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task ResetSceneGpuSurfaceAsync(PreviewGpuSurface? expectedSurface = null)
    {
        var surface = _sceneGpuSurface;
        if (expectedSurface != null && !ReferenceEquals(surface, expectedSurface))
        {
            return;
        }
        _sceneGpuSurface = null;
        _sceneGpuSurfaceInitialization = null;
        _sceneGpuSurfaceBackend = null;
        if (SceneGpuPreviewHost != null)
        {
            SceneGpuPreviewHost.IsVisible = false;
        }
        if (surface != null)
        {
            await surface.DisposeAsync().ConfigureAwait(true);
        }
    }

    private Task<PreviewGpuSurface> GetNativeMeshSurfaceAsync()
    {
        var backend = ShaderPreviewRendererFactory.Default.PreferredBackend
            ?? throw new PlatformNotSupportedException("No graphics backend is available.");
        return EnsureSceneGpuSurfaceAsync(backend);
    }

    private async Task PresentSceneVulkanFrameAsync(
        VulkanZeroCopyFramePacket packet,
        Scene3DShaderViewWorker worker,
        int generation,
        long presentSeq)
    {
        var host = SceneGpuPreviewHost;
        if (host == null
            || !IsScenePresentGenerationCurrent(generation)
            || presentSeq != _scene3DShaderLatestVulkanPresentSeq)
        {
            DiscardVulkanFrame(worker, packet);
            return;
        }

        PreviewGpuSurface? surface = null;
        bool packetHandled = false;
        try
        {
            surface = await EnsureSceneGpuSurfaceAsync(ShaderPreviewBackendKind.Vulkan).ConfigureAwait(true);
            if (!IsScenePresentGenerationCurrent(generation)
                || presentSeq != _scene3DShaderLatestVulkanPresentSeq)
            {
                DiscardVulkanFrame(worker, packet);
                return;
            }
            bool presented = await surface.Vulkan.PresentAsync(
                packet,
                frame => worker.TryExportVulkanPresentSlotAsync(frame),
                (frame, signaled) =>
                {
                    packetHandled = true;
                    if (signaled)
                    {
                        NotifyVulkanPresentConsumerCompletedSafe(worker, frame, consumerSignaledExternalSemaphore: true);
                    }
                    else
                    {
                        DiscardVulkanFrame(worker, frame);
                    }
                    return Task.CompletedTask;
                },
                isCurrent: () => IsScenePresentGenerationCurrent(generation),
                isSuperseded: () => presentSeq != _scene3DShaderLatestVulkanPresentSeq)
                .ConfigureAwait(true);
            if (presented && IsScenePresentGenerationCurrent(generation))
            {
                _scene3DShaderPresentedGeneration = generation;
                if (!host.IsVisible)
                {
                    host.IsVisible = true;
                }
                surface.Resize();
                SyncSceneOverlayHostVisibility(allowOverlay: true);
                WakeDeferredPresentRetryIfNeeded(generation);
            }
        }
        catch (Exception ex)
        {
            if (!packetHandled)
            {
                DiscardVulkanFrame(worker, packet);
            }
            if (!IsScenePresentGenerationCurrent(generation))
            {
                return;
            }
            LogScene3DShaderWarningOnce(
                "vulkan-present",
                ex.Message,
                $"Vulkan scene present failed: {ex.Message}");
            GLPreviewControl?.NativeScenePresentationActive = false;
            GLPreviewControl?.InvalidateSceneOverlay();
            host.IsVisible = false;
            if (SceneOverlayHost != null)
            {
                SceneOverlayHost.IsVisible = false;
            }
            await ResetSceneGpuSurfaceAsync(surface).ConfigureAwait(true);
        }
    }

    private static void ReleaseUnpresentedFrame(Scene3DShaderViewWorker worker, Scene3DShaderFrame? frame)
    {
        frame?.OpenGlPresentPacket?.Release();
        if (frame?.VulkanPresentPacket is { } packet) DiscardVulkanFrame(worker, packet);
    }

    private static void DiscardVulkanFrame(Scene3DShaderViewWorker worker, VulkanZeroCopyFramePacket packet)
    {
        try
        {
            Task discard = worker.DiscardVulkanPresentFrameAsync(packet);
            if (!discard.IsCompletedSuccessfully)
                _ = discard.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static void NotifyVulkanPresentConsumerCompletedSafe(
        Scene3DShaderViewWorker worker,
        VulkanZeroCopyFramePacket packet,
        bool consumerSignaledExternalSemaphore)
    {
        try
        {
            Task notifyTask = worker.NotifyVulkanPresentConsumerCompletedAsync(packet, consumerSignaledExternalSemaphore);
            if (!notifyTask.IsCompletedSuccessfully)
            {
                _ = notifyTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private static bool FlushVulkanPresentSlotForFenceConsumerSafe(
        Scene3DShaderViewWorker worker,
        VulkanZeroCopyFramePacket packet)
    {
        try
        {
            var flushTask = worker.FlushVulkanPresentSlotForFenceConsumerAsync(packet);
            if (flushTask.Wait(TimeSpan.FromSeconds(2))) return flushTask.Result;
            _ = flushTask.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
        }
        catch (AggregateException ex) when (ex.InnerExceptions.All(static inner => inner is OperationCanceledException or ObjectDisposedException))
        {
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        return false;
    }

    private void OnScene3DMeshStreamingCompleted(Scene3DPreviewSnapshot snapshot)
    {
        if (snapshot == null || IsWindowClosingOrClosed)
        {
            return;
        }

        Dispatcher.UIThread.Post(() =>
        {
            if (IsWindowClosingOrClosed
                || !ViewModel.Scene3DPreview.IsShaderViewEnabled
                || _scene3DShaderWorker == null
                || !ReferenceEquals(snapshot, _scene3DShaderSnapshot)
                || IsScene3DMeshStreamingActive)
            {
                return;
            }

            _scene3DShaderNextPrepItem = 0;
            _scene3DShaderHasMoreToPrepare = true;
            TickScene3DShaderView();
        }, DispatcherPriority.Render);
    }

    private static string FormatScene3DShaderEnvException(Exception ex)
    {
        string? topFrame = null;
        if (!string.IsNullOrWhiteSpace(ex.StackTrace))
        {
            using var reader = new StringReader(ex.StackTrace);
            while (reader.ReadLine() is { } line)
            {
                var trimmed = line.Trim();
                if (trimmed.Length > 0)
                {
                    topFrame = trimmed;
                    break;
                }
            }
        }
        return topFrame != null
            ? $"{ex.GetType().Name}: {ex.Message} @ {topFrame}"
            : $"{ex.GetType().Name}: {ex.Message}";
    }

    internal static HashSet<int> CollectReferencedLightmapIndices(
        Scene3DPreviewSnapshot snapshot,
        bool includeInactive)
    {
        var referenced = new HashSet<int>();
        if (snapshot?.Items == null)
        {
            return referenced;
        }

        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (item == null || item.IsCollider || item.LightmapIndex < 0)
            {
                continue;
            }
            if (includeInactive || item.IsActive)
            {
                referenced.Add(item.LightmapIndex);
            }
        }
        return referenced;
    }

    internal static bool TryReclaimStreamingWaveLohGarbage(
        ref long lastTrimAllocatedBytes,
        long allocationIntervalBytes = Scene3DShaderWaveLohTrimAllocationIntervalBytes)
    {
        long allocatedNow = GC.GetTotalAllocatedBytes(precise: false);
        long last = Volatile.Read(ref lastTrimAllocatedBytes);
        if (last == 0)
        {
            Volatile.Write(ref lastTrimAllocatedBytes, allocatedNow);
            return false;
        }

        if (allocatedNow - last < allocationIntervalBytes)
        {
            return false;
        }

        Volatile.Write(ref lastTrimAllocatedBytes, allocatedNow);
        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
        return true;
    }

    private void TryReleaseIdleShaderSessionHeadersOnUiThread(int generation)
    {
        if (generation != _scene3DShaderGeneration
            || IsWindowClosingOrClosed
            || _scene3DShaderPreparing
            || _scene3DShaderHasMoreToPrepare
            || _scene3DShaderUrgentFullMeshUpgrades.Count > 0
            || !_scene3DShaderEnvironmentLoadCompleted
            || _scene3DShaderDeferredLightmapLoading
            || IsScene3DMeshStreamingActive)
        {
            return;
        }

        var session = _scene3DShaderAssetSession;
        bool hasStandaloneToRelease = session != null && session.OpenStandaloneFileCount > 0;
        bool needsOneTimeIdleCompact = _scene3DShaderIdleCompactedGeneration != generation;
        if (!hasStandaloneToRelease && !needsOneTimeIdleCompact)
        {
            return;
        }

        _scene3DShaderIdleCompactedGeneration = generation;
        _ = Task.Run(() =>
        {
            try
            {
                if (session != null)
                {
                    _ = session.ReleaseIdleStandaloneFileHeaders();
                }

                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }
            catch
            {
                // Best-effort idle header release and background GC; session transparently re-opens on demand.
            }
        });
    }

    private void StartDeferredScene3DShaderLightmapsAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        List<Scene3DLightmapEntry> deferredLightmaps,
        int generation,
        CancellationToken prepToken)
    {
        if (deferredLightmaps.Count == 0 || _scene3DShaderDeferredLightmapLoading)
        {
            return;
        }

        _scene3DShaderDeferredLightmapLoading = true;
        var entries = deferredLightmaps.ToArray();
        deferredLightmaps.Clear();

        _ = Task.Run(async () =>
        {
            string? fatalError = null;
            var attempted = new HashSet<int>(entries.Length);
            try
            {
                var cache = ShaderPreviewSceneCache.Shared.CreateScopedView(worker.TryGetUploadedTextureStub);
                for (int i = 0; i < entries.Length; i++)
                {
                    prepToken.ThrowIfCancellationRequested();
                    var entry = entries[i];
                    attempted.Add(entry.Index);
                    try
                    {
                        var colorTex = session.TryPrepareTexture(entry.ColorLightmap, linearColorSpace: true, cache, prepToken, out var colorFormat);
                        if (colorTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                            throw new InvalidDataException("Missing color lightmap texture.");

                        var dirTex = entry.DirLightmap.IsValid
                            ? session.TryPrepareTexture(entry.DirLightmap, linearColorSpace: true, cache, prepToken, out _)
                            : null;
                        if (entry.DirLightmap.IsValid && dirTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                            throw new InvalidDataException("Missing directional lightmap texture.");

                        var maskTex = entry.ShadowMask.IsValid
                            ? session.TryPrepareTexture(entry.ShadowMask, linearColorSpace: true, cache, prepToken, out _)
                            : null;
                        if (entry.ShadowMask.IsValid && maskTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                            throw new InvalidDataException("Missing shadow mask texture.");

                        var gpuEntry = new Scene3DLightmapGpuEntry(entry.Index, colorTex, colorFormat, dirTex, maskTex);
                        await worker.EnqueueUploadAsync(r => r.AddLightmap(gpuEntry), prepToken).ConfigureAwait(false);
                        int loadedLmIdx = entry.Index;
                        Dispatcher.UIThread.Post(() =>
                        {
                            if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed) return;
                            _scene3DShaderLoadedLightmapIndices.Add(loadedLmIdx);
                            _scene3DShaderFailedLightmapIndices.Remove(loadedLmIdx);
                            _scene3DShaderDrawStateDirty = true;
                            _scene3DShaderAssetsChanged = true;
                            TickScene3DShaderView();
                        }, Scene3DShaderWaveCompletionPriority);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce($"env:lm:{entry.Index}", ex.Message,
                            $"Scene lightmap {entry.Index} skipped: {FormatScene3DShaderEnvException(ex)}");
                        int failedLmIdx = entry.Index;
                        Dispatcher.UIThread.Post(
                            () => MarkScene3DShaderLightmapFailedOnUiThread(generation, failedLmIdx),
                            Scene3DShaderWaveCompletionPriority);
                    }
                }

                try { session.TrimToCapacity(); } catch { }
            }
            catch (OperationCanceledException)
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (generation == _scene3DShaderGeneration && !IsWindowClosingOrClosed)
                    {
                        _scene3DShaderDeferredLightmapLoading = false;
                    }
                }, Scene3DShaderWaveCompletionPriority);
                return;
            }
            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
            {
                fatalError ??= ex.Message;
            }
            catch (Exception ex)
            {
                LogScene3DShaderWarningOnce("env:lm:deferred", ex.Message,
                    $"Deferred scene lightmaps stage skipped: {FormatScene3DShaderEnvException(ex)}");
            }

            string? capturedFatal = fatalError;
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                _scene3DShaderDeferredLightmapLoading = false;
                if (capturedFatal != null)
                {
                    HandleFatalScene3DShaderDeviceFailure(generation, capturedFatal);
                    return;
                }

                bool anyFailed = false;
                foreach (int lmIdx in attempted)
                {
                    if (!_scene3DShaderLoadedLightmapIndices.Contains(lmIdx))
                    {
                        _scene3DShaderFailedLightmapIndices.Add(lmIdx);
                        anyFailed = true;
                    }
                }
                if (anyFailed && _scene3DShaderLightmaps.Count > 0)
                {
                    _scene3DShaderLightmaps = _scene3DShaderLightmaps
                        .Where(kv => !_scene3DShaderFailedLightmapIndices.Contains(kv.Key))
                        .ToFrozenDictionary();
                    _scene3DShaderMaterialMeshIndex = null;
                    _scene3DShaderNextPrepItem = 0;
                    _scene3DShaderHasMoreToPrepare = true;
                    _scene3DShaderDrawStateDirty = true;
                    _scene3DShaderAssetsChanged = true;
                    TickScene3DShaderView();
                }

                TryReleaseIdleShaderSessionHeadersOnUiThread(generation);
            }, Scene3DShaderWaveCompletionPriority);
        }, prepToken);
    }

    private void StartScene3DShaderEnvironmentLoadAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var snapshot = request.Snapshot;
        bool initialIncludeInactive = ViewModel.Scene3DPreview.ShowInactiveObjects;
        bool hasEnv = snapshot.Environment != null;
        bool hasLightmaps = snapshot.Lightmaps is { Count: > 0 };
        bool hasProbes = snapshot.ReflectionProbes is { Count: > 0 };
        bool hasUrpDecals = snapshot.Environment?.UrpDecalProjectors is { Count: > 0 };
        bool hasHdrpCookies = false;
        if (snapshot.SceneLights is { Count: > 0 } snapshotLights)
        {
            for (int i = 0; i < snapshotLights.Count; i++)
            {
                if (snapshotLights[i].Hdrp?.CookieTextureRef is { IsValid: true })
                {
                    hasHdrpCookies = true;
                    break;
                }
            }
        }
        if (!hasEnv && !hasLightmaps && !hasProbes && !hasHdrpCookies && !hasUrpDecals)
        {
            _scene3DShaderEnvironmentLoadCompleted = true;
            TryReleaseIdleShaderSessionHeadersOnUiThread(generation);
            return;
        }

        List<Scene3DLightmapEntry>? initialLightmapQueue = null;
        List<Scene3DLightmapEntry>? deferredInactiveLightmaps = null;
        HashSet<int>? attemptedLightmapIndices = null;
        if (hasLightmaps)
        {
            var activeLmRefs = CollectReferencedLightmapIndices(snapshot, includeInactive: false);
            var allLmRefs = CollectReferencedLightmapIndices(snapshot, includeInactive: true);
            var initialLmRefs = initialIncludeInactive ? allLmRefs : activeLmRefs;
            initialLightmapQueue = new List<Scene3DLightmapEntry>();
            attemptedLightmapIndices = new HashSet<int>();
            foreach (var entry in snapshot.Lightmaps)
            {
                if (entry == null || entry.Index < 0 || !entry.ColorLightmap.IsValid)
                {
                    continue;
                }
                if (initialLmRefs.Contains(entry.Index))
                {
                    initialLightmapQueue.Add(entry);
                    attemptedLightmapIndices.Add(entry.Index);
                }
                else if (allLmRefs.Contains(entry.Index))
                {
                    deferredInactiveLightmaps ??= new List<Scene3DLightmapEntry>();
                    deferredInactiveLightmaps.Add(entry);
                }
            }
            _scene3DShaderDeferredInactiveLightmaps = deferredInactiveLightmaps;
        }

        _ = Task.Run(async () =>
        {
            bool hasSkybox = false;
            var probeBoundsList = new List<Scene3DReflectionProbeBounds>();
            bool anyEnvUploaded = false;
            string? fatalError = null;

            try
            {
                var cache = ShaderPreviewSceneCache.Shared.CreateScopedView(worker.TryGetUploadedTextureStub);
                var env = snapshot.Environment;

                // 1. Real Scene Skybox material
                if (env?.SkyboxMaterial.IsValid == true)
                {
                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        var skyboxScene = session.TryPrepareSkyboxMaterial(env, prepToken, cache);
                        if (skyboxScene != null)
                        {
                            await worker.EnqueueUploadAsync(r => r.SetSkyboxMaterial(skyboxScene), prepToken).ConfigureAwait(false);
                            hasSkybox = true;
                            anyEnvUploaded = true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce("env:skybox", ex.Message,
                            $"Scene skybox could not be prepared: {FormatScene3DShaderEnvException(ex)}");
                    }
                }

                // 1b. HDRP Volume Sky (HDRISky cubemaps + PhysicallyBasedSky / GradientSky)
                if (env?.HdrpVolumes is { } hdrpVolumes)
                {
                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        var hdrpSkyCubemaps = new Dictionary<string, ShaderPreviewTexture>(StringComparer.OrdinalIgnoreCase);

                        void TryLoadHdrpSkyCubemap(Scene3DAssetRef? maybeRef)
                        {
                            if (maybeRef is not { IsValid: true } cubeRef)
                            {
                                return;
                            }

                            string key = cubeRef.EffectiveUniqueId;
                            if (string.IsNullOrWhiteSpace(key) || hdrpSkyCubemaps.ContainsKey(key))
                            {
                                return;
                            }

                            prepToken.ThrowIfCancellationRequested();
                            try
                            {
                                var cubeTex = session.TryPrepareTexture(cubeRef, linearColorSpace: true, cache, prepToken, out _);
                                if (cubeTex is { Dimension: ShaderPreviewTextureDimension.Cube })
                                {
                                    hdrpSkyCubemaps[key] = cubeTex;
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                            {
                                fatalError = ex.Message;
                                throw;
                            }
                            catch (Exception ex)
                            {
                                LogScene3DShaderWarningOnce($"env:hdrpsky:{key}", ex.Message,
                                    $"HDRP sky cubemap skipped: {FormatScene3DShaderEnvException(ex)}");
                            }
                        }

                        TryLoadHdrpSkyCubemap(hdrpVolumes.DefaultProfile?.HdriSky?.Cubemap);
                        if (hdrpVolumes.Volumes != null)
                        {
                            for (int i = 0; i < hdrpVolumes.Volumes.Count; i++)
                            {
                                TryLoadHdrpSkyCubemap(hdrpVolumes.Volumes[i]?.HdriSky?.Cubemap);
                            }
                        }

                        await worker.EnqueueUploadAsync(r => r.SetHdrpSkyCubemaps(hdrpSkyCubemaps), prepToken).ConfigureAwait(false);
                        if (hdrpSkyCubemaps.Count > 0)
                        {
                            anyEnvUploaded = true;
                        }

                        if (HasHdrpVolumeSky(env))
                        {
                            hasSkybox = true;
                            anyEnvUploaded = true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce("env:hdrpsky:stage", ex.Message,
                            $"HDRP volume sky stage skipped: {FormatScene3DShaderEnvException(ex)}");
                    }
                }

                // 1c. HDRP Light Cookies (2D / Cube cookies attached to HDAdditionalLightData)
                if (hasHdrpCookies || env?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition)
                {
                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        var hdrpLightCookies = new Dictionary<string, ShaderPreviewTexture>(StringComparer.OrdinalIgnoreCase);
                        if (snapshot.SceneLights is { Count: > 0 } lights)
                        {
                            for (int i = 0; i < lights.Count; i++)
                            {
                                if (lights[i].Hdrp?.CookieTextureRef is not { IsValid: true } cookieRef)
                                {
                                    continue;
                                }

                                string key = cookieRef.EffectiveUniqueId;
                                if (string.IsNullOrWhiteSpace(key) || hdrpLightCookies.ContainsKey(key))
                                {
                                    continue;
                                }

                                prepToken.ThrowIfCancellationRequested();
                                try
                                {
                                    var cookieTex = session.TryPrepareTexture(cookieRef, linearColorSpace: true, cache, prepToken, out _);
                                    if (cookieTex is { Dimension: ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Cube })
                                    {
                                        hdrpLightCookies[key] = cookieTex;
                                    }
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                                {
                                    fatalError = ex.Message;
                                    throw;
                                }
                                catch (Exception ex)
                                {
                                    LogScene3DShaderWarningOnce($"env:hdrpcookie:{key}", ex.Message,
                                        $"HDRP light cookie skipped: {FormatScene3DShaderEnvException(ex)}");
                                }
                            }
                        }

                        await worker.EnqueueUploadAsync(r => r.SetHdrpLightCookies(hdrpLightCookies), prepToken).ConfigureAwait(false);
                        if (hdrpLightCookies.Count > 0)
                        {
                            anyEnvUploaded = true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce("env:hdrpcookie:stage", ex.Message,
                            $"HDRP light cookies stage skipped: {FormatScene3DShaderEnvException(ex)}");
                    }
                }

                // 2. Environment Reflection Cubemap (Custom when DefaultReflectionMode == 1, else GeneratedSkyboxReflection)
                if (env != null)
                {
                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        Scene3DAssetRef reflRef = env.DefaultReflectionMode == 1 && env.CustomReflectionTexture.IsValid
                            ? env.CustomReflectionTexture
                            : (env.GeneratedSkyboxReflectionTexture.IsValid
                                ? env.GeneratedSkyboxReflectionTexture
                                : env.CustomReflectionTexture);
                        if (reflRef.IsValid)
                        {
                            var reflTex = session.TryPrepareTexture(reflRef, linearColorSpace: true, cache, prepToken, out var reflFormat);
                            if (reflTex is { Dimension: ShaderPreviewTextureDimension.Cube })
                            {
                                // Pass base intensity 1.0 here because SceneRenderer.ResolveFrameEnvironmentAndBakeIbl
                                // applies env.ReflectionIntensity dynamically each frame (avoiding squaring intensity).
                                await worker.EnqueueUploadAsync(
                                    r => r.SetEnvironmentReflection(reflTex, reflFormat, intensity: 1f),
                                    prepToken).ConfigureAwait(false);
                                anyEnvUploaded = true;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce("env:reflection", ex.Message,
                            $"Scene environment reflection cubemap skipped: {FormatScene3DShaderEnvException(ex)}");
                    }
                }

                // 3. Demand-driven Lightmaps (upload ONLY lightmaps referenced by active renderers initially;
                //    inactive-only lightmaps stay deferred until ShowInactiveObjects is enabled).
                if (initialLightmapQueue is { Count: > 0 })
                {
                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        var depths = new Dictionary<int, float>();
                        foreach (var visible in request.Items)
                        {
                            int index = visible.Item.LightmapIndex;
                            if (index >= 0 && (!depths.TryGetValue(index, out float depth) || visible.ViewDepth < depth))
                                depths[index] = visible.ViewDepth;
                        }
                        foreach (var entry in initialLightmapQueue
                            .OrderBy(lm => depths.GetValueOrDefault(lm.Index, float.PositiveInfinity)))
                        {
                            prepToken.ThrowIfCancellationRequested();
                            try
                            {
                                var colorTex = session.TryPrepareTexture(entry.ColorLightmap, linearColorSpace: true, cache, prepToken, out var colorFormat);
                                if (colorTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                                    throw new InvalidDataException("Missing color lightmap texture.");

                                var dirTex = entry.DirLightmap.IsValid
                                    ? session.TryPrepareTexture(entry.DirLightmap, linearColorSpace: true, cache, prepToken, out _)
                                    : null;
                                if (entry.DirLightmap.IsValid && dirTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                                    throw new InvalidDataException("Missing directional lightmap texture.");

                                var maskTex = entry.ShadowMask.IsValid
                                    ? session.TryPrepareTexture(entry.ShadowMask, linearColorSpace: true, cache, prepToken, out _)
                                    : null;
                                if (entry.ShadowMask.IsValid && maskTex is not { Dimension: ShaderPreviewTextureDimension.Texture2D })
                                    throw new InvalidDataException("Missing shadow mask texture.");

                                var gpuEntry = new Scene3DLightmapGpuEntry(entry.Index, colorTex, colorFormat, dirTex, maskTex);
                                await worker.EnqueueUploadAsync(r => r.AddLightmap(gpuEntry), prepToken).ConfigureAwait(false);
                                TryReclaimStreamingWaveLohGarbage(ref _scene3DShaderLastWaveLohTrimAllocatedBytes);
                                int loadedLmIdx = entry.Index;
                                Dispatcher.UIThread.Post(() =>
                                {
                                    if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed) return;
                                    _scene3DShaderLoadedLightmapIndices.Add(loadedLmIdx);
                                    _scene3DShaderFailedLightmapIndices.Remove(loadedLmIdx);
                                    _scene3DShaderDrawStateDirty = true;
                                    _scene3DShaderAssetsChanged = true;
                                    TickScene3DShaderView();
                                }, Scene3DShaderWaveCompletionPriority);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                            {
                                fatalError = ex.Message;
                                throw;
                            }
                            catch (Exception ex)
                            {
                                LogScene3DShaderWarningOnce($"env:lm:{entry.Index}", ex.Message,
                                    $"Scene lightmap {entry.Index} skipped: {FormatScene3DShaderEnvException(ex)}");
                                int failedLmIdx = entry.Index;
                                Dispatcher.UIThread.Post(
                                    () => MarkScene3DShaderLightmapFailedOnUiThread(generation, failedLmIdx),
                                    Scene3DShaderWaveCompletionPriority);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce("env:lm:stage", ex.Message,
                            $"Scene lightmaps stage skipped: {FormatScene3DShaderEnvException(ex)}");
                    }
                }

                // 4. ReflectionProbes (RH -> Unity LH -X bounds)
                if (snapshot.ReflectionProbes is { Count: > 0 } probes)
                {
                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        var gpuProbes = new List<Scene3DReflectionProbeGpuEntry>(probes.Count);
                        for (int i = 0; i < probes.Count; i++)
                        {
                            prepToken.ThrowIfCancellationRequested();
                            var probe = probes[i];
                            if (probe == null || !probe.IsEnabled || !probe.EffectiveTexture.IsValid)
                            {
                                continue;
                            }

                            try
                            {
                                var cubeTex = session.TryPrepareTexture(probe.EffectiveTexture, linearColorSpace: true, cache, prepToken, out var cubeFormat);
                                if (cubeTex is not { Dimension: ShaderPreviewTextureDimension.Cube })
                                {
                                    continue;
                                }

                                var gpuEntry = ConvertReflectionProbeToGpuEntry(probe, cubeTex, cubeFormat, out var bounds);
                                gpuProbes.Add(gpuEntry);
                                probeBoundsList.Add(bounds);
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                            {
                                fatalError = ex.Message;
                                throw;
                            }
                            catch (Exception ex)
                            {
                                LogScene3DShaderWarningOnce($"env:probe:{i}", ex.Message,
                                    $"Reflection probe '{probe.Name}' skipped: {FormatScene3DShaderEnvException(ex)}");
                            }
                        }

                        if (gpuProbes.Count > 0)
                        {
                            await worker.EnqueueUploadAsync(r => r.SetReflectionProbes(gpuProbes), prepToken).ConfigureAwait(false);
                            anyEnvUploaded = true;
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce("env:probe:stage", ex.Message,
                            $"Reflection probes stage skipped: {FormatScene3DShaderEnvException(ex)}");
                    }
                }

                // 5. HDRP DecalProjector Materials & Descriptors
                if (env?.HdrpDecalProjectors is { Count: > 0 } decalProjectors)
                {
                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        var uniqueMaterials = new Dictionary<(string File, long PathId), Scene3DHdrpDecalProjectorInfo>();
                        for (int i = 0; i < decalProjectors.Count; i++)
                        {
                            var proj = decalProjectors[i];
                            if (proj == null || proj.MaterialPathId == 0)
                            {
                                continue;
                            }
                            string matFile = string.IsNullOrEmpty(proj.MaterialSourceFileName)
                                ? proj.SourceFileName
                                : proj.MaterialSourceFileName;
                            var matId = (matFile.ToLowerInvariant(), proj.MaterialPathId);
                            uniqueMaterials.TryAdd(matId, proj);
                        }

                        var uploadedMatKeys = new Dictionary<(string File, long PathId), int>(uniqueMaterials.Count);
                        foreach (var (matId, sampleProj) in uniqueMaterials)
                        {
                            prepToken.ThrowIfCancellationRequested();
                            try
                            {
                                var decalScene = session.TryPrepareHdrpDecalProjectorMaterial(env, sampleProj, prepToken, cache);
                                if (decalScene == null || !D3D11ShaderPreviewRenderer.SupportsSceneRendering(decalScene, out _))
                                {
                                    continue;
                                }

                                int matKey = Interlocked.Increment(ref _scene3DShaderNextMaterialKey);
                                await worker.EnqueueUploadAsync(r => r.AddMaterial(matKey, decalScene), prepToken).ConfigureAwait(false);
                                uploadedMatKeys[matId] = matKey;
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                            {
                                fatalError = ex.Message;
                                throw;
                            }
                            catch (Exception ex)
                            {
                                LogScene3DShaderWarningOnce($"env:decal:{matId.File}:{matId.PathId}", ex.Message,
                                    $"HDRP DecalProjector material '{sampleProj.MaterialName}' skipped: {FormatScene3DShaderEnvException(ex)}");
                            }
                        }

                        if (uploadedMatKeys.Count > 0)
                        {
                            var projectorDraws = new List<Scene3DHdrpDecalProjectorDraw>(decalProjectors.Count);
                            for (int i = 0; i < decalProjectors.Count; i++)
                            {
                                var proj = decalProjectors[i];
                                if (proj == null || proj.MaterialPathId == 0)
                                {
                                    continue;
                                }
                                string matFile = string.IsNullOrEmpty(proj.MaterialSourceFileName)
                                    ? proj.SourceFileName
                                    : proj.MaterialSourceFileName;
                                var matId = (matFile.ToLowerInvariant(), proj.MaterialPathId);
                                if (uploadedMatKeys.TryGetValue(matId, out int matKey))
                                {
                                    projectorDraws.Add(new Scene3DHdrpDecalProjectorDraw(matKey, proj));
                                }
                            }

                            if (projectorDraws.Count > 0)
                            {
                                await worker.EnqueueUploadAsync(r => r.SetHdrpDecalProjectors(projectorDraws), prepToken).ConfigureAwait(false);
                                anyEnvUploaded = true;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce("env:hdrpdecal:stage", ex.Message,
                            $"HDRP DecalProjector stage skipped: {FormatScene3DShaderEnvException(ex)}");
                    }
                }

                // 6. URP DecalProjector Materials & Descriptors (DBuffer / Screen-Space / ForwardEmissive)
                if (env?.UrpDecalProjectors is { Count: > 0 } urpDecalProjectors)
                {
                    prepToken.ThrowIfCancellationRequested();
                    try
                    {
                        var uniqueUrpMaterials = new Dictionary<(string File, long PathId), Scene3DHdrpDecalProjectorInfo>();
                        for (int i = 0; i < urpDecalProjectors.Count; i++)
                        {
                            var proj = urpDecalProjectors[i];
                            if (proj == null || proj.MaterialPathId == 0)
                            {
                                continue;
                            }
                            string matFile = string.IsNullOrEmpty(proj.MaterialSourceFileName)
                                ? proj.SourceFileName
                                : proj.MaterialSourceFileName;
                            var matId = (matFile.ToLowerInvariant(), proj.MaterialPathId);
                            uniqueUrpMaterials.TryAdd(matId, proj);
                        }

                        var uploadedUrpMatKeys = new Dictionary<(string File, long PathId), int>(uniqueUrpMaterials.Count);
                        foreach (var (matId, sampleProj) in uniqueUrpMaterials)
                        {
                            prepToken.ThrowIfCancellationRequested();
                            try
                            {
                                var decalScene = session.TryPrepareUrpDecalProjectorMaterial(env, sampleProj, prepToken, cache);
                                if (decalScene == null || !D3D11ShaderPreviewRenderer.SupportsSceneRendering(decalScene, out _))
                                {
                                    continue;
                                }

                                int matKey = Interlocked.Increment(ref _scene3DShaderNextMaterialKey);
                                await worker.EnqueueUploadAsync(r => r.AddMaterial(matKey, decalScene), prepToken).ConfigureAwait(false);
                                uploadedUrpMatKeys[matId] = matKey;
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                            {
                                fatalError = ex.Message;
                                throw;
                            }
                            catch (Exception ex)
                            {
                                LogScene3DShaderWarningOnce($"env:urpdecal:{matId.File}:{matId.PathId}", ex.Message,
                                    $"URP DecalProjector material '{sampleProj.MaterialName}' skipped: {FormatScene3DShaderEnvException(ex)}");
                            }
                        }

                        if (uploadedUrpMatKeys.Count > 0)
                        {
                            var projectorDraws = new List<Scene3DHdrpDecalProjectorDraw>(urpDecalProjectors.Count);
                            for (int i = 0; i < urpDecalProjectors.Count; i++)
                            {
                                var proj = urpDecalProjectors[i];
                                if (proj == null || proj.MaterialPathId == 0)
                                {
                                    continue;
                                }
                                string matFile = string.IsNullOrEmpty(proj.MaterialSourceFileName)
                                    ? proj.SourceFileName
                                    : proj.MaterialSourceFileName;
                                var matId = (matFile.ToLowerInvariant(), proj.MaterialPathId);
                                if (uploadedUrpMatKeys.TryGetValue(matId, out int matKey))
                                {
                                    projectorDraws.Add(new Scene3DHdrpDecalProjectorDraw(matKey, proj));
                                }
                            }

                            if (projectorDraws.Count > 0)
                            {
                                await worker.EnqueueUploadAsync(r => r.SetUrpDecalProjectors(projectorDraws), prepToken).ConfigureAwait(false);
                                anyEnvUploaded = true;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                    {
                        fatalError = ex.Message;
                        throw;
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce("env:urpdecal:stage", ex.Message,
                            $"URP DecalProjector stage skipped: {FormatScene3DShaderEnvException(ex)}");
                    }
                }

                try
                {
                    session.TrimToCapacity();
                }
                catch (Exception ex)
                {
                    LogScene3DShaderWarningOnce("env:trim", ex.Message,
                        $"Scene environment cache trim skipped: {FormatScene3DShaderEnvException(ex)}");
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
            {
                fatalError ??= ex.Message;
            }
            catch (Exception ex)
            {
                LogScene3DShaderWarningOnce("env:load", ex.Message,
                    $"Scene environment setup skipped: {FormatScene3DShaderEnvException(ex)}");
            }

            string? capturedFatal = fatalError;
            var capturedProbes = probeBoundsList.ToArray();
            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                if (capturedFatal != null)
                {
                    HandleFatalScene3DShaderDeviceFailure(generation, capturedFatal);
                    return;
                }

                _scene3DShaderHasSkybox = hasSkybox;
                _scene3DShaderReflectionProbeBounds = capturedProbes;
                _scene3DShaderEnvironmentLoadCompleted = true;

                // Any attempted lightmap that still did not load falls back cleanly to non-lightmapped rendering
                // instead of hiding lightmapped geometry permanently. Deferred inactive-only lightmaps are preserved.
                bool anyLightmapFailed = false;
                if (attemptedLightmapIndices is { Count: > 0 } && _scene3DShaderLightmaps.Count > 0)
                {
                    List<int>? unresolved = null;
                    foreach (int lmIdx in attemptedLightmapIndices)
                    {
                        if (_scene3DShaderLightmaps.ContainsKey(lmIdx) && !_scene3DShaderLoadedLightmapIndices.Contains(lmIdx))
                        {
                            unresolved ??= new List<int>();
                            unresolved.Add(lmIdx);
                        }
                    }

                    if (unresolved != null && unresolved.Count > 0)
                    {
                        for (int i = 0; i < unresolved.Count; i++)
                        {
                            _scene3DShaderFailedLightmapIndices.Add(unresolved[i]);
                        }
                        _scene3DShaderLightmaps = _scene3DShaderLightmaps
                            .Where(kv => !_scene3DShaderFailedLightmapIndices.Contains(kv.Key))
                            .ToFrozenDictionary();
                        _scene3DShaderMaterialMeshIndex = null;
                        _scene3DShaderNextPrepItem = 0;
                        _scene3DShaderHasMoreToPrepare = true;
                        anyLightmapFailed = true;
                    }
                }

                if (anyEnvUploaded || anyLightmapFailed)
                {
                    _scene3DShaderDrawStateDirty = true;
                    _scene3DShaderAssetsChanged = true;
                    UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: true);
                    TickScene3DShaderView();
                }

                TryReleaseIdleShaderSessionHeadersOnUiThread(generation);
            }, Scene3DShaderWaveCompletionPriority);
        }, prepToken);
    }

    private void MarkScene3DShaderLightmapFailedOnUiThread(int generation, int lightmapIndex)
    {
        if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
        {
            return;
        }

        if (!_scene3DShaderFailedLightmapIndices.Add(lightmapIndex))
        {
            return;
        }

        if (_scene3DShaderLightmaps.ContainsKey(lightmapIndex))
        {
            _scene3DShaderLightmaps = _scene3DShaderLightmaps
                .Where(kv => kv.Key != lightmapIndex)
                .ToFrozenDictionary();
            _scene3DShaderMaterialMeshIndex = null;
            _scene3DShaderNextPrepItem = 0;
            _scene3DShaderHasMoreToPrepare = true;
        }

        _scene3DShaderDrawStateDirty = true;
        _scene3DShaderAssetsChanged = true;
        TickScene3DShaderView();
    }

    internal static Scene3DFallbackMaterialTextureSignature ComputeFallbackMaterialTextureSignature(
        Scene3DRenderItem item,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata> textureMeta)
    {
        int baseVer = item.TextureIndex >= 0 && textureMeta.TryGetValue(item.TextureIndex, out var bm) ? bm.Version : 0;
        int normVer = item.NormalTextureIndex >= 0 && textureMeta.TryGetValue(item.NormalTextureIndex, out var nm) ? nm.Version : 0;
        int maskVer = item.MaskTextureIndex >= 0 && textureMeta.TryGetValue(item.MaskTextureIndex, out var mm) ? mm.Version : 0;
        int emisVer = item.EmissionTextureIndex >= 0 && textureMeta.TryGetValue(item.EmissionTextureIndex, out var em) ? em.Version : 0;
        int hdrpVer = 0;
        if (item.HdrpLit is { } lit)
            foreach (var map in lit.Maps)
                if (textureMeta.TryGetValue(map.TextureIndex, out var meta))
                    hdrpVer = HashCode.Combine(hdrpVer, map.Slot, meta.Version);
        return new Scene3DFallbackMaterialTextureSignature(baseVer, normVer, maskVer, emisVer, hdrpVer);
    }

    private void SyncLiveOverrideFallbackMaterials(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var liveIndices = request.LiveEditedItemIndices;
        var items = request.Items;
        bool hasAnyFallbackTarget = liveIndices != null && liveIndices.Count > 0;
        if (!hasAnyFallbackTarget)
        {
            for (int i = 0; i < items.Count; i++)
            {
                if (IsSpriteFallbackRenderItem(items[i].Item))
                {
                    hasAnyFallbackTarget = true;
                    break;
                }
            }
        }

        if (!hasAnyFallbackTarget)
        {
            if (_scene3DShaderDispatchedLiveOverrideVersions.Count > 0)
            {
                var keysToRemove = _scene3DShaderDispatchedLiveOverrideVersions.Keys.ToArray();
                _scene3DShaderDispatchedLiveOverrideVersions.Clear();
                _scene3DShaderReadyLiveOverrideMaterials.Clear();
                _scene3DShaderDrawStateDirty = true;
                _scene3DShaderAssetsChanged = true;
                _ = worker.EnqueueUploadAsync(renderer =>
                {
                    for (int i = 0; i < keysToRemove.Length; i++)
                    {
                        renderer.RemoveFallbackMaterial(keysToRemove[i]);
                    }
                }, prepToken);
            }
            return;
        }

        List<(int LiveKey, Scene3DRenderItem Item, MaterialLivePreviewOverride? MaterialOverride)>? updates = null;
        var activeKeys = new HashSet<int>(liveIndices?.Count ?? 16);
        var neededTextures = new HashSet<int>();

        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i].Item;
            bool isLiveItem = liveIndices != null && liveIndices.Contains(item.Index);
            bool isSpriteItem = IsSpriteFallbackRenderItem(item);
            if (!isLiveItem && !isSpriteItem)
            {
                continue;
            }

            RequestTexture(item.TextureIndex);
            RequestTexture(item.NormalTextureIndex);
            RequestTexture(item.MaskTextureIndex);
            RequestTexture(item.EmissionTextureIndex);
            if (item.HdrpLit is { } lit)
                foreach (var map in lit.Maps) RequestTexture(map.TextureIndex);
            int liveKey = LiveOverrideFallbackMaterialKey(item.Index);
            activeKeys.Add(liveKey);
            var texSig = ComputeFallbackMaterialTextureSignature(item, _scene3DShaderFallbackTextureMeta);
            int combinedVersion = HashCode.Combine(isLiveItem ? request.OverrideVersion : 0, texSig);
            if (_scene3DShaderDispatchedLiveOverrideVersions.TryGetValue(liveKey, out int prevVer) && prevVer == combinedVersion)
            {
                continue;
            }

            _scene3DShaderDispatchedLiveOverrideVersions[liveKey] = combinedVersion;
            var matOverride = isLiveItem
                ? ResolveLiveMaterialOverrideForItem(item, request.LiveMaterialOverride, request.SessionMaterialOverrides)
                : null;
            updates ??= new List<(int, Scene3DRenderItem, MaterialLivePreviewOverride?)>(liveIndices?.Count ?? 16);
            updates.Add((liveKey, item, matOverride));
        }

        if (neededTextures.Count > 0)
        {
            var usage = EnsureStreamCacheBoundToSnapshot(request.Snapshot);
            _ = Task.Run(() => StreamSnapshotTexturesToGpu(request.Snapshot,
                () => prepToken.IsCancellationRequested, textureIndexFilter: neededTextures.Contains,
                onTextureBatch: batch => DispatchFallbackTextureGpuUploads(worker, request.Snapshot, usage, batch, generation, prepToken),
                cancellationToken: prepToken), prepToken);
        }

        void RequestTexture(int index)
        {
            if (index >= 0 && _scene3DEditTextureRequests.Add(index))
                neededTextures.Add(index);
        }

        List<int>? removals = null;
        foreach (int existingKey in _scene3DShaderDispatchedLiveOverrideVersions.Keys.ToArray())
        {
            if (!activeKeys.Contains(existingKey))
            {
                _scene3DShaderDispatchedLiveOverrideVersions.Remove(existingKey);
                _scene3DShaderReadyLiveOverrideMaterials.Remove(existingKey);
                removals ??= new List<int>();
                removals.Add(existingKey);
            }
        }

        if (removals != null && removals.Count > 0)
        {
            _scene3DShaderDrawStateDirty = true;
            _scene3DShaderAssetsChanged = true;
            var removedCopy = removals;
            _ = worker.EnqueueUploadAsync(renderer =>
            {
                for (int i = 0; i < removedCopy.Count; i++)
                {
                    renderer.RemoveFallbackMaterial(removedCopy[i]);
                }
            }, prepToken);
        }

        if (updates == null || updates.Count == 0)
        {
            return;
        }

        var metaSnapshot = _scene3DShaderFallbackTextureMeta;
        var sessionTexOverrides = request.SessionTextureOverrides;
        var updatesCopy = updates;
        _ = Task.Run(async () =>
        {
            var prepared = new List<(int Key, FallbackPbrMaterialData Data)>(updatesCopy.Count);
            for (int i = 0; i < updatesCopy.Count; i++)
            {
                if (prepToken.IsCancellationRequested)
                {
                    return;
                }

                var (liveKey, item, matOverride) = updatesCopy[i];
                var data = BuildFallbackPbrMaterialData(item, matOverride, metaSnapshot, sessionTexOverrides);
                prepared.Add((liveKey, data));
            }

            try
            {
                await worker.EnqueueUploadAsync(renderer =>
                {
                    for (int i = 0; i < prepared.Count; i++)
                    {
                        renderer.SetFallbackMaterial(prepared[i].Key, prepared[i].Data);
                    }
                }, prepToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                for (int i = 0; i < prepared.Count; i++)
                {
                    if (_scene3DShaderDispatchedLiveOverrideVersions.ContainsKey(prepared[i].Key))
                    {
                        _scene3DShaderReadyLiveOverrideMaterials.Add(prepared[i].Key);
                    }
                }

                _scene3DShaderDrawStateDirty = true;
                _scene3DShaderAssetsChanged = true;
                TickScene3DShaderView();
            }, DispatcherPriority.Render);
        }, prepToken);
    }

    private static MaterialLivePreviewOverride? ResolveLiveMaterialOverrideForItem(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? activeLive,
        IReadOnlyDictionary<Scene3DEditKey, MaterialLivePreviewOverride>? sessionOverrides)
    {
        if (activeLive != null && MaterialLivePreviewService.MatchesSceneItem(item, activeLive))
        {
            return activeLive;
        }

        if (sessionOverrides != null && item.MaterialPathId != 0)
        {
            var key = Scene3DEditKey.Create(item.MaterialSourceFileName, item.MaterialPathId);
            if (sessionOverrides.TryGetValue(key, out var found))
            {
                return found;
            }
        }

        return null;
    }

    internal static bool ShouldUpgradeMeshInPrepWave(
        Scene3DShaderMeshTier currentTier,
        bool itemHasReadyMaterialRequiringFullMesh,
        bool isMeshStreamingActive = false)
    {
        return currentTier switch
        {
            Scene3DShaderMeshTier.None => itemHasReadyMaterialRequiringFullMesh || !isMeshStreamingActive,
            Scene3DShaderMeshTier.FastUploaded => itemHasReadyMaterialRequiringFullMesh,
            _ => false
        };
    }

    internal static bool ShouldDeferDrawForFullMeshUpgrade(
        int meshKey,
        int itemMeshIndex,
        bool materialRequiresFullMesh,
        Scene3DShaderMeshTier meshTier)
    {
        // Only defer FastUploaded meshes that are awaiting an imminent full-mesh upgrade;
        // never permanently hide FullReady or CompactOnly meshes.
        return meshKey == itemMeshIndex
            && materialRequiresFullMesh
            && meshTier == Scene3DShaderMeshTier.FastUploaded;
    }

    internal static bool ShouldDeferDrawForPendingLightmap(
        bool isFallbackPbr,
        int itemLightmapIndex,
        IReadOnlySet<int> validLightmaps,
        IReadOnlyDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        IReadOnlySet<int> failedLightmaps,
        bool environmentLoadCompleted)
    {
        if (isFallbackPbr || itemLightmapIndex < 0)
        {
            return false;
        }

        if (validLightmaps.Contains(itemLightmapIndex))
        {
            return false;
        }

        if (environmentLoadCompleted || failedLightmaps.Contains(itemLightmapIndex))
        {
            // Declared lightmap failed to load; fall back to non-lightmapped rendering so geometry stays visible.
            return false;
        }

        return declaredLightmaps.ContainsKey(itemLightmapIndex);
    }

    internal static bool ShouldScheduleScene3DShaderRender(
        bool isStreamingActive,
        bool isImmediateUserOrCameraInput,
        bool hasRenderedUnifiedFrame,
        bool workerRenderBusy,
        double elapsedSinceLastStreamingRenderMs,
        int streamingRedrawIntervalMs = Scene3DShaderStreamingRedrawIntervalMs)
    {
        if (isImmediateUserOrCameraInput || !hasRenderedUnifiedFrame || !isStreamingActive)
        {
            return true;
        }

        if (workerRenderBusy)
        {
            return false;
        }

        return elapsedSinceLastStreamingRenderMs >= streamingRedrawIntervalMs;
    }

    internal static List<List<T>> PartitionBundleWorkGroups<T>(
        IReadOnlyList<List<T>> bundleGroups,
        int maxParallelTasks,
        int minSliceSize = 2)
    {
        var result = new List<List<T>>();
        if (bundleGroups == null || bundleGroups.Count == 0)
        {
            return result;
        }

        int targetTasks = Math.Max(1, maxParallelTasks);
        int minChunk = Math.Max(1, minSliceSize);

        var nonEmpty = new List<List<T>>(bundleGroups.Count);
        for (int i = 0; i < bundleGroups.Count; i++)
        {
            if (bundleGroups[i] is { Count: > 0 } group)
            {
                nonEmpty.Add(group);
            }
        }

        if (nonEmpty.Count == 0)
        {
            return result;
        }

        if (nonEmpty.Count >= targetTasks || targetTasks == 1)
        {
            result.AddRange(nonEmpty);
            return result;
        }

        var slicesPerGroup = new int[nonEmpty.Count];
        for (int i = 0; i < slicesPerGroup.Length; i++)
        {
            slicesPerGroup[i] = 1;
        }

        int totalSlices = nonEmpty.Count;
        while (totalSlices < targetTasks)
        {
            int bestGroup = -1;
            double bestLoad = 0.0;
            for (int i = 0; i < nonEmpty.Count; i++)
            {
                int nextSliceCount = slicesPerGroup[i] + 1;
                int count = nonEmpty[i].Count;
                if (count < nextSliceCount * minChunk)
                {
                    continue;
                }

                double load = (double)count / slicesPerGroup[i];
                if (load > bestLoad)
                {
                    bestLoad = load;
                    bestGroup = i;
                }
            }

            if (bestGroup < 0)
            {
                break;
            }

            slicesPerGroup[bestGroup]++;
            totalSlices++;
        }

        for (int i = 0; i < nonEmpty.Count; i++)
        {
            var group = nonEmpty[i];
            int slices = slicesPerGroup[i];
            if (slices <= 1)
            {
                result.Add(group);
                continue;
            }

            int baseSize = group.Count / slices;
            int remainder = group.Count % slices;
            int offset = 0;
            for (int s = 0; s < slices; s++)
            {
                int sliceLen = baseSize + (s < remainder ? 1 : 0);
                if (sliceLen <= 0)
                {
                    continue;
                }

                var slice = new List<T>(sliceLen);
                for (int k = 0; k < sliceLen; k++)
                {
                    slice.Add(group[offset + k]);
                }
                result.Add(slice);
                offset += sliceLen;
            }
        }

        return result;
    }

    internal static T[] FlattenBundleWorkGroups<T>(IReadOnlyList<List<T>> bundleGroups)
    {
        if (bundleGroups == null || bundleGroups.Count == 0)
        {
            return Array.Empty<T>();
        }

        int total = 0;
        for (int i = 0; i < bundleGroups.Count; i++)
        {
            if (bundleGroups[i] != null)
            {
                total += bundleGroups[i].Count;
            }
        }

        if (total == 0)
        {
            return Array.Empty<T>();
        }

        var flattened = new T[total];
        int offset = 0;
        for (int i = 0; i < bundleGroups.Count; i++)
        {
            var group = bundleGroups[i];
            if (group == null || group.Count == 0)
            {
                continue;
            }

            group.CopyTo(flattened, offset);
            offset += group.Count;
        }

        return flattened;
    }

    internal static IReadOnlyList<Scene3DShaderViewItem> OrderVisibleShaderItems(
        IReadOnlyList<Scene3DShaderViewItem>? visibleItems)
    {
        if (visibleItems == null || visibleItems.Count == 0)
        {
            return Array.Empty<Scene3DShaderViewItem>();
        }

        if (visibleItems.Count == 1)
        {
            return visibleItems;
        }

        var ordered = new Scene3DShaderViewItem[visibleItems.Count];
        for (int i = 0; i < visibleItems.Count; i++)
        {
            ordered[i] = visibleItems[i];
        }

        Array.Sort(ordered, static (a, b) =>
        {
            int shadowCmp = a.IsShadowOnlyCapture.CompareTo(b.IsShadowOnlyCapture);
            if (shadowCmp != 0)
            {
                return shadowCmp;
            }

            bool aActive = a.Item?.IsActive == true;
            bool bActive = b.Item?.IsActive == true;
            int activeCmp = bActive.CompareTo(aActive);
            if (activeCmp != 0)
            {
                return activeCmp;
            }

            return a.ViewDepth.CompareTo(b.ViewDepth);
        });
        return ordered;
    }

    internal static IReadOnlyList<Scene3DRenderItem> BuildSceneShaderPreparationOrder(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DShaderViewItem> initialView,
        bool includeInactive = true)
    {
        var order = new List<Scene3DRenderItem>(snapshot.Items.Count);
        var prioritized = new HashSet<int>();
        var orderedInitialView = OrderVisibleShaderItems(initialView);

        // 1. Currently visible active items first (on-screen before shadow-only, nearest first).
        for (int i = 0; i < orderedInitialView.Count; i++)
        {
            var item = orderedInitialView[i].Item;
            if (item != null && !item.IsCollider && item.IsActive && prioritized.Add(item.Index))
            {
                order.Add(item);
            }
        }

        // 2. Remaining active items ahead of all inactive items.
        for (int i = 0; i < snapshot.Items.Count; i++)
        {
            var item = snapshot.Items[i];
            if (item != null && !item.IsCollider && item.IsActive && prioritized.Add(item.Index))
            {
                order.Add(item);
            }
        }

        // 3. Inactive items strictly after all active items (visible inactive first, then remaining inactive).
        if (includeInactive)
        {
            for (int i = 0; i < orderedInitialView.Count; i++)
            {
                var item = orderedInitialView[i].Item;
                if (item != null && !item.IsCollider && !item.IsActive && prioritized.Add(item.Index))
                {
                    order.Add(item);
                }
            }

            for (int i = 0; i < snapshot.Items.Count; i++)
            {
                var item = snapshot.Items[i];
                if (item != null && !item.IsCollider && !item.IsActive && prioritized.Add(item.Index))
                {
                    order.Add(item);
                }
            }
        }

        return order;
    }

    internal static Scene3DSourceMeshGroupKey CreateSourceMeshGroupKey(Scene3DUniqueMesh uniqueMesh)
    {
        string raw = uniqueMesh.MeshSourceFileName ?? string.Empty;
        string leaf = string.IsNullOrEmpty(raw) ? string.Empty : Path.GetFileName(raw).ToUpperInvariant();
        return new Scene3DSourceMeshGroupKey(leaf, uniqueMesh.MeshPathId);
    }

    internal static Dictionary<Scene3DSourceMeshGroupKey, int[]> BuildSourceMeshSliceIndex(Scene3DPreviewSnapshot snapshot)
    {
        var grouped = new Dictionary<Scene3DSourceMeshGroupKey, List<int>>();
        var meshes = snapshot.UniqueMeshes;
        for (int i = 0; i < meshes.Count; i++)
        {
            var um = meshes[i];
            if (um == null || um.MeshPathId == 0 || um.TerrainPatch.HasValue)
            {
                continue;
            }
            var key = CreateSourceMeshGroupKey(um);
            if (!grouped.TryGetValue(key, out var list))
            {
                list = new List<int>(2);
                grouped[key] = list;
            }
            list.Add(i);
        }

        var frozen = new Dictionary<Scene3DSourceMeshGroupKey, int[]>(grouped.Count);
        foreach (var kvp in grouped)
        {
            frozen[kvp.Key] = kvp.Value.ToArray();
        }
        return frozen;
    }

    internal static Scene3DShaderMaterialMeshIndex BuildSceneShaderMaterialMeshIndex(
        IReadOnlyList<Scene3DRenderItem> orderedItems,
        int uniqueMeshCount,
        Func<Scene3DRenderItem, (bool HasKey, int MaterialKey)> resolveMaterialKey,
        Scene3DPreviewSnapshot? snapshot = null)
    {
        var activeByMat = new Dictionary<int, HashSet<int>>();
        var allByMat = new Dictionary<int, HashSet<int>>();
        var matsByMesh = new Dictionary<int, HashSet<int>>();
        var activeMeshes = new HashSet<int>();

        for (int i = 0; i < orderedItems.Count; i++)
        {
            var item = orderedItems[i];
            if (item == null || item.IsCollider || (uint)item.MeshIndex >= (uint)uniqueMeshCount)
            {
                continue;
            }

            if (item.IsActive)
            {
                activeMeshes.Add(item.MeshIndex);
            }

            var (hasKey, matKey) = resolveMaterialKey(item);
            if (!hasKey || matKey == 0)
            {
                continue;
            }

            if (!allByMat.TryGetValue(matKey, out var allSet))
            {
                allSet = new HashSet<int>();
                allByMat[matKey] = allSet;
            }
            allSet.Add(item.MeshIndex);

            if (item.IsActive)
            {
                if (!activeByMat.TryGetValue(matKey, out var activeSet))
                {
                    activeSet = new HashSet<int>();
                    activeByMat[matKey] = activeSet;
                }
                activeSet.Add(item.MeshIndex);
            }

            if (!matsByMesh.TryGetValue(item.MeshIndex, out var matSet))
            {
                matSet = new HashSet<int>();
                matsByMesh[item.MeshIndex] = matSet;
            }
            matSet.Add(matKey);
        }

        static Dictionary<int, int[]> FreezeMap(Dictionary<int, HashSet<int>> src)
        {
            var frozen = new Dictionary<int, int[]>(src.Count);
            foreach (var kvp in src)
            {
                var arr = new int[kvp.Value.Count];
                kvp.Value.CopyTo(arr);
                frozen[kvp.Key] = arr;
            }
            return frozen;
        }

        return new Scene3DShaderMaterialMeshIndex(
            FreezeMap(activeByMat),
            FreezeMap(allByMat),
            FreezeMap(matsByMesh),
            activeMeshes,
            snapshot != null ? BuildSourceMeshSliceIndex(snapshot) : null);
    }

    internal static int QueueUrgentFullMeshUpgradesForMaterials(
        IEnumerable<int> materialKeysRequiringFullMesh,
        Scene3DShaderMaterialMeshIndex? materialMeshIndex,
        IReadOnlyDictionary<int, Scene3DShaderMeshTier> meshTiers,
        HashSet<int> urgentFullMeshUpgrades,
        bool includeInactive)
    {
        if (materialMeshIndex == null)
        {
            return 0;
        }

        var lookup = includeInactive
            ? materialMeshIndex.AllMeshesByMaterialKey
            : materialMeshIndex.ActiveMeshesByMaterialKey;
        int added = 0;
        foreach (int matKey in materialKeysRequiringFullMesh)
        {
            if (!lookup.TryGetValue(matKey, out var meshIndices))
            {
                continue;
            }

            for (int i = 0; i < meshIndices.Length; i++)
            {
                int meshIdx = meshIndices[i];
                var tier = meshTiers.GetValueOrDefault(meshIdx, Scene3DShaderMeshTier.None);
                if (tier is Scene3DShaderMeshTier.None or Scene3DShaderMeshTier.FastUploaded)
                {
                    if (urgentFullMeshUpgrades.Add(meshIdx))
                    {
                        added++;
                    }
                }
            }
        }

        return added;
    }

    internal static Scene3DShaderWaveSelectionResult SelectScene3DShaderPrepWave(
        Scene3DPreviewSnapshot snapshot,
        IReadOnlyList<Scene3DRenderItem> orderedItems,
        IReadOnlyList<Scene3DShaderViewItem>? currentVisibleItems,
        int startIndex,
        bool includeInactive,
        bool meshStreamingActive,
        HashSet<int> knownMaterialKeys,
        HashSet<int> readyMaterialKeys,
        HashSet<int> materialsRequiringFullMesh,
        IReadOnlyDictionary<int, Scene3DShaderMeshTier> meshTiers,
        IReadOnlySet<int> urgentFullMeshUpgrades,
        Func<Scene3DRenderItem, (bool HasKey, int MaterialKey, bool IsLightmapped, bool HasDirLightmap, bool HasShadowMask)> resolveMaterialKey,
        Func<int, Scene3DMeshGeometryPayload?> resolveFallbackPayload,
        int effectiveFogMode,
        bool uses2DRenderer,
        int materialWaveLimit = Scene3DShaderPrepWaveLimit,
        int meshWaveLimit = Scene3DShaderMeshWaveLimit,
        CancellationToken prepToken = default,
        Scene3DShaderMaterialMeshIndex? materialMeshIndex = null)
    {
        bool firstPair = knownMaterialKeys.Count == 0 && startIndex == 0 && urgentFullMeshUpgrades.Count == 0;
        int materialLimit = firstPair ? 1 : Math.Max(1, materialWaveLimit);
        int meshLimit = firstPair ? 1 : Math.Max(1, meshWaveLimit);
        int maxMultiSliceGroupsPerWave = Math.Max(1, Math.Min(Scene3DShaderMaxMultiSliceSourceMeshesPerWave, meshLimit));
        int softSliceBudget = Math.Max(meshLimit, Scene3DShaderWaveSoftSliceBudget);

        var waveMaterials = new List<Scene3DShaderMaterialPrepWork>(materialLimit);
        var waveMaterialKeys = new HashSet<int>();
        var waveMeshes = new List<Scene3DShaderMeshPrepWork>(meshLimit);
        var waveMeshIndices = new HashSet<int>();
        var consumedUrgent = new List<int>();
        bool hasMore = false;
        int multiSliceSourceGroupsAdded = 0;

        Dictionary<Scene3DSourceMeshGroupKey, int[]>? slicesBySourceMesh = materialMeshIndex?.SlicesBySourceMesh;
        HashSet<int>? activeMeshSet = materialMeshIndex?.ActiveMeshIndices;

        Dictionary<Scene3DSourceMeshGroupKey, int[]> GetSlicesBySourceMesh() =>
            slicesBySourceMesh ??= BuildSourceMeshSliceIndex(snapshot);

        HashSet<int>? GetActiveMeshSet()
        {
            if (includeInactive)
            {
                return null;
            }
            if (activeMeshSet != null)
            {
                return activeMeshSet;
            }

            activeMeshSet = new HashSet<int>();
            for (int idx = 0; idx < orderedItems.Count; idx++)
            {
                var it = orderedItems[idx];
                if (it != null && !it.IsCollider && it.IsActive && (uint)it.MeshIndex < (uint)snapshot.UniqueMeshes.Count)
                {
                    activeMeshSet.Add(it.MeshIndex);
                }
            }
            return activeMeshSet;
        }

        Scene3DShaderMeshPrepWork BuildMeshWork(int meshIndex, string itemName, bool requiresFull)
        {
            var uniqueMesh = snapshot.UniqueMeshes[meshIndex];
            var fallbackPayload = uniqueMesh.PreparedGeometry ?? resolveFallbackPayload(meshIndex);
            return new Scene3DShaderMeshPrepWork(
                meshIndex,
                itemName,
                uniqueMesh.MeshSourceFileName,
                fallbackPayload,
                RequiresFullAttributes: requiresFull);
        }

        bool IsMeshWaveSaturated() =>
            waveMeshes.Count >= softSliceBudget
            || (waveMeshes.Count >= meshLimit)
            || multiSliceSourceGroupsAdded >= maxMultiSliceGroupsPerWave;

        int TryAddMeshWithAtomicSourceGroup(int meshIndex, string itemName, bool needsFullUpgrade)
        {
            if ((uint)meshIndex >= (uint)snapshot.UniqueMeshes.Count
                || waveMeshIndices.Contains(meshIndex))
            {
                return 0;
            }

            var currentTier = meshTiers.TryGetValue(meshIndex, out var tier)
                ? tier
                : Scene3DShaderMeshTier.None;
            if (!ShouldUpgradeMeshInPrepWave(currentTier, needsFullUpgrade, meshStreamingActive))
            {
                return 0;
            }

            // Always allow forward progress if the wave has zero meshes yet; otherwise respect wave budgets
            // BEFORE accepting a new source mesh so NO source mesh is ever truncated mid-group across waves.
            if (waveMeshes.Count > 0 && IsMeshWaveSaturated())
            {
                return -1;
            }

            waveMeshIndices.Add(meshIndex);
            waveMeshes.Add(BuildMeshWork(meshIndex, itemName, needsFullUpgrade));
            if (urgentFullMeshUpgrades.Contains(meshIndex))
            {
                consumedUrgent.Add(meshIndex);
            }

            if (firstPair)
            {
                return 1;
            }

            // Pull ALL eligible pending sibling slices of the same source (MeshSourceFileName, MeshPathId)
            // atomically into this wave so each static-batched / multi-submesh Unity Mesh decodes EXACTLY ONCE.
            var uniqueMesh = snapshot.UniqueMeshes[meshIndex];
            if (uniqueMesh != null && uniqueMesh.MeshPathId != 0 && !uniqueMesh.TerrainPatch.HasValue)
            {
                var sourceKey = CreateSourceMeshGroupKey(uniqueMesh);
                if (GetSlicesBySourceMesh().TryGetValue(sourceKey, out var siblings) && siblings.Length > 1)
                {
                    multiSliceSourceGroupsAdded++;
                    var eligibleActive = GetActiveMeshSet();
                    for (int s = 0; s < siblings.Length; s++)
                    {
                        int sibIdx = siblings[s];
                        if (waveMeshIndices.Contains(sibIdx))
                        {
                            continue;
                        }
                        if (eligibleActive != null && !eligibleActive.Contains(sibIdx))
                        {
                            continue;
                        }

                        bool sibUrgent = urgentFullMeshUpgrades.Contains(sibIdx);
                        bool sibNeedsFull = sibUrgent;
                        if (!sibNeedsFull && materialMeshIndex != null && materialMeshIndex.MaterialsByMeshIndex.TryGetValue(sibIdx, out var sibMats))
                        {
                            for (int m = 0; m < sibMats.Length; m++)
                            {
                                int mk = sibMats[m];
                                if (readyMaterialKeys.Contains(mk) && materialsRequiringFullMesh.Contains(mk))
                                {
                                    sibNeedsFull = true;
                                    break;
                                }
                            }
                        }

                        var sibTier = meshTiers.TryGetValue(sibIdx, out var st) ? st : Scene3DShaderMeshTier.None;
                        if (!ShouldUpgradeMeshInPrepWave(sibTier, sibNeedsFull, meshStreamingActive))
                        {
                            if (sibUrgent && sibTier is Scene3DShaderMeshTier.FullReady or Scene3DShaderMeshTier.CompactOnly or Scene3DShaderMeshTier.Unsupported)
                            {
                                consumedUrgent.Add(sibIdx);
                            }
                            continue;
                        }

                        waveMeshIndices.Add(sibIdx);
                        var sibUm = snapshot.UniqueMeshes[sibIdx];
                        waveMeshes.Add(BuildMeshWork(sibIdx, sibUm?.Name ?? $"Mesh#{sibIdx}", sibNeedsFull));
                        if (sibUrgent)
                        {
                            consumedUrgent.Add(sibIdx);
                        }
                    }
                }
            }

            return 1;
        }

        int additionalLightCount = CountSceneAdditionalLights(snapshot.SceneLights);
        int reflectionProbeCount = CountEnabledReflectionProbes(snapshot.ReflectionProbes);

        int TryAddMaterial(
            Scene3DRenderItem item,
            bool hasRealMaterialKey,
            int materialKey,
            bool isLightmapped,
            bool hasDirLightmap,
            bool hasShadowMask)
        {
            if (!hasRealMaterialKey
                || knownMaterialKeys.Contains(materialKey)
                || waveMaterialKeys.Contains(materialKey))
            {
                return 0;
            }

            if (waveMaterials.Count < materialLimit)
            {
                waveMaterialKeys.Add(materialKey);
                // Compile shadow-capable variants once so the Shadows checkbox toggles instantaneously
                // via Scene3DShaderRenderOptions.EnableShadows without recompiling shaders.
                var prepareOptions = new Scene3DShaderPrepareOptions(
                    EnableShadows: true,
                    EnableAdditionalLights: true,
                    EnableLightmap: isLightmapped,
                    EnableDirLightmap: hasDirLightmap,
                    EnableShadowmask: hasShadowMask,
                    FogMode: effectiveFogMode)
                {
                    Use2DRenderer = uses2DRenderer,
                    AdditionalLightCount = additionalLightCount,
                    ReflectionProbeCount = reflectionProbeCount
                };
                waveMaterials.Add(new Scene3DShaderMaterialPrepWork(materialKey, item, prepareOptions));
                return 1;
            }

            return -1;
        }

        int TryAddMesh(
            Scene3DRenderItem item,
            bool hasRealMaterialKey,
            int materialKey,
            bool forceFullUpgrade)
        {
            bool needsFullUpgrade = forceFullUpgrade
                || (hasRealMaterialKey && readyMaterialKeys.Contains(materialKey) && materialsRequiringFullMesh.Contains(materialKey));
            return TryAddMeshWithAtomicSourceGroup(item.MeshIndex, item.Name, needsFullUpgrade);
        }

        var orderedVisible = OrderVisibleShaderItems(currentVisibleItems);

        // Priority 0: Immediate full-mesh upgrades queued when a previous wave compiled a material
        // with RequiresFullMeshAttributes (visible meshes first, then remaining urgent meshes).
        if (!firstPair && urgentFullMeshUpgrades.Count > 0)
        {
            for (int i = 0; i < orderedVisible.Count; i++)
            {
                prepToken.ThrowIfCancellationRequested();
                var item = orderedVisible[i].Item;
                if (item == null || item.IsCollider || !urgentFullMeshUpgrades.Contains(item.MeshIndex))
                {
                    continue;
                }

                if ((uint)item.MeshIndex >= (uint)snapshot.UniqueMeshes.Count)
                {
                    consumedUrgent.Add(item.MeshIndex);
                    continue;
                }

                var currentTier = meshTiers.GetValueOrDefault(item.MeshIndex, Scene3DShaderMeshTier.None);
                if (currentTier is Scene3DShaderMeshTier.FullReady or Scene3DShaderMeshTier.CompactOnly or Scene3DShaderMeshTier.Unsupported)
                {
                    consumedUrgent.Add(item.MeshIndex);
                    continue;
                }

                if (TryAddMeshWithAtomicSourceGroup(item.MeshIndex, item.Name, needsFullUpgrade: true) < 0)
                {
                    hasMore = true;
                    break;
                }
            }

            foreach (int meshIdx in urgentFullMeshUpgrades)
            {
                prepToken.ThrowIfCancellationRequested();
                if (waveMeshIndices.Contains(meshIdx))
                {
                    continue;
                }

                if ((uint)meshIdx >= (uint)snapshot.UniqueMeshes.Count)
                {
                    consumedUrgent.Add(meshIdx);
                    continue;
                }

                var currentTier = meshTiers.GetValueOrDefault(meshIdx, Scene3DShaderMeshTier.None);
                if (currentTier is Scene3DShaderMeshTier.FullReady or Scene3DShaderMeshTier.CompactOnly or Scene3DShaderMeshTier.Unsupported)
                {
                    consumedUrgent.Add(meshIdx);
                    continue;
                }

                if (TryAddMeshWithAtomicSourceGroup(meshIdx, $"Mesh#{meshIdx}", needsFullUpgrade: true) < 0)
                {
                    hasMore = true;
                    break;
                }
            }
        }

        // Priority 1: Currently visible items from the live camera frustum (dynamically re-evaluated every wave).
        for (int i = 0; i < orderedVisible.Count; i++)
        {
            prepToken.ThrowIfCancellationRequested();
            var item = orderedVisible[i].Item;
            if (item == null || item.IsCollider)
            {
                continue;
            }

            var (hasKey, matKey, isLm, hasDirLm, hasMask) = resolveMaterialKey(item);
            if (TryAddMaterial(item, hasKey, matKey, isLm, hasDirLm, hasMask) < 0)
            {
                hasMore = true;
            }

            bool initialMesh = firstPair && waveMaterials.Count > 0 && ReferenceEquals(waveMaterials[0].Item, item);
            if (TryAddMesh(item, hasKey, matKey, forceFullUpgrade: initialMesh) < 0)
            {
                hasMore = true;
            }

            if (waveMaterials.Count >= materialLimit && IsMeshWaveSaturated())
            {
                if (i + 1 < orderedVisible.Count || orderedItems.Count > 0)
                {
                    hasMore = true;
                }
                break;
            }
        }

        // Priority 2: Remaining active items (and inactive items ONLY when includeInactive is true).
        int clampedStart = Math.Clamp(startIndex, 0, orderedItems.Count);
        int firstSkippedIndex = -1;
        bool reachedEndOfEligible = false;

        if (!(firstPair && (waveMaterials.Count > 0 || waveMeshes.Count > 0))
            && (waveMaterials.Count < materialLimit || !IsMeshWaveSaturated()))
        {
            int i = clampedStart;
            for (; i < orderedItems.Count; i++)
            {
                prepToken.ThrowIfCancellationRequested();
                var item = orderedItems[i];
                if (item == null || item.IsCollider)
                {
                    continue;
                }

                if (!includeInactive && !item.IsActive)
                {
                    // orderedItems places all active items strictly ahead of all inactive items.
                    reachedEndOfEligible = true;
                    break;
                }

                var (hasKey, matKey, isLm, hasDirLm, hasMask) = resolveMaterialKey(item);
                int matResult = TryAddMaterial(item, hasKey, matKey, isLm, hasDirLm, hasMask);
                if (matResult < 0)
                {
                    if (firstSkippedIndex < 0)
                    {
                        firstSkippedIndex = i;
                    }
                    hasMore = true;
                }

                bool initialMesh = firstPair && waveMaterials.Count > 0 && ReferenceEquals(waveMaterials[0].Item, item);
                int meshResult = TryAddMesh(item, hasKey, matKey, forceFullUpgrade: initialMesh);
                if (meshResult < 0)
                {
                    if (firstSkippedIndex < 0)
                    {
                        firstSkippedIndex = i;
                    }
                    hasMore = true;
                }

                if (waveMaterials.Count >= materialLimit && IsMeshWaveSaturated())
                {
                    if (firstSkippedIndex < 0 && i + 1 < orderedItems.Count)
                    {
                        if (includeInactive || orderedItems[i + 1].IsActive)
                        {
                            firstSkippedIndex = i + 1;
                            hasMore = true;
                        }
                    }
                    break;
                }
            }

            if (i >= orderedItems.Count)
            {
                reachedEndOfEligible = true;
            }
        }
        else if (firstPair)
        {
            firstSkippedIndex = 0;
            hasMore = true;
        }
        else
        {
            // Both limits were saturated by visible items / urgent upgrades; resume orderedItems at clampedStart.
            firstSkippedIndex = clampedStart;
            hasMore = true;
        }

        int nextIndex = firstSkippedIndex >= 0 ? firstSkippedIndex : 0;
        if (reachedEndOfEligible && firstSkippedIndex < 0 && clampedStart > 0)
        {
            // One clean wrap-around verification pass from 0 if we started mid-way through the list.
            hasMore = true;
        }

        return new Scene3DShaderWaveSelectionResult(waveMaterials, waveMeshes, consumedUrgent, nextIndex, hasMore);
    }

    internal static async Task RunScene3DShaderPrepWaveWithGuaranteedCompletionAsync(
        Func<Task> waveWork,
        Action<bool, Exception?> postCompletion)
    {
        bool canceled = false;
        Exception? unhandledError = null;
        try
        {
            await waveWork().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            canceled = true;
        }
        catch (Exception ex)
        {
            unhandledError = ex;
        }
        finally
        {
            postCompletion(canceled, unhandledError);
        }
    }

    private bool HasUnpreparedVisibleItem(Scene3DShaderViewRequest request)
    {
        var items = request.Items;
        int uniqueMeshCount = request.Snapshot.UniqueMeshes.Count;
        bool meshStreamingActive = IsScene3DMeshStreamingActive;
        for (int i = 0; i < items.Count; i++)
        {
            var item = items[i].Item;
            if (item == null || item.IsCollider)
            {
                continue;
            }

            bool hasKey = TryGetScene3DShaderRealMaterialKey(
                item,
                _scene3DShaderLightmaps,
                request.Uses2DRenderer,
                out int matKey,
                out _,
                out _,
                out _);
            if (hasKey && !_scene3DShaderMaterialStates.ContainsKey(matKey))
            {
                return true;
            }

            if ((uint)item.MeshIndex < (uint)uniqueMeshCount)
            {
                var tier = _scene3DShaderMeshTiers.GetValueOrDefault(item.MeshIndex, Scene3DShaderMeshTier.None);
                bool needsFull = hasKey
                    && _scene3DShaderMaterialStates.TryGetValue(matKey, out var st)
                    && st == Scene3DShaderAssetState.Ready
                    && _scene3DShaderMaterialsRequiringFullMesh.Contains(matKey);
                if (ShouldUpgradeMeshInPrepWave(tier, needsFull, meshStreamingActive))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void TryStartNextScene3DShaderPrepWave(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DShaderViewRequest request,
        bool showInactiveObjects,
        int generation,
        CancellationToken prepToken)
    {
        if (_scene3DShaderPrepUses2DRenderer != request.Uses2DRenderer)
        {
            _scene3DShaderPrepUses2DRenderer = request.Uses2DRenderer;
            _scene3DShaderMaterialMeshIndex = null;
            _scene3DShaderNextPrepItem = 0;
        }
        if (_scene3DShaderPrepShowInactive != showInactiveObjects)
        {
            bool enabledInactive = showInactiveObjects && _scene3DShaderPrepShowInactive != true;
            _scene3DShaderPrepShowInactive = showInactiveObjects;
            if (enabledInactive)
            {
                _scene3DShaderNextPrepItem = 0;
                if (_scene3DShaderDeferredInactiveLightmaps is { Count: > 0 } deferredLms)
                {
                    StartDeferredScene3DShaderLightmapsAsync(worker, session, deferredLms, generation, prepToken);
                }
            }
        }
        _scene3DShaderHasMoreToPrepare = false;
        if (_scene3DShaderPreparationOrder == null || request.Snapshot.Items.Count == 0)
        {
            return;
        }

        var knownMaterialKeys = new HashSet<int>(_scene3DShaderMaterialStates.Keys);
        var readyMaterialKeys = new HashSet<int>();
        foreach (var kvp in _scene3DShaderMaterialStates)
        {
            if (kvp.Value == Scene3DShaderAssetState.Ready)
            {
                readyMaterialKeys.Add(kvp.Key);
            }
        }
        var materialsRequiringFullMesh = new HashSet<int>(_scene3DShaderMaterialsRequiringFullMesh);
        var meshTiersSnapshot = new Dictionary<int, Scene3DShaderMeshTier>(_scene3DShaderMeshTiers);
        var urgentUpgradesSnapshot = new HashSet<int>(_scene3DShaderUrgentFullMeshUpgrades);
        var currentVisibleSnapshot = request.Items.Count > 0 ? request.Items.ToArray() : Array.Empty<Scene3DShaderViewItem>();
        var existingMatMeshIndex = _scene3DShaderMaterialMeshIndex;

        int effectiveFogMode = request.Snapshot.Environment is { FogEnabled: true, FogMode: > 0 }
            ? request.Snapshot.Environment.FogMode
            : 0;

        _scene3DShaderPreparing = true;
        UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: false);
        _ = RunScene3DShaderPrepWaveAsync(
            worker,
            session,
            request.Snapshot,
            _scene3DShaderPreparationOrder,
            currentVisibleSnapshot,
            existingMatMeshIndex,
            _scene3DShaderNextPrepItem,
            showInactiveObjects,
            knownMaterialKeys,
            readyMaterialKeys,
            materialsRequiringFullMesh,
            meshTiersSnapshot,
            urgentUpgradesSnapshot,
            _scene3DShaderLightmaps,
            request.Uses2DRenderer,
            effectiveFogMode,
            generation,
            prepToken);
    }

    private bool ApplyScene3DShaderMaterialOutcomesOnUiThread(
        IReadOnlyList<Scene3DShaderMaterialPrepOutcome> outcomes,
        List<int>? newlyRequiringFullMesh)
    {
        if (outcomes.Count == 0)
        {
            return false;
        }

        bool needsRedraw = false;
        bool stateChanged = false;
        for (int i = 0; i < outcomes.Count; i++)
        {
            var outcome = outcomes[i];
            if (outcome.MaterialKey == 0)
            {
                continue;
            }

            _scene3DShaderMaterialStates[outcome.MaterialKey] = outcome.State;
            stateChanged = true;
            if (outcome.State == Scene3DShaderAssetState.Ready)
            {
                needsRedraw = true;
                if (outcome.IsAnimated)
                {
                    _scene3DShaderAnimatedMaterials.Add(outcome.MaterialKey);
                }
                else
                {
                    _scene3DShaderAnimatedMaterials.Remove(outcome.MaterialKey);
                }

                if (outcome.RequiresFullMeshAttributes)
                {
                    _scene3DShaderMaterialsRequiringFullMesh.Add(outcome.MaterialKey);
                    newlyRequiringFullMesh?.Add(outcome.MaterialKey);
                }
                else
                {
                    _scene3DShaderMaterialsRequiringFullMesh.Remove(outcome.MaterialKey);
                }
            }
            else
            {
                needsRedraw |= outcome.State == Scene3DShaderAssetState.InvalidTexture;
                _scene3DShaderAnimatedMaterials.Remove(outcome.MaterialKey);
                _scene3DShaderMaterialsRequiringFullMesh.Remove(outcome.MaterialKey);
            }
        }

        if (stateChanged)
        {
            _scene3DShaderDrawStateDirty = true;
        }

        if (needsRedraw)
        {
            _scene3DShaderAssetsChanged = true;
        }

        return needsRedraw;
    }

    private async Task RunScene3DShaderPrepWaveAsync(
        Scene3DShaderViewWorker worker,
        Scene3DShaderAssetSession session,
        Scene3DPreviewSnapshot snapshot,
        Lazy<IReadOnlyList<Scene3DRenderItem>> preparationOrder,
        IReadOnlyList<Scene3DShaderViewItem> currentVisibleItems,
        Scene3DShaderMaterialMeshIndex? existingMaterialMeshIndex,
        int startIndex,
        bool showInactiveObjects,
        HashSet<int> knownMaterialKeys,
        HashSet<int> readyMaterialKeys,
        HashSet<int> materialsRequiringFullMesh,
        Dictionary<int, Scene3DShaderMeshTier> meshTiersSnapshot,
        HashSet<int> urgentFullMeshUpgrades,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        int effectiveFogMode,
        int generation,
        CancellationToken prepToken)
    {
        var waveMaterialOutcomes = new ConcurrentBag<Scene3DShaderMaterialPrepOutcome>();
        var waveMeshOutcomes = new ConcurrentBag<(int MeshIndex, Scene3DShaderMeshTier Tier)>();
        var waveOccluders = new ConcurrentBag<(int MeshIndex, Scene3DOccluderMesh Occluder)>();
        var unavailableMeshes = new ConcurrentBag<int>();
        List<int>? consumedUrgentUpgrades = null;
        Scene3DShaderMaterialMeshIndex? builtMaterialMeshIndex = existingMaterialMeshIndex;
        int hasMoreAfterWave = 0;
        int nextIndex = startIndex;
        string? fatalDeviceError = null;

        await RunScene3DShaderPrepWaveWithGuaranteedCompletionAsync(
            waveWork: () => Task.Run(async () =>
            {
                prepToken.ThrowIfCancellationRequested();

                var items = preparationOrder.Value;
                if (builtMaterialMeshIndex == null)
                {
                    builtMaterialMeshIndex = BuildSceneShaderMaterialMeshIndex(
                        items,
                        snapshot.UniqueMeshes.Count,
                        item =>
                        {
                            bool ok = TryGetScene3DShaderRealMaterialKey(
                                item,
                                declaredLightmaps,
                                uses2DRenderer,
                                out int key,
                                out _,
                                out _,
                                out _);
                            return (ok, key);
                        },
                        snapshot);
                }

                bool meshStreamingActive = IsScene3DMeshStreamingActive;
                var selection = SelectScene3DShaderPrepWave(
                    snapshot,
                    items,
                    currentVisibleItems,
                    startIndex,
                    includeInactive: showInactiveObjects,
                    meshStreamingActive,
                    knownMaterialKeys,
                    readyMaterialKeys,
                    materialsRequiringFullMesh,
                    meshTiersSnapshot,
                    urgentFullMeshUpgrades,
                    item =>
                    {
                        bool ok = TryGetScene3DShaderRealMaterialKey(
                            item,
                            declaredLightmaps,
                            uses2DRenderer,
                            out int key,
                            out bool isLm,
                            out bool hasDir,
                            out bool hasMask);
                        return (ok, key, isLm, hasDir, hasMask);
                    },
                    meshIndex => TryGetPendingFastMesh(snapshot, meshIndex, out var cachedFast) ? cachedFast : null,
                    effectiveFogMode,
                    uses2DRenderer,
                    prepToken: prepToken,
                    materialMeshIndex: builtMaterialMeshIndex);

                nextIndex = selection.NextIndex;
                consumedUrgentUpgrades = selection.ConsumedUrgentMeshUpgrades;
                if (selection.HasMore)
                {
                    Volatile.Write(ref hasMoreAfterWave, 1);
                }

                var waveMaterials = selection.WaveMaterials;
                var waveMeshes = selection.WaveMeshes;
                if (waveMaterials.Count == 0 && waveMeshes.Count == 0)
                {
                    return;
                }

                int prepConcurrency = ResolveScene3DShaderPrepConcurrency(IsScene3DAssetStreamingActive, Environment.ProcessorCount);
                var cache = ShaderPreviewSceneCache.Shared.CreateScopedView(worker.TryGetUploadedTextureStub);

                // Group materials by (bundle, shader) so adjacent items share both open bundles and
                // ShaderPreviewSceneCache's reader LRU while workers dynamically steal across the array.
                var orderedMaterials = waveMaterials.Count > 0
                    ? FlattenBundleWorkGroups(Scene3DShaderAssetSession.GroupWorkByBundle(
                        waveMaterials,
                        work => $"{ResolveMaterialWaveBundleKey(session, work.Item)}|{work.Item.ShaderName ?? string.Empty}"))
                    : Array.Empty<Scene3DShaderMaterialPrepWork>();
                var orderedMeshes = waveMeshes.Count > 0
                    ? FlattenBundleWorkGroups(Scene3DShaderAssetSession.GroupWorkByBundle(
                        waveMeshes,
                        work => ResolveMeshWaveBundleKey(session, work.MeshSourceFileName)))
                    : Array.Empty<Scene3DShaderMeshPrepWork>();

                var uploadTasksLock = new object();
                var uploadTasks = new List<Task>();
                var matBatchLock = new object();
                var pendingMaterialUploads = new List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)>(Scene3DShaderMaterialUploadBatchSize);
                var meshBatchLock = new object();
                var pendingMeshUploads = new List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)>(Scene3DShaderMeshUploadBatchSize);
                using var materialUploadBackpressure = new SemaphoreSlim(
                    Scene3DShaderMaxInFlightMaterialBatches,
                    Scene3DShaderMaxInFlightMaterialBatches);

                Task EnqueueMaterialBatchAsync(List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> batch)
                {
                    int permitReleased = 0;
                    void ReleasePermitOnce(bool clearBatch)
                    {
                        if (Interlocked.Exchange(ref permitReleased, 1) == 0)
                        {
                            if (clearBatch)
                            {
                                batch.Clear();
                            }

                            try
                            {
                                materialUploadBackpressure.Release();
                            }
                            catch (ObjectDisposedException)
                            {
                            }
                        }
                    }

                    Task uploadTask;
                    try
                    {
                        uploadTask = worker.EnqueueUploadAsync(renderer =>
                        {
                            try
                            {
                                for (int b = 0; b < batch.Count; b++)
                                {
                                    prepToken.ThrowIfCancellationRequested();
                                    if (Volatile.Read(ref fatalDeviceError) != null)
                                    {
                                        return;
                                    }

                                    var (work, prepared) = batch[b];
                                    try
                                    {
                                        renderer.AddMaterial(work.MaterialKey, prepared.Scene);
                                        waveMaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(
                                            work.MaterialKey,
                                            Scene3DShaderAssetState.Ready,
                                            prepared.IsAnimated,
                                            prepared.RequiresFullMeshAttributes));
                                        if (prepared.RequiresFullMeshAttributes)
                                        {
                                            Volatile.Write(ref hasMoreAfterWave, 1);
                                        }
                                    }
                                    catch (OperationCanceledException)
                                    {
                                        throw;
                                    }
                                    catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                                    {
                                        Volatile.Write(ref fatalDeviceError, ex.Message);
                                        waveMaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                                        return;
                                    }
                                    catch (Exception ex)
                                    {
                                        LogScene3DShaderWarningOnce(
                                            $"mat:{work.MaterialKey}",
                                            ex.Message,
                                            $"Real shader unavailable for material '{work.Item.MaterialName}': {ex.Message}");
                                        var state = ex is Scene3DMaterialTextureException
                                            ? Scene3DShaderAssetState.InvalidTexture
                                            : Scene3DShaderAssetState.Unsupported;
                                        waveMaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, state, false));
                                    }
                                }
                            }
                            finally
                            {
                                batch.Clear();
                                ReleasePermitOnce(clearBatch: false);
                            }
                        }, prepToken);
                    }
                    catch
                    {
                        ReleasePermitOnce(clearBatch: true);
                        throw;
                    }

                    if (uploadTask.IsCompleted)
                    {
                        ReleasePermitOnce(clearBatch: true);
                    }
                    else
                    {
                        _ = uploadTask.ContinueWith(
                            static (_, state) => ((Action<bool>)state!)(true),
                            (Action<bool>)ReleasePermitOnce,
                            CancellationToken.None,
                            TaskContinuationOptions.ExecuteSynchronously,
                            TaskScheduler.Default);
                    }

                    return uploadTask;
                }

                bool retainCpuOccluders = GLPreviewControl?.ShouldRetainCpuOccluderMeshes() ?? false;

                Task EnqueueMeshBatchAsync(List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)> batch)
                {
                    return worker.EnqueueUploadAsync(renderer =>
                    {
                        try
                        {
                            for (int b = 0; b < batch.Count; b++)
                            {
                                prepToken.ThrowIfCancellationRequested();
                                if (Volatile.Read(ref fatalDeviceError) != null)
                                {
                                    return;
                                }

                                var (work, preparedMesh) = batch[b];
                                try
                                {
                                    UploadPreparedScene3DShaderMesh(renderer, work.MeshIndex, preparedMesh);
                                    if (retainCpuOccluders && preparedMesh.Occluder is { IsValid: true } occluder)
                                    {
                                        waveOccluders.Add((work.MeshIndex, occluder));
                                    }
                                    var tier = preparedMesh.HasFullVertexData
                                        ? Scene3DShaderMeshTier.FullReady
                                        : Scene3DShaderMeshTier.CompactOnly;
                                    waveMeshOutcomes.Add((work.MeshIndex, tier));
                                    RemovePendingFastMesh(snapshot, work.MeshIndex);
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                                {
                                    Volatile.Write(ref fatalDeviceError, ex.Message);
                                    unavailableMeshes.Add(work.MeshIndex);
                                    return;
                                }
                                catch (Exception ex)
                                {
                                    LogScene3DShaderWarningOnce(
                                        $"mesh:{work.MeshIndex}",
                                        ex.Message,
                                        $"Real shader mesh unavailable for '{work.ItemName}': {ex.Message}");
                                    unavailableMeshes.Add(work.MeshIndex);
                                }
                            }
                        }
                        finally
                        {
                            // Release transient PrepackedSplit arrays immediately once GPU upload finishes.
                            batch.Clear();
                        }
                    }, prepToken);
                }

                Task EnqueueSharedMeshGroupAsync(PreparedSharedScene3DShaderMeshGroup sharedGroup)
                {
                    return worker.EnqueueUploadAsync(renderer =>
                    {
                        try
                        {
                            prepToken.ThrowIfCancellationRequested();
                            if (Volatile.Read(ref fatalDeviceError) != null)
                            {
                                return;
                            }

                            var slices = sharedGroup.Slices;
                            try
                            {
                                renderer.AddSharedVertexMeshSlices(
                                    sharedGroup.Stream0Span,
                                    sharedGroup.Stream1Span,
                                    sharedGroup.Stream2Span,
                                    sharedGroup.CombinedIndicesSpan,
                                    slices);
                                for (int s = 0; s < slices.Length; s++)
                                {
                                    int meshIdx = slices[s].MeshKey;
                                    waveMeshOutcomes.Add((meshIdx, Scene3DShaderMeshTier.FullReady));
                                    RemovePendingFastMesh(snapshot, meshIdx);
                                }
                            }
                            catch (OperationCanceledException)
                            {
                                throw;
                            }
                            catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                            {
                                Volatile.Write(ref fatalDeviceError, ex.Message);
                                for (int s = 0; s < slices.Length; s++)
                                {
                                    unavailableMeshes.Add(slices[s].MeshKey);
                                }
                            }
                            catch (Exception ex)
                            {
                                LogScene3DShaderWarningOnce(
                                    $"mesh-shared:{slices[0].MeshKey}",
                                    ex.Message,
                                    $"Shared static-batch shader mesh upload unavailable: {ex.Message}");
                                for (int s = 0; s < slices.Length; s++)
                                {
                                    unavailableMeshes.Add(slices[s].MeshKey);
                                }
                            }
                        }
                        finally
                        {
                            sharedGroup.Dispose();
                        }
                    }, prepToken);
                }

                void RegisterUploadTask(Task uploadTask)
                {
                    lock (uploadTasksLock)
                    {
                        uploadTasks.Add(uploadTask);
                    }
                }

                void FlushMaterialBatchWithBackpressure(
                    List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)> batch)
                {
                    if (Volatile.Read(ref fatalDeviceError) != null)
                    {
                        batch.Clear();
                        return;
                    }

                    try
                    {
                        materialUploadBackpressure.Wait(prepToken);
                    }
                    catch
                    {
                        batch.Clear();
                        throw;
                    }

                    if (Volatile.Read(ref fatalDeviceError) != null)
                    {
                        batch.Clear();
                        try
                        {
                            materialUploadBackpressure.Release();
                        }
                        catch (ObjectDisposedException)
                        {
                        }
                        return;
                    }

                    RegisterUploadTask(EnqueueMaterialBatchAsync(batch));
                }

                void StagePreparedMaterial(Scene3DShaderMaterialPrepWork work, PreparedScene3DShaderMaterial prepared)
                {
                    List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)>? toFlush = null;
                    lock (matBatchLock)
                    {
                        pendingMaterialUploads.Add((work, prepared));
                        if (pendingMaterialUploads.Count >= Scene3DShaderMaterialUploadBatchSize)
                        {
                            toFlush = new List<(Scene3DShaderMaterialPrepWork, PreparedScene3DShaderMaterial)>(pendingMaterialUploads);
                            pendingMaterialUploads.Clear();
                        }
                    }

                    if (toFlush != null)
                    {
                        FlushMaterialBatchWithBackpressure(toFlush);
                    }
                }

                void StagePreparedMesh(Scene3DShaderMeshPrepWork work, PreparedScene3DShaderMesh preparedMesh)
                {
                    List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)>? toFlush = null;
                    lock (meshBatchLock)
                    {
                        pendingMeshUploads.Add((work, preparedMesh));
                        if (pendingMeshUploads.Count >= Scene3DShaderMeshUploadBatchSize)
                        {
                            toFlush = new List<(Scene3DShaderMeshPrepWork, PreparedScene3DShaderMesh)>(pendingMeshUploads);
                            pendingMeshUploads.Clear();
                        }
                    }

                    if (toFlush != null)
                    {
                        RegisterUploadTask(EnqueueMeshBatchAsync(toFlush));
                    }
                }

                var meshWorkByIndex = new Dictionary<int, Scene3DShaderMeshPrepWork>(orderedMeshes.Length);
                var meshBatchRequests = new List<(int MeshIndex, Scene3DMeshGeometryPayload? FallbackPayload)>(orderedMeshes.Length);
                for (int i = 0; i < orderedMeshes.Length; i++)
                {
                    var work = orderedMeshes[i];
                    if (!work.RequiresFullAttributes && _scene3DShaderFastUploadedMeshIndices.ContainsKey(work.MeshIndex))
                    {
                        // Fast mesh stream already uploaded this mesh while material shaders were compiling.
                        continue;
                    }

                    if (meshWorkByIndex.TryAdd(work.MeshIndex, work))
                    {
                        meshBatchRequests.Add((work.MeshIndex, work.FallbackPayload));
                    }
                }

                bool hasMaterials = orderedMaterials.Length > 0;
                bool hasMeshes = meshBatchRequests.Count > 0;
                int matConcurrency = hasMaterials
                    ? (hasMeshes ? Math.Max(1, prepConcurrency / 2) : prepConcurrency)
                    : 0;
                int meshConcurrency = hasMeshes
                    ? (hasMaterials ? Math.Max(1, prepConcurrency - matConcurrency) : prepConcurrency)
                    : 0;

                var stageTasks = new List<Task>(2);

                if (hasMaterials)
                {
                    var batchRequests = new Scene3DShaderMaterialBatchRequest[orderedMaterials.Length];
                    for (int mIdx = 0; mIdx < orderedMaterials.Length; mIdx++)
                    {
                        var work = orderedMaterials[mIdx];
                        batchRequests[mIdx] = new Scene3DShaderMaterialBatchRequest(mIdx, work.Item, work.PrepareOptions);
                    }

                    stageTasks.Add(Task.Run(() =>
                    {
                        session.TryPrepareMaterialBatch(
                            snapshot,
                            batchRequests,
                            cache,
                            onMaterialCompleted: (reqIdx, prepared, error) =>
                            {
                                var work = orderedMaterials[reqIdx];
                                if (error != null)
                                {
                                    if (IsFatalShaderDeviceException(error))
                                    {
                                        Volatile.Write(ref fatalDeviceError, error.Message);
                                        waveMaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                                        return;
                                    }

                                    LogScene3DShaderWarningOnce(
                                        $"mat:{work.MaterialKey}",
                                        error.Message,
                                        $"Real shader unavailable for material '{work.Item.MaterialName}': {error.Message}");
                                    var state = error is Scene3DMaterialTextureException
                                        ? Scene3DShaderAssetState.InvalidTexture
                                        : Scene3DShaderAssetState.Unsupported;
                                    waveMaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, state, false));
                                    return;
                                }

                                if (prepared == null)
                                {
                                    waveMaterialOutcomes.Add(new Scene3DShaderMaterialPrepOutcome(work.MaterialKey, Scene3DShaderAssetState.Unsupported, false, false));
                                    return;
                                }

                                StagePreparedMaterial(work, prepared);
                            },
                            cancellationToken: prepToken,
                            maxDegreeOfParallelism: matConcurrency,
                            shouldStop: () => Volatile.Read(ref fatalDeviceError) != null);
                    }, prepToken));
                }

                if (hasMeshes)
                {
                    stageTasks.Add(Task.Run(() =>
                    {
                        using var terrainCacheScope = session.BeginTerrainDataCacheScope();
                        var stagedMeshIndices = new ConcurrentDictionary<int, byte>();
                        try
                        {
                            _ = session.PrepareSplitMeshesBatch(
                                snapshot,
                                meshBatchRequests,
                                prepToken,
                                maxDegreeOfParallelism: meshConcurrency,
                                onMeshPrepared: (meshIndex, preparedMesh) =>
                                {
                                    if (Volatile.Read(ref fatalDeviceError) != null)
                                    {
                                        return;
                                    }

                                    if (stagedMeshIndices.TryAdd(meshIndex, 0)
                                        && meshWorkByIndex.TryGetValue(meshIndex, out var work))
                                    {
                                        StagePreparedMesh(work, preparedMesh);
                                    }
                                },
                                onSharedGroupPrepared: sharedGroup =>
                                {
                                    if (Volatile.Read(ref fatalDeviceError) != null)
                                    {
                                        sharedGroup.Dispose();
                                        return;
                                    }

                                    for (int s = 0; s < sharedGroup.Slices.Length; s++)
                                    {
                                        stagedMeshIndices.TryAdd(sharedGroup.Slices[s].MeshKey, 0);
                                    }
                                    RegisterUploadTask(EnqueueSharedMeshGroupAsync(sharedGroup));
                                },
                                retainResultMap: false);

                            if (Volatile.Read(ref fatalDeviceError) == null)
                            {
                                for (int i = 0; i < meshBatchRequests.Count; i++)
                                {
                                    int meshIndex = meshBatchRequests[i].MeshIndex;
                                    if (!stagedMeshIndices.ContainsKey(meshIndex))
                                    {
                                        unavailableMeshes.Add(meshIndex);
                                    }
                                }
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                        {
                            Volatile.Write(ref fatalDeviceError, ex.Message);
                            for (int i = 0; i < meshBatchRequests.Count; i++)
                            {
                                int meshIndex = meshBatchRequests[i].MeshIndex;
                                if (!stagedMeshIndices.ContainsKey(meshIndex))
                                {
                                    unavailableMeshes.Add(meshIndex);
                                }
                            }
                        }
                        catch (Exception batchEx)
                        {
                            LogScene3DShaderWarningOnce(
                                "mesh-batch-fallback",
                                batchEx.Message,
                                $"Split mesh batch prep fell back to per-mesh recovery: {batchEx.Message}");
                            // Isolate individual faulty meshes/terrains without dropping healthy meshes in the wave.
                            for (int i = 0; i < meshBatchRequests.Count; i++)
                            {
                                prepToken.ThrowIfCancellationRequested();
                                if (Volatile.Read(ref fatalDeviceError) != null)
                                {
                                    return;
                                }

                                var req = meshBatchRequests[i];
                                if (stagedMeshIndices.ContainsKey(req.MeshIndex))
                                {
                                    continue;
                                }

                                var work = meshWorkByIndex[req.MeshIndex];
                                try
                                {
                                    var preparedMesh = session.TryPrepareSplitMesh(snapshot, req.MeshIndex, req.FallbackPayload, prepToken);
                                    if (preparedMesh == null)
                                    {
                                        unavailableMeshes.Add(req.MeshIndex);
                                        continue;
                                    }

                                    if (stagedMeshIndices.TryAdd(req.MeshIndex, 0))
                                    {
                                        StagePreparedMesh(work, preparedMesh);
                                    }
                                }
                                catch (OperationCanceledException)
                                {
                                    throw;
                                }
                                catch (Exception ex) when (IsFatalShaderDeviceException(ex))
                                {
                                    Volatile.Write(ref fatalDeviceError, ex.Message);
                                    unavailableMeshes.Add(req.MeshIndex);
                                    return;
                                }
                                catch (Exception ex)
                                {
                                    LogScene3DShaderWarningOnce(
                                        $"mesh:{req.MeshIndex}",
                                        ex.Message,
                                        $"Real shader mesh unavailable for '{work.ItemName}': {ex.Message}");
                                    unavailableMeshes.Add(req.MeshIndex);
                                }
                            }
                        }
                    }, prepToken));
                }

                if (stageTasks.Count > 0)
                {
                    await Task.WhenAll(stageTasks).ConfigureAwait(false);
                }

                if (Volatile.Read(ref fatalDeviceError) == null)
                {
                    List<(Scene3DShaderMaterialPrepWork Work, PreparedScene3DShaderMaterial Prepared)>? finalMatBatch = null;
                    lock (matBatchLock)
                    {
                        if (pendingMaterialUploads.Count > 0)
                        {
                            finalMatBatch = new List<(Scene3DShaderMaterialPrepWork, PreparedScene3DShaderMaterial)>(pendingMaterialUploads);
                            pendingMaterialUploads.Clear();
                        }
                    }
                    if (finalMatBatch != null)
                    {
                        FlushMaterialBatchWithBackpressure(finalMatBatch);
                    }

                    List<(Scene3DShaderMeshPrepWork Work, PreparedScene3DShaderMesh Prepared)>? finalMeshBatch = null;
                    lock (meshBatchLock)
                    {
                        if (pendingMeshUploads.Count > 0)
                        {
                            finalMeshBatch = new List<(Scene3DShaderMeshPrepWork, PreparedScene3DShaderMesh)>(pendingMeshUploads);
                            pendingMeshUploads.Clear();
                        }
                    }
                    if (finalMeshBatch != null)
                    {
                        RegisterUploadTask(EnqueueMeshBatchAsync(finalMeshBatch));
                    }
                }
                else
                {
                    lock (matBatchLock)
                    {
                        pendingMaterialUploads.Clear();
                    }
                    lock (meshBatchLock)
                    {
                        pendingMeshUploads.Clear();
                    }
                }

                Task[] uploadsToAwait;
                lock (uploadTasksLock)
                {
                    uploadsToAwait = uploadTasks.Count > 0 ? uploadTasks.ToArray() : Array.Empty<Task>();
                }
                if (uploadsToAwait.Length > 0)
                {
                    await Task.WhenAll(uploadsToAwait).ConfigureAwait(false);
                }

                session.TrimToCapacity();
                TryReclaimStreamingWaveLohGarbage(ref _scene3DShaderLastWaveLohTrimAllocatedBytes);
            }, prepToken),
            postCompletion: (wasCanceled, unhandledError) =>
            {
                if (unhandledError != null)
                {
                    if (IsFatalShaderDeviceException(unhandledError))
                    {
                        Volatile.Write(ref fatalDeviceError, unhandledError.Message);
                    }
                    else
                    {
                        LogScene3DShaderWarningOnce(
                            "prep-wave",
                            unhandledError.Message,
                            $"Real shader wave preparation encountered an error: {unhandledError.Message}");
                    }
                }

                string? capturedFatal = Volatile.Read(ref fatalDeviceError);
                bool capturedHasMore = Volatile.Read(ref hasMoreAfterWave) != 0;
                var capturedMaterialOutcomes = waveMaterialOutcomes.ToArray();
                var capturedMeshOutcomes = waveMeshOutcomes.ToArray();
                var capturedOccluders = waveOccluders.ToArray();
                var capturedUnavailable = unavailableMeshes.ToArray();
                var capturedConsumedUrgent = consumedUrgentUpgrades;
                var capturedMatMeshIndex = builtMaterialMeshIndex;
                int capturedNextIndex = nextIndex;

                Dispatcher.UIThread.Post(() =>
                {
                    if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                    {
                        return;
                    }

                    // Guaranteed wave-state reset at Normal priority so streaming never stalls or starves.
                    _scene3DShaderPreparing = false;

                    if (wasCanceled)
                    {
                        if (!prepToken.IsCancellationRequested
                            && (_scene3DShaderHasMoreToPrepare || _scene3DShaderUrgentFullMeshUpgrades.Count > 0))
                        {
                            TickScene3DShaderView();
                        }
                        return;
                    }

                    if (capturedMatMeshIndex != null
                        && ReferenceEquals(_scene3DShaderLightmaps, declaredLightmaps)
                        && _scene3DShaderPrepUses2DRenderer == uses2DRenderer)
                    {
                        _scene3DShaderMaterialMeshIndex = capturedMatMeshIndex;
                    }

                    if (capturedFatal != null)
                    {
                        HandleFatalScene3DShaderDeviceFailure(generation, capturedFatal);
                        return;
                    }

                    // Batch all occluder updates and InvalidateSceneOcclusionCuller() once per wave.
                    if (capturedOccluders.Length > 0)
                    {
                        _scene3DShaderPendingOccluderDirtyFromWave = true;
                        GLPreviewControl?.SetSceneShaderOccluders(snapshot, capturedOccluders);
                    }

                    // Apply mesh upgrades BEFORE checking material full-mesh requirements so meshes
                    // prepared in the same wave are already recognized as FullReady.
                    if (capturedMeshOutcomes.Length > 0)
                    {
                        for (int i = 0; i < capturedMeshOutcomes.Length; i++)
                        {
                            var (meshIndex, tier) = capturedMeshOutcomes[i];
                            _scene3DShaderMeshTiers[meshIndex] = tier;
                        }
                        _scene3DShaderDrawStateDirty = true;
                        _scene3DShaderAssetsChanged = true;
                    }

                    if (capturedUnavailable.Length > 0)
                    {
                        for (int i = 0; i < capturedUnavailable.Length; i++)
                        {
                            int meshIndex = capturedUnavailable[i];
                            _scene3DShaderMeshTiers[meshIndex] = _scene3DShaderMeshTiers.GetValueOrDefault(meshIndex) == Scene3DShaderMeshTier.FastUploaded
                                ? Scene3DShaderMeshTier.CompactOnly : Scene3DShaderMeshTier.Unsupported;
                        }
                        _scene3DShaderDrawStateDirty = true;
                        _scene3DShaderAssetsChanged = true;
                    }

                    if (capturedConsumedUrgent != null)
                    {
                        for (int i = 0; i < capturedConsumedUrgent.Count; i++)
                        {
                            _scene3DShaderUrgentFullMeshUpgrades.Remove(capturedConsumedUrgent[i]);
                        }
                    }

                    List<int>? newlyRequiringFullMesh = capturedMaterialOutcomes.Length > 0
                        ? new List<int>()
                        : null;
                    ApplyScene3DShaderMaterialOutcomesOnUiThread(capturedMaterialOutcomes, newlyRequiringFullMesh);

                    // Immediately queue full-mesh upgrades for any active (or visible) meshes using materials
                    // that just declared RequiresFullMeshAttributes so they upgrade on the very next wave.
                    if (newlyRequiringFullMesh is { Count: > 0 })
                    {
                        int queued = QueueUrgentFullMeshUpgradesForMaterials(
                            newlyRequiringFullMesh,
                            _scene3DShaderMaterialMeshIndex ?? capturedMatMeshIndex,
                            _scene3DShaderMeshTiers,
                            _scene3DShaderUrgentFullMeshUpgrades,
                            includeInactive: ViewModel.Scene3DPreview.ShowInactiveObjects);
                        if (queued > 0)
                        {
                            capturedHasMore = true;
                        }
                    }

                    // A mesh stream can finish during this batch and request a rescan from the beginning.
                    if (!_scene3DShaderHasMoreToPrepare)
                    {
                        _scene3DShaderNextPrepItem = capturedNextIndex;
                    }
                    _scene3DShaderHasMoreToPrepare |= capturedHasMore || _scene3DShaderUrgentFullMeshUpgrades.Count > 0;

                    UpdateScene3DShaderStatus(_scene3DShaderLastRenderedCount, force: true);

                    if (_scene3DShaderAssetsChanged || _scene3DShaderHasMoreToPrepare)
                    {
                        TickScene3DShaderView();
                    }

                    TryReleaseIdleShaderSessionHeadersOnUiThread(generation);
                }, Scene3DShaderWaveCompletionPriority);
            }).ConfigureAwait(false);
    }

    private static string ResolveMaterialWaveBundleKey(Scene3DShaderAssetSession session, Scene3DRenderItem item)
    {
        string? primary = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        if (string.IsNullOrWhiteSpace(primary))
        {
            return string.Empty;
        }

        return session.ResolveDiskPathCached(primary) ?? primary;
    }

    private static string ResolveMeshWaveBundleKey(Scene3DShaderAssetSession session, string? meshSourceFileName)
    {
        if (string.IsNullOrWhiteSpace(meshSourceFileName))
        {
            return string.Empty;
        }

        return session.ResolveDiskPathCached(meshSourceFileName) ?? meshSourceFileName;
    }

    private bool IsDynamicMeshUploadCurrent(int meshKey, long expectedSeq) =>
        _scene3DShaderLatestDynamicMeshSeq.TryGetValue(meshKey, out long latest) && latest == expectedSeq;

    private void SyncDynamicScene3DShaderMeshes(
        Scene3DShaderViewWorker worker,
        Scene3DShaderViewRequest request,
        int generation,
        CancellationToken prepToken)
    {
        var sessionMeshUpdates = CollectSessionMeshUpdates(request.SessionMeshOverrides, out var removedSessionMeshIndices);
        var animatedMeshUpdates = CollectAnimatedMeshUpdates(request.AnimatedMeshes, out var removedAnimatedItemIndices);

        if (removedSessionMeshIndices.Count > 0 || removedAnimatedItemIndices.Count > 0)
        {
            var removals = new List<(int MeshKey, long Seq)>(removedSessionMeshIndices.Count + removedAnimatedItemIndices.Count);
            for (int i = 0; i < removedSessionMeshIndices.Count; i++)
            {
                int key = SessionShaderMeshKey(removedSessionMeshIndices[i]);
                long seq = Interlocked.Increment(ref _scene3DShaderDynamicMeshSeq);
                _scene3DShaderLatestDynamicMeshSeq[key] = seq;
                removals.Add((key, seq));
            }
            for (int i = 0; i < removedAnimatedItemIndices.Count; i++)
            {
                int key = AnimatedShaderMeshKey(removedAnimatedItemIndices[i]);
                long seq = Interlocked.Increment(ref _scene3DShaderDynamicMeshSeq);
                _scene3DShaderLatestDynamicMeshSeq[key] = seq;
                removals.Add((key, seq));
            }

            _scene3DShaderDrawStateDirty = true;
            _scene3DShaderAssetsChanged = true;
            _ = worker.EnqueueUploadAsync(renderer =>
            {
                for (int i = 0; i < removals.Count; i++)
                {
                    var (meshKey, removalSeq) = removals[i];
                    if (IsDynamicMeshUploadCurrent(meshKey, removalSeq))
                    {
                        renderer.RemoveMesh(meshKey);
                    }
                }
            }, prepToken);
        }

        if (sessionMeshUpdates.Count == 0 && animatedMeshUpdates.Count == 0)
        {
            return;
        }

        var sequencedSessionUpdates = new (int MeshIndex, int MeshKey, long UploadSeq, Scene3DMeshGeometryPayload Payload)[sessionMeshUpdates.Count];
        for (int i = 0; i < sessionMeshUpdates.Count; i++)
        {
            var (meshIndex, payload) = sessionMeshUpdates[i];
            int meshKey = SessionShaderMeshKey(meshIndex);
            long uploadSeq = Interlocked.Increment(ref _scene3DShaderDynamicMeshSeq);
            _scene3DShaderLatestDynamicMeshSeq[meshKey] = uploadSeq;
            sequencedSessionUpdates[i] = (meshIndex, meshKey, uploadSeq, payload);
        }

        var sequencedAnimatedUpdates = new (int ItemIndex, int MeshKey, long UploadSeq, Scene3DAnimatedMeshFrame Frame)[animatedMeshUpdates.Count];
        for (int i = 0; i < animatedMeshUpdates.Count; i++)
        {
            var (itemIndex, frame) = animatedMeshUpdates[i];
            int meshKey = AnimatedShaderMeshKey(itemIndex);
            long uploadSeq = Interlocked.Increment(ref _scene3DShaderDynamicMeshSeq);
            _scene3DShaderLatestDynamicMeshSeq[meshKey] = uploadSeq;
            sequencedAnimatedUpdates[i] = (itemIndex, meshKey, uploadSeq, frame);
        }

        _ = Task.Run(async () =>
        {
            var uploadedSessionIndices = new List<int>(sequencedSessionUpdates.Length);
            var uploadedAnimatedIndices = new List<int>(sequencedAnimatedUpdates.Length);

            using var gate = new SemaphoreSlim(Scene3DShaderMaxPrepConcurrency);
            var uploadTasks = new List<Task>(sequencedSessionUpdates.Length + sequencedAnimatedUpdates.Length);

            for (int i = 0; i < sequencedSessionUpdates.Length; i++)
            {
                var (meshIndex, meshKey, uploadSeq, payload) = sequencedSessionUpdates[i];
                uploadTasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(prepToken).ConfigureAwait(false);
                    try
                    {
                        prepToken.ThrowIfCancellationRequested();
                        if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                        {
                            return;
                        }

                        var built = BuildPrepackedFromPayload(payload);
                        if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                        {
                            return;
                        }

                        bool applied = await worker.EnqueueUploadAsync(renderer =>
                        {
                            if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                            {
                                return false;
                            }

                            UploadPreparedScene3DShaderMesh(renderer, meshKey, built);
                            return true;
                        }, prepToken).ConfigureAwait(false);

                        if (applied)
                        {
                            lock (uploadedSessionIndices)
                            {
                                uploadedSessionIndices.Add(meshIndex);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce(
                            $"session-mesh:{meshIndex}",
                            ex.Message,
                            $"Real shader session mesh update skipped for mesh {meshIndex}: {ex.Message}");
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, prepToken));
            }

            for (int i = 0; i < sequencedAnimatedUpdates.Length; i++)
            {
                var (itemIndex, meshKey, uploadSeq, frame) = sequencedAnimatedUpdates[i];
                uploadTasks.Add(Task.Run(async () =>
                {
                    await gate.WaitAsync(prepToken).ConfigureAwait(false);
                    try
                    {
                        prepToken.ThrowIfCancellationRequested();
                        if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                        {
                            return;
                        }

                        var built = BuildPrepackedFromAnimatedFrame(frame);
                        if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                        {
                            return;
                        }

                        bool applied = await worker.EnqueueUploadAsync(renderer =>
                        {
                            if (!IsDynamicMeshUploadCurrent(meshKey, uploadSeq))
                            {
                                return false;
                            }

                            UploadPreparedScene3DShaderMesh(renderer, meshKey, built);
                            return true;
                        }, prepToken).ConfigureAwait(false);

                        if (applied)
                        {
                            lock (uploadedAnimatedIndices)
                            {
                                uploadedAnimatedIndices.Add(itemIndex);
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (Exception ex)
                    {
                        LogScene3DShaderWarningOnce(
                            $"anim-mesh:{itemIndex}",
                            ex.Message,
                            $"Real shader animated mesh update skipped for item {itemIndex}: {ex.Message}");
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, prepToken));
            }

            try
            {
                await Task.WhenAll(uploadTasks).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (uploadedSessionIndices.Count == 0 && uploadedAnimatedIndices.Count == 0)
            {
                return;
            }

            Dispatcher.UIThread.Post(() =>
            {
                if (generation != _scene3DShaderGeneration || IsWindowClosingOrClosed)
                {
                    return;
                }

                for (int i = 0; i < uploadedSessionIndices.Count; i++)
                {
                    int idx = uploadedSessionIndices[i];
                    if (_scene3DShaderDispatchedSessionMeshes.ContainsKey(idx))
                    {
                        _scene3DShaderUploadedSessionMeshKeys.Add(idx);
                    }
                }

                for (int i = 0; i < uploadedAnimatedIndices.Count; i++)
                {
                    int idx = uploadedAnimatedIndices[i];
                    if (_scene3DShaderDispatchedAnimatedMeshes.ContainsKey(idx))
                    {
                        _scene3DShaderUploadedAnimatedMeshKeys.Add(idx);
                    }
                }

                _scene3DShaderDrawStateDirty = true;
                _scene3DShaderAssetsChanged = true;
                TickScene3DShaderView();
            }, DispatcherPriority.Render);
        }, prepToken);
    }

    private static int SessionShaderMeshKey(int meshIndex) => -(meshIndex + 1);

    private static int AnimatedShaderMeshKey(int itemIndex) => -(1_000_000 + itemIndex);

    private static int LiveOverrideFallbackMaterialKey(int itemIndex) => -(itemIndex + 1);

    private List<(int MeshIndex, Scene3DMeshGeometryPayload Payload)> CollectSessionMeshUpdates(
        IReadOnlyDictionary<int, Scene3DMeshGeometryPayload>? desired,
        out List<int> removedMeshIndices)
    {
        removedMeshIndices = new List<int>();
        var updates = new List<(int, Scene3DMeshGeometryPayload)>();
        foreach (int existingMeshIndex in _scene3DShaderDispatchedSessionMeshes.Keys.ToArray())
        {
            if (desired == null || !desired.ContainsKey(existingMeshIndex))
            {
                _scene3DShaderDispatchedSessionMeshes.Remove(existingMeshIndex);
                _scene3DShaderUploadedSessionMeshKeys.Remove(existingMeshIndex);
                removedMeshIndices.Add(existingMeshIndex);
            }
        }

        if (desired != null)
        {
            foreach (var (meshIndex, payload) in desired)
            {
                if (payload == null || !payload.IsValid)
                {
                    continue;
                }

                if (!_scene3DShaderDispatchedSessionMeshes.TryGetValue(meshIndex, out var previous) || !ReferenceEquals(previous, payload))
                {
                    _scene3DShaderDispatchedSessionMeshes[meshIndex] = payload;
                    updates.Add((meshIndex, payload));
                }
            }
        }

        return updates;
    }

    private List<(int ItemIndex, Scene3DAnimatedMeshFrame Frame)> CollectAnimatedMeshUpdates(
        IReadOnlyDictionary<int, Scene3DAnimatedMeshFrame>? desired,
        out List<int> removedItemIndices)
    {
        removedItemIndices = new List<int>();
        var updates = new List<(int, Scene3DAnimatedMeshFrame)>();
        foreach (int existingItemIndex in _scene3DShaderDispatchedAnimatedMeshes.Keys.ToArray())
        {
            if (desired == null || !desired.ContainsKey(existingItemIndex))
            {
                _scene3DShaderDispatchedAnimatedMeshes.Remove(existingItemIndex);
                _scene3DShaderUploadedAnimatedMeshKeys.Remove(existingItemIndex);
                removedItemIndices.Add(existingItemIndex);
            }
        }

        if (desired != null)
        {
            foreach (var (itemIndex, frame) in desired)
            {
                if (frame.Vertices.Length < Scene3DMeshGeometryPayload.VertexFloatStride * 3 || frame.Indices.Length < 3)
                {
                    continue;
                }

                if (!_scene3DShaderDispatchedAnimatedMeshes.TryGetValue(itemIndex, out var previous) || !ReferenceEquals(previous.Vertices, frame.Vertices))
                {
                    _scene3DShaderDispatchedAnimatedMeshes[itemIndex] = frame;
                    updates.Add((itemIndex, frame));
                }
            }
        }

        return updates;
    }

    internal static bool IsSpriteFallbackRenderItem(Scene3DRenderItem item) =>
        item != null
        && item.MaterialPathId == 0
        && string.IsNullOrEmpty(item.MaterialSourceFileName)
        && string.Equals(item.MaterialName, "Sprite", StringComparison.Ordinal)
        && item.IsUnlit
        && item.IsDoubleSided;

    private bool TryGetScene3DShaderRealMaterialKey(
        Scene3DRenderItem item,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        out int key,
        out bool isLightmapped,
        out bool hasDirLightmap,
        out bool hasShadowMask)
    {
        key = 0;
        isLightmapped = false;
        hasDirLightmap = false;
        hasShadowMask = false;
        if (IsSpriteFallbackRenderItem(item))
        {
            return false;
        }

        if (item.MaterialPathId == 0 && item.GameObjectPathId == 0)
        {
            return false;
        }

        string materialFile = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        var baseKey = item.MaterialPathId != 0
            ? GetScene3DRenderMaterialKey(item, materialFile)
            : Scene3DEditKey.Create($"renderer:{item.SourceFileName}:{item.MeshIndex}", item.GameObjectPathId);

        isLightmapped = declaredLightmaps.TryGetValue(item.LightmapIndex, out var lightmap);
        hasDirLightmap = lightmap?.DirLightmap.IsValid == true;
        hasShadowMask = lightmap?.ShadowMask.IsValid == true;

        var variantKey = new Scene3DRealMaterialVariantKey(baseKey, item.TerrainDataId, uses2DRenderer, isLightmapped, hasDirLightmap, hasShadowMask);
        key = _scene3DShaderMaterialKeys.GetOrAdd(
            variantKey,
            _ => Interlocked.Increment(ref _scene3DShaderNextMaterialKey));
        return true;
    }

    private static Scene3DEditKey GetScene3DRenderMaterialKey(Scene3DRenderItem item, string materialFile) =>
        string.IsNullOrEmpty(item.MaterialAssetId)
            ? Scene3DEditKey.Create(materialFile, item.MaterialPathId)
            : new Scene3DEditKey(item.MaterialAssetId, item.MaterialPathId);

    internal static Scene3DReflectionProbeGpuEntry ConvertReflectionProbeToGpuEntry(
        Scene3DReflectionProbeInfo probe,
        ShaderPreviewTexture cubemap,
        TextureFormat sourceFormat,
        out Scene3DReflectionProbeBounds bounds)
    {
        ArgumentNullException.ThrowIfNull(probe);
        ArgumentNullException.ThrowIfNull(cubemap);

        var worldPosUnity = new System.Numerics.Vector3(-probe.WorldPositionRH.X, probe.WorldPositionRH.Y, probe.WorldPositionRH.Z);
        var boxOffsetUnity = new System.Numerics.Vector3(-probe.BoxOffsetRH.X, probe.BoxOffsetRH.Y, probe.BoxOffsetRH.Z);
        var halfSize = System.Numerics.Vector3.Abs(probe.BoxSize) * 0.5f;
        var boxCenterUnity = worldPosUnity + boxOffsetUnity;
        var boxMinUnity = boxCenterUnity - halfSize;
        var boxMaxUnity = boxCenterUnity + halfSize;

        var q = probe.WorldToProbeRotationUnity;
        if (q.LengthSquared() <= 1e-8f)
        {
            q = System.Numerics.Quaternion.Identity;
        }
        bounds = new Scene3DReflectionProbeBounds(boxMinUnity, boxMaxUnity, worldPosUnity, probe.Importance, q, probe.BlendDistance);
        return new Scene3DReflectionProbeGpuEntry(
            WorldPositionUnity: worldPosUnity,
            BoxMinUnity: boxMinUnity,
            BoxMaxUnity: boxMaxUnity,
            Intensity: probe.Intensity,
            BlendDistance: probe.BlendDistance,
            BoxProjection: probe.BoxProjection,
            Importance: probe.Importance,
            IsHdr: probe.IsHdr,
            Cubemap: cubemap,
            SourceFormat: sourceFormat)
        {
            WorldToProbeRotationUnity = new System.Numerics.Vector4(q.X, q.Y, q.Z, q.W),
            LightLayerMask = probe.LightLayerMask,
            ProbeWeight = probe.ProbeWeight,
            IsSphereInfluence = probe.IsSphereInfluence,
            SphereRadius = probe.SphereRadius,
            IsHdrpProbe = probe.IsHdrpProbe,
            SourceProbeInfo = probe
        };
    }

    internal static bool HasHdrpVolumeSky(Scene3DEnvironmentInfo? environment)
    {
        var stack = environment?.HdrpVolumes;
        if (stack == null)
        {
            return false;
        }

        var defaultState = Services.Pipelines.HdrpVolumeSettings.Evaluate(stack, System.Numerics.Vector3.Zero, (Scene3DCameraInfo?)null);
        if (defaultState.SkyType != Scene3DHdrpSkyType.None)
        {
            return true;
        }

        if (stack.Volumes != null)
        {
            for (int i = 0; i < stack.Volumes.Count; i++)
            {
                if (stack.Volumes[i]?.VisualEnvironment?.SkyType is { } skyType && skyType != Scene3DHdrpSkyType.None)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static int CountSceneAdditionalLights(IReadOnlyList<Scene3DLightInfo>? lights)
    {
        if (lights == null || lights.Count == 0)
        {
            return 0;
        }

        int enabledTotal = 0;
        bool hasDirectional = false;
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            if (l == null || !l.IsEnabled)
            {
                continue;
            }
            enabledTotal++;
            if (l.Kind == LightType.Directional)
            {
                hasDirectional = true;
            }
        }

        return hasDirectional ? Math.Max(0, enabledTotal - 1) : enabledTotal;
    }

    private static int CountEnabledReflectionProbes(IReadOnlyList<Scene3DReflectionProbeInfo>? probes)
    {
        if (probes == null || probes.Count == 0)
        {
            return 0;
        }

        int count = 0;
        for (int i = 0; i < probes.Count; i++)
        {
            var p = probes[i];
            if (p != null && p.IsEnabled && p.EffectiveTexture.IsValid)
            {
                count++;
            }
        }
        return count;
    }

    internal static int SelectReflectionProbeIndex(
        System.Numerics.Vector3 worldCenterUnity,
        IReadOnlyList<Scene3DReflectionProbeBounds>? probes,
        bool useProbeRotation = false)
    {
        if (probes == null || probes.Count == 0)
        {
            return -1;
        }

        int bestIndex = -1;
        int bestImportance = int.MinValue;
        float bestDistSq = float.PositiveInfinity;

        for (int i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            var boxCenter = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
            var point = worldCenterUnity;
            if (useProbeRotation && probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f)
            {
                point = System.Numerics.Vector3.Transform(worldCenterUnity - boxCenter, probe.WorldToProbeRotationUnity) + boxCenter;
            }

            if (point.X < probe.BoxMinUnity.X || point.X > probe.BoxMaxUnity.X
                || point.Y < probe.BoxMinUnity.Y || point.Y > probe.BoxMaxUnity.Y
                || point.Z < probe.BoxMinUnity.Z || point.Z > probe.BoxMaxUnity.Z)
            {
                continue;
            }

            float distSq = System.Numerics.Vector3.DistanceSquared(worldCenterUnity, boxCenter);
            if (probe.Importance > bestImportance || (probe.Importance == bestImportance && distSq < bestDistSq))
            {
                bestImportance = probe.Importance;
                bestDistSq = distSq;
                bestIndex = i;
            }
        }

        return bestIndex;
    }

    internal static Scene3DDualReflectionProbeSelection SelectDualReflectionProbes(
        System.Numerics.Vector3 worldCenterUnity,
        IReadOnlyList<Scene3DReflectionProbeBounds>? probes,
        bool useProbeRotation = false)
    {
        if (probes == null || probes.Count == 0)
        {
            return new Scene3DDualReflectionProbeSelection(-1, -1, 1f);
        }

        int best0Index = -1;
        int best0Importance = int.MinValue;
        float best0Shell = -1f;
        float best0Vol = float.PositiveInfinity;
        float best0DistSq = float.PositiveInfinity;

        int best1Index = -1;
        int best1Importance = int.MinValue;
        float best1Shell = -1f;
        float best1Vol = float.PositiveInfinity;
        float best1DistSq = float.PositiveInfinity;

        for (int i = 0; i < probes.Count; i++)
        {
            var probe = probes[i];
            var boxCenter = (probe.BoxMinUnity + probe.BoxMaxUnity) * 0.5f;
            var point = worldCenterUnity;
            if (useProbeRotation && probe.WorldToProbeRotationUnity.LengthSquared() > 1e-8f)
            {
                point = System.Numerics.Vector3.Transform(worldCenterUnity - boxCenter, probe.WorldToProbeRotationUnity) + boxCenter;
            }

            float blendDist = float.IsFinite(probe.BlendDistance) && probe.BlendDistance > 1e-4f
                ? probe.BlendDistance
                : 0f;
            var pad = new System.Numerics.Vector3(blendDist);
            var expMin = probe.BoxMinUnity - pad;
            var expMax = probe.BoxMaxUnity + pad;
            if (point.X < expMin.X || point.X > expMax.X
                || point.Y < expMin.Y || point.Y > expMax.Y
                || point.Z < expMin.Z || point.Z > expMax.Z)
            {
                continue;
            }

            float shellWeight;
            if (blendDist <= 1e-4f)
            {
                shellWeight = 1f;
            }
            else
            {
                var dLow = point - expMin;
                var dHigh = expMax - point;
                float minEdge = MathF.Min(
                    MathF.Min(dLow.X, dHigh.X),
                    MathF.Min(MathF.Min(dLow.Y, dHigh.Y), MathF.Min(dLow.Z, dHigh.Z)));
                shellWeight = Math.Clamp(minEdge / blendDist, 0f, 1f);
            }

            var size = probe.BoxMaxUnity - probe.BoxMinUnity;
            float vol = MathF.Abs(size.X * size.Y * size.Z);
            float distSq = System.Numerics.Vector3.DistanceSquared(worldCenterUnity, boxCenter);

            if (IsBetterDualProbeCandidate(probe.Importance, shellWeight, vol, distSq,
                    best0Importance, best0Shell, best0Vol, best0DistSq))
            {
                best1Index = best0Index;
                best1Importance = best0Importance;
                best1Shell = best0Shell;
                best1Vol = best0Vol;
                best1DistSq = best0DistSq;

                best0Index = i;
                best0Importance = probe.Importance;
                best0Shell = shellWeight;
                best0Vol = vol;
                best0DistSq = distSq;
            }
            else if (IsBetterDualProbeCandidate(probe.Importance, shellWeight, vol, distSq,
                best1Importance, best1Shell, best1Vol, best1DistSq))
            {
                best1Index = i;
                best1Importance = probe.Importance;
                best1Shell = shellWeight;
                best1Vol = vol;
                best1DistSq = distSq;
            }
        }

        if (best0Index < 0)
        {
            return new Scene3DDualReflectionProbeSelection(-1, -1, 1f);
        }

        if (best1Index < 0)
        {
            return new Scene3DDualReflectionProbeSelection(best0Index, -1, 1f);
        }

        float blendWeight;
        if (best0Importance > best1Importance)
        {
            blendWeight = Math.Clamp(best0Shell, 0f, 1f);
        }
        else
        {
            float s0 = MathF.Max(best0Shell, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best0DistSq)) + 0.05f);
            float s1 = MathF.Max(best1Shell, 1e-4f) / (MathF.Sqrt(MathF.Max(0f, best1DistSq)) + 0.05f);
            blendWeight = Math.Clamp(s0 / MathF.Max(s0 + s1, 1e-5f), 0f, 1f);
        }

        return new Scene3DDualReflectionProbeSelection(best0Index, best1Index, blendWeight);

        static bool IsBetterDualProbeCandidate(
            int importance, float shell, float vol, float distSq,
            int otherImportance, float otherShell, float otherVol, float otherDistSq)
        {
            if (importance != otherImportance) return importance > otherImportance;
            if (MathF.Abs(shell - otherShell) > 1e-4f) return shell > otherShell;
            if (MathF.Abs(vol - otherVol) > 1e-3f) return vol < otherVol;
            return distSq < otherDistSq;
        }
    }

    internal static FallbackPbrMaterialData BuildFallbackPbrMaterialData(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides)
    {
        (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveSceneTexture(int texIndex, bool srgb)
        {
            if (texIndex < 0)
            {
                return (null, -1);
            }

            if (sessionTextureOverrides != null
                && sessionTextureOverrides.TryGetValue(texIndex, out var sessionPayload)
                && sessionPayload is { RgbaBytes: { Length: > 0 }, Width: > 0, Height: > 0 })
            {
                return (CreateBottomUpShaderPreviewTexture(
                    sessionPayload.RgbaBytes,
                    sessionPayload.Width,
                    sessionPayload.Height,
                    srgb,
                    $"scene-sess-tex:{RuntimeHelpers.GetHashCode(sessionPayload)}:{(srgb ? "srgb" : "lin")}"), -1);
            }

            if (textureMeta != null && textureMeta.TryGetValue(texIndex, out var meta)
                && (srgb ? meta.HasSrgbGpu : meta.HasLinearGpu))
            {
                return (null, texIndex);
            }

            return (null, -1);
        }

        (ShaderPreviewTexture? InlineTexture, int GpuTextureIndex) ResolveLiveChannelTexture(
            LiveTextureOverrideMode mode,
            MaterialLiveTexturePayload? payload,
            int originalTexIndex,
            bool srgb)
        {
            return mode switch
            {
                LiveTextureOverrideMode.Clear => (null, -1),
                LiveTextureOverrideMode.Replace when payload is { RgbaBytes: { Length: > 0 }, Width: > 0, Height: > 0 } =>
                    (CreateBottomUpShaderPreviewTexture(
                        payload.RgbaBytes,
                        payload.Width,
                        payload.Height,
                        srgb,
                        $"scene-live-tex:{RuntimeHelpers.GetHashCode(payload)}:{(srgb ? "srgb" : "lin")}"), -1),
                _ => ResolveSceneTexture(originalTexIndex, srgb)
            };
        }

        var tint = liveOverride != null ? liveOverride.Tint : item.Tint;
        var baseColorLinear = new System.Numerics.Vector4(
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(Math.Clamp(tint.X, 0f, 1f)),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(Math.Clamp(tint.Y, 0f, 1f)),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(Math.Clamp(tint.Z, 0f, 1f)),
            Math.Clamp(float.IsFinite(tint.W) ? tint.W : 1f, 0f, 1f));

        var rawEmission = liveOverride != null ? liveOverride.EmissionColor : item.EmissionColor;
        var emissionLinear = new System.Numerics.Vector4(
            float.IsFinite(rawEmission.X) ? MathF.Max(0f, rawEmission.X) : 0f,
            float.IsFinite(rawEmission.Y) ? MathF.Max(0f, rawEmission.Y) : 0f,
            float.IsFinite(rawEmission.Z) ? MathF.Max(0f, rawEmission.Z) : 0f,
            1f);

        var uvSt = liveOverride != null ? liveOverride.UvScaleOffset : item.UvScaleOffset;
        if (!float.IsFinite(uvSt.X) || !float.IsFinite(uvSt.Y) || (uvSt.X == 0f && uvSt.Y == 0f))
        {
            uvSt = new System.Numerics.Vector4(1f, 1f, 0f, 0f);
        }

        float metallic = Math.Clamp(liveOverride != null ? liveOverride.Metallic : item.Metallic, 0f, 1f);
        float roughness = liveOverride?.Roughness ?? item.Roughness;
        float smoothness = ShaderConversionClassifier.IsHdrpShader(item.ShaderName)
            ? Math.Clamp(1f - roughness, 0f, 1f)
            : Math.Clamp(1f - roughness, 0.04f, 0.98f);
        float normalScale = liveOverride != null ? liveOverride.NormalScale : item.NormalScale;
        if (!float.IsFinite(normalScale))
        {
            normalScale = 1f;
        }
        float alphaCutoff = Math.Clamp(liveOverride != null ? liveOverride.AlphaCutoff : item.AlphaCutoff, 0.01f, 0.99f);
        int alphaMode = liveOverride != null ? liveOverride.AlphaMode : item.AlphaMode;
        if (alphaMode == 0 && baseColorLinear.W < 0.98f)
        {
            alphaMode = 2;
        }

        int maskPackingKind = liveOverride != null
            ? (liveOverride.MaskPackingKind > 0
                ? liveOverride.MaskPackingKind
                : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Replace
                    ? (item.MaskPackingKind > 0 ? item.MaskPackingKind : 1)
                    : (liveOverride.MaskTextureMode == LiveTextureOverrideMode.Clear ? 0 : item.MaskPackingKind)))
            : item.MaskPackingKind;
        var maskMode = (FallbackMaskPackingMode)Math.Clamp(maskPackingKind, 0, (int)FallbackMaskPackingMode.OrmRoughnessMetallic);

        bool isDoubleSided = liveOverride != null ? liveOverride.IsDoubleSided : item.IsDoubleSided;
        var shadingMode = liveOverride != null ? liveOverride.ShadingMode : item.ShadingMode;
        bool isUnlit = (liveOverride != null ? liveOverride.IsUnlit : item.IsUnlit) || shadingMode == Scene3DShadingMode.Unlit;
        bool isToon = !isUnlit && ((liveOverride != null ? liveOverride.IsToon : item.IsToon) || shadingMode == Scene3DShadingMode.ToonApproximation);
        bool isWater = !isUnlit && IsLikelyWaterSurface(item);

        var (baseMap, baseMapIdx) = liveOverride != null
            ? ResolveLiveChannelTexture(liveOverride.BaseColorTextureMode, liveOverride.BaseColorTexture, item.TextureIndex, srgb: true)
            : ResolveSceneTexture(item.TextureIndex, srgb: true);
        var (normalMap, normalMapIdx) = liveOverride != null
            ? ResolveLiveChannelTexture(liveOverride.NormalTextureMode, liveOverride.NormalTexture, item.NormalTextureIndex, srgb: false)
            : ResolveSceneTexture(item.NormalTextureIndex, srgb: false);
        var (maskMap, maskMapIdx) = liveOverride != null
            ? ResolveLiveChannelTexture(liveOverride.MaskTextureMode, liveOverride.MaskTexture, item.MaskTextureIndex, srgb: false)
            : ResolveSceneTexture(item.MaskTextureIndex, srgb: false);
        var (emissionMap, emissionMapIdx) = liveOverride != null
            ? ResolveLiveChannelTexture(liveOverride.EmissionTextureMode, liveOverride.EmissionTexture, item.EmissionTextureIndex, srgb: true)
            : ResolveSceneTexture(item.EmissionTextureIndex, srgb: true);

        bool hasMaskTexture = maskMap != null || maskMapIdx >= 0;
        bool baseHasTransparentPixels = false;
        bool baseMetaPreserveAlpha = false;
        if (liveOverride != null && liveOverride.BaseColorTextureMode == LiveTextureOverrideMode.Replace)
        {
            baseHasTransparentPixels = liveOverride.BaseColorTexture is { HasAlpha: true };
        }
        else if (liveOverride == null || liveOverride.BaseColorTextureMode != LiveTextureOverrideMode.Clear)
        {
            if (item.TextureIndex >= 0
                && sessionTextureOverrides != null
                && sessionTextureOverrides.TryGetValue(item.TextureIndex, out var sessBase))
            {
                baseHasTransparentPixels = sessBase.HasAlpha;
            }
            else if (item.TextureIndex >= 0
                && textureMeta != null
                && textureMeta.TryGetValue(item.TextureIndex, out var baseMeta))
            {
                baseHasTransparentPixels = baseMeta.HasTransparentPixels;
                baseMetaPreserveAlpha = baseMeta.PreserveAlpha;
            }
        }

        // Enable auto alpha-clip for cutout materials and foliage/double-sided/alpha-preserving base textures
        // with transparent pixels (matching OpenGL's HasTransparentPixels cutout behavior while never clipping
        // opaque walls/characters whose diffuse alpha stores smoothness/specular masks).
        bool autoAlphaClip = alphaMode == 1
            || (alphaMode == 0
                && baseHasTransparentPixels
                && (item.PreserveAlpha || baseMetaPreserveAlpha || isDoubleSided || IsLikelyFoliageOrCutoutSurface(item)));
        int renderQueue = alphaMode == 2 ? 3000 : ((alphaMode == 1 || autoAlphaClip) ? 2450 : 2000);

        return new FallbackPbrMaterialData(
            BaseColorLinear: baseColorLinear,
            EmissionColorLinear: emissionLinear,
            UvScaleOffset: uvSt,
            Metallic: metallic,
            Smoothness: smoothness,
            NormalScale: normalScale,
            OcclusionStrength: 1f,
            AlphaCutoff: alphaCutoff,
            AlphaMode: alphaMode,
            MaskMode: hasMaskTexture ? maskMode : FallbackMaskPackingMode.None,
            IsDoubleSided: isDoubleSided,
            IsUnlit: isUnlit,
            IsToon: isToon,
            IsWater: isWater,
            RenderQueue: renderQueue,
            BaseMap: baseMap,
            NormalMap: normalMap,
            MaskMap: maskMap,
            EmissionMap: emissionMap,
            UseVertexColor: item.IsVertexColorMaterial,
            AutoAlphaClip: autoAlphaClip,
            BaseMapTextureIndex: baseMapIdx,
            NormalMapTextureIndex: normalMapIdx,
            MaskMapTextureIndex: maskMapIdx,
            EmissionMapTextureIndex: emissionMapIdx)
        {
            IsUnityStandard = item.ShaderName == "Standard",
            HdrpLit = item.HdrpLit,
            HdrpMaps = item.HdrpLit is { Maps.Length: > 0 } lit
                ? Array.ConvertAll(lit.Maps, map =>
                {
                    var (texture, index) = ResolveSceneTexture(map.TextureIndex, map.Srgb);
                    return new HdrpLitTexture(map.Slot, map.Srgb, texture, index);
                })
                : []
        };
    }

    internal static FallbackPbrMaterialData BuildFallbackPbrMaterialDataForTest(
        Scene3DRenderItem item,
        MaterialLivePreviewOverride? liveOverride = null,
        IReadOnlyDictionary<int, MaterialLiveTexturePayload>? sessionTextureOverrides = null,
        IReadOnlyDictionary<int, Scene3DFallbackTextureMetadata>? textureMeta = null) =>
        BuildFallbackPbrMaterialData(item, liveOverride, textureMeta, sessionTextureOverrides);

    private static bool IsLikelyFoliageOrCutoutSurface(Scene3DRenderItem item) =>
        Scene3DSceneBuilder.ContainsCutoutHint(item.ShaderName)
        || Scene3DSceneBuilder.ContainsCutoutHint(item.MaterialName)
        || Scene3DSceneBuilder.ContainsCutoutHint(item.Name);

    private static bool IsLikelyWaterSurface(Scene3DRenderItem item) =>
        item.Layer == 4
        || MaterialPbrApproximationResolver.IsWaterName(item.ShaderName)
        || MaterialPbrApproximationResolver.IsWaterName(item.MaterialName);

    internal static ShaderPreviewTexture CreateBottomUpShaderPreviewTexture(
        byte[] topDownRgba,
        int width,
        int height,
        bool srgb,
        string assetCacheKey)
    {
        byte[] bottomUp = FlipRgbaRowsVertically(topDownRgba, width, height);
        return CreateShaderPreviewTextureFromBottomUpRgba(bottomUp, width, height, srgb, assetCacheKey);
    }

    private static ShaderPreviewTexture CreateShaderPreviewTextureFromBottomUpRgba(
        byte[] bottomUpRgba,
        int width,
        int height,
        bool srgb,
        string assetCacheKey) =>
        new(
            Width: width,
            Height: height,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm,
            BytesPerBlock: 4,
            BlockCompressed: false,
            Pixels: bottomUpRgba,
            Filter: 1,
            Wrap: 0,
            Anisotropy: 1,
            MipBias: 0f,
            ArraySize: 1,
            Comparison: false,
            VolumeDepth: 0,
            Dimension: ShaderPreviewTextureDimension.Texture2D,
            Srgb: srgb)
        {
            AssetCacheKey = assetCacheKey
        };

    private static byte[] FlipRgbaRowsVertically(byte[] src, int width, int height)
    {
        int rowBytes = checked(width * 4);
        int totalBytes = checked(rowBytes * height);
        var flipped = new byte[totalBytes];
        for (int y = 0; y < height; y++)
        {
            Buffer.BlockCopy(src, y * rowBytes, flipped, (height - 1 - y) * rowBytes, rowBytes);
        }
        return flipped;
    }

    internal static bool AreShadowsSupportedForEnvironment(Scene3DEnvironmentInfo? environment) => true;

    internal static bool ShouldSkipHeightFogItem(
        Scene3DEnvironmentInfo? environment,
        Scene3DRenderItem item,
        bool enableFog,
        out Scene3DHeightFog? heightFog)
    {
        heightFog = environment?.HeightFog is { } fog && fog.Owns(item) ? fog : null;
        if (heightFog != null)
        {
            return !enableFog;
        }

        // Full-scene Atmospheric Height Fog spheres rely on runtime AHF_* shader globals.
        // When the scene environment did not populate HeightFog / AHF_FogIntensity (e.g. URP/stripped scenes),
        // drawing the inverted sphere with zeroed uniforms covers the viewport in solid black.
        if (IsUnpopulatedAtmosphericHeightFogItem(environment, item))
        {
            return true;
        }

        return false;
    }

    private static bool IsUnpopulatedAtmosphericHeightFogItem(Scene3DEnvironmentInfo? environment, Scene3DRenderItem item)
    {
        if (item == null || string.IsNullOrEmpty(item.ShaderName))
        {
            return false;
        }

        if (!item.ShaderName.Contains("Height Fog Global", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return environment?.ShaderVectors == null
            || !environment.ShaderVectors.ContainsKey("AHF_FogIntensity");
    }

    internal static string FormatScene3DShaderStatusText(
        int realReadyMaterialCount,
        int fallbackMaterialCount,
        bool loadingMore,
        bool shadowsEnabled,
        bool hasSkybox,
        bool skyboxEnabled,
        int realReadyUniqueMaterialCount = -1, int unavailableMaterialCount = 0)
    {
        var parts = new List<string>(5);
        string realLabel = realReadyMaterialCount == 1 ? "1 real shader" : $"{realReadyMaterialCount} real shaders";
        if (realReadyUniqueMaterialCount >= 0)
        {
            string matSuffix = realReadyUniqueMaterialCount == 1 ? "1 mat" : $"{realReadyUniqueMaterialCount} mats";
            realLabel = $"{realLabel} ({matSuffix})";
        }
        parts.Add(realLabel);
        if (fallbackMaterialCount > 0)
        {
            parts.Add($"{fallbackMaterialCount} fallback PBR");
        }
        if (shadowsEnabled)
        {
            parts.Add("Shadows");
        }
        if (hasSkybox && skyboxEnabled)
        {
            parts.Add("Skybox");
        }
        if (unavailableMaterialCount > 0)
        {
            parts.Add($"{unavailableMaterialCount} unavailable");
        }
        if (loadingMore)
        {
            parts.Add("loading...");
        }
        return string.Join(" · ", parts);
    }

    private void UpdateScene3DShaderStatus(int renderedCount, bool force)
    {
        if (!ViewModel.Scene3DPreview.IsShaderViewEnabled)
            return;

        _scene3DShaderLastRenderedCount = renderedCount;
        long now = Stopwatch.GetTimestamp();
        if (!force && _scene3DShaderLastStatusUpdateTimestamp != 0
            && ElapsedMillisecondsSince(_scene3DShaderLastStatusUpdateTimestamp, now) < Scene3DShaderStatusThrottleMs)
        {
            return;
        }

        _scene3DShaderLastStatusUpdateTimestamp = now;
        int ready = 0;
        int pending = 0;
        int unavailable = 0;
        foreach (var state in _scene3DShaderMaterialStates.Values)
        {
            switch (state)
            {
                case Scene3DShaderAssetState.Ready:
                    ready++;
                    break;
                case Scene3DShaderAssetState.InvalidTexture:
                case Scene3DShaderAssetState.Unsupported:
                    unavailable++;
                    break;
                case Scene3DShaderAssetState.Pending:
                    pending++;
                    break;
            }
        }

        bool hasFrameCounts = _scene3DShaderHasRenderedUnifiedFrame
            || _scene3DShaderLastRealDrawCount > 0
            || _scene3DShaderLastFallbackDrawCount > 0;
        int realDrawCount = hasFrameCounts ? _scene3DShaderLastRealDrawCount : ready;
        int fallbackCount = hasFrameCounts
            ? _scene3DShaderLastFallbackDrawCount
            : 0;
        bool loadingMore = pending > 0 || _scene3DShaderPreparing || _scene3DShaderHasMoreToPrepare;
        bool shadowsActive = ViewModel.Scene3DPreview.EnableShadows
            && AreShadowsSupportedForEnvironment(_scene3DShaderSnapshot?.Environment);
        ViewModel.Scene3DPreview.ShaderViewStatusText = FormatScene3DShaderStatusText(
            realDrawCount,
            fallbackCount,
            loadingMore,
            shadowsActive,
            _scene3DShaderHasSkybox,
            ViewModel.Scene3DPreview.EnableSkybox,
            realReadyUniqueMaterialCount: ready, unavailableMaterialCount: unavailable);
    }

    private static double ElapsedMillisecondsSince(long startTimestamp, long nowTimestamp = 0)
    {
        if (startTimestamp <= 0)
        {
            return double.PositiveInfinity;
        }

        long now = nowTimestamp > 0 ? nowTimestamp : Stopwatch.GetTimestamp();
        long elapsed = now - startTimestamp;
        return elapsed <= 0 ? 0.0 : elapsed * 1000.0 / Stopwatch.Frequency;
    }
}
