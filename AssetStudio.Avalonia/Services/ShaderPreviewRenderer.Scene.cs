#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Performance;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer : IDisposable
    {
        private const int ProbeTargetSize = 128;
        private static readonly NumericsMatrix4x4 ProbeProjection = ConvertProjectionToReversedZ(
            NumericsMatrix4x4.CreatePerspectiveFieldOfView(1f, 1f, ShaderPreviewCamera.Near, ShaderPreviewCamera.Far),
            ShaderPreviewCamera.Near,
            ShaderPreviewCamera.Far);
        private static readonly IReadOnlyDictionary<string, NumericsMatrix4x4> IdentityObjectMatrices =
            BuildObjectMatrices(NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity, NumericsMatrix4x4.Identity);
        private static readonly Lazy<(byte[] Vertex, byte[] Pixel)> SkyBackdropBytecode = new(BuildSkyBackdropDxbc);
        private static readonly Lazy<byte[]> SceneDeferredResolvePsBytecode = new(BuildSceneDeferredResolvePsDxbc);
        private static readonly Lazy<byte[]> BuiltInSceneDeferredResolvePsBytecode = new(BuildBuiltInSceneDeferredResolvePsDxbc);
        private static readonly PreviewTextureFormat[] SceneGBufferFormats =
        [
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureFormat.Rgba16Float,
            PreviewTextureFormat.Rgba16Float
        ];
        private static readonly PreviewTextureFormat[] HdrpLightLayerFormats = [.. SceneGBufferFormats, PreviewTextureFormat.Rgba8Unorm];
        private static readonly string[] DynamicLightingKeys =
        [
            "_MainLightPosition",
            "_MainLightColor",
            "_MainLightOcclusionProbes",
            "_MainLightOcclusionProbesChannel",
            "_MainLightLayerMask",
            "_WorldSpaceLightPos0",
            "_LightColor0",
            "unity_SHAr",
            "unity_SHAg",
            "unity_SHAb",
            "unity_SHBr",
            "unity_SHBg",
            "unity_SHBb",
            "unity_SHC",
            "unity_AmbientSky",
            "unity_AmbientEquator",
            "unity_AmbientGround",
            "glstate_lightmodel_ambient",
            "UNITY_LIGHTMODEL_AMBIENT",
            "_GlossyEnvironmentColor",
            "glossyEnvironmentColor",
            "unity_IndirectSpecColor",
            "unity_FogParams",
            "unity_FogColor",
            "_MainLightShadowParams",
            "_MainLightShadowmapSize",
            "_MainLightShadowOffset0",
            "_MainLightShadowOffset1",
            "_MainLightShadowOffset2",
            "_MainLightShadowOffset3",
            "_CascadeShadowSplitSpheres0",
            "_CascadeShadowSplitSpheres1",
            "_CascadeShadowSplitSpheres2",
            "_CascadeShadowSplitSpheres3",
            "_CascadeShadowSplitSphereRadii",
            "unity_ShadowSplitSpheres0",
            "unity_ShadowSplitSpheres1",
            "unity_ShadowSplitSpheres2",
            "unity_ShadowSplitSpheres3",
            "unity_ShadowSplitSqRadii",
            "_MainLightShadowFadeParams",
            "_AdditionalLightsCount",
            "_FPParams0",
            "_FPParams1",
            "_FPParams2",
            "_LightShadowData",
            "unity_ShadowFadeCenterAndType",
            "_LightSplitsNear",
            "_LightSplitsFar",
            "_SubtractiveShadowColor",
            "unity_ShadowColor",
            "unity_SpecCube0_HDR",
            "unity_SpecCube1_HDR",
            "_GlossyEnvironmentCubeMap_HDR"
        ];

        private const int DirectTableLimit = 4096;

        internal readonly record struct DrawSortEntry(ulong Key, int Index);
        internal readonly record struct OpaqueDrawSortEntry(ulong High, ulong Low, int Index);

        private readonly IShaderPreviewDevice _device;
        private readonly IPreviewBufferRangeWriter? _bufferRangeWriter;
        private readonly bool _sharedPresentRequested;
        private readonly ScenePresentTargets _presentTargets;
        private readonly SceneFrameReadback _readback;
        private readonly bool _deviceSupportsSplitStreams;
        private readonly bool _deviceSupportsCbRing;
        private readonly bool _deviceSupportsInstancedDrawing;
        private readonly bool _deviceSupportsIndirectDrawing;
        private readonly bool _deviceSupportsIndex16;
        private readonly bool _deviceSupportsIndexBufferOffset;

        // Dense slot tables with O(1) direct index fast path and overflow dictionary for out-of-range keys.
        private SceneMaterial?[] _denseMaterials = new SceneMaterial?[256];
        private readonly int[] _materialDirectSlots = new int[DirectTableLimit];
        private readonly Dictionary<int, int> _materialOverflowSlots = new();
        private readonly Stack<int> _freeMaterialSlots = new();
        private int _materialSlotHighWater;
        private int _materialCount;

        private SceneMesh[] _denseMeshes = new SceneMesh[256];
        private bool[] _denseMeshOccupied = new bool[256];
        private readonly int[] _meshDirectSlots = new int[DirectTableLimit];
        private readonly Dictionary<int, int> _meshOverflowSlots = new();
        private readonly Stack<int> _freeMeshSlots = new();
        private int _meshSlotHighWater;
        private int _meshCount;
        private ulong _shadowResourceRevision;

        private readonly BitsetReadOnlySet[] _renderedSetRing = [new(), new(), new(), new()];
        private int _renderedSetRingCursor;
        private OpaqueDrawSortEntry[] _opaqueSortEntriesA = Array.Empty<OpaqueDrawSortEntry>();
        private OpaqueDrawSortEntry[] _opaqueSortEntriesB = Array.Empty<OpaqueDrawSortEntry>();

        // D3D11.1 / GL / Vulkan dynamic 4 MB per-draw CB ring buffer + reusable chunk scratch arrays.
        private const int CbRingCapacityBytes = 4 * 1024 * 1024;
        private const int CbRingMaxSliceBytes = 65536;
        private const int CbRingChunkMaxDraws = 512;

        private readonly record struct CbRingSlice(int ByteOffset, int ByteSize);

        private GpuBufferHandle _cbRingBuffer;
        private int _cbRingCapacity;
        private int _cbRingAllocatedBytes;
        private int _cbRingAlignment = 256;
        private int _cbRingOffset;
        internal double LastFrameCpuMilliseconds { get; private set; }
        internal double LastFramePreparationMilliseconds { get; private set; }
        internal double LastFrameMaterialPrepMilliseconds { get; private set; }
        internal double LastFrameSortAndBatchMilliseconds { get; private set; }
        internal double? LastFrameCullingMilliseconds { get; private set; }
        internal double? LastFrameInstancingMilliseconds { get; private set; }
        internal double LastFrameDrawMilliseconds { get; private set; }
        internal double LastFramePostProcessingMilliseconds { get; private set; }
        internal double LastFrameFinalCopyMilliseconds { get; private set; }
        internal double LastFrameRecordMilliseconds { get; private set; }
        internal double LastFrameSubmitMilliseconds { get; private set; }
        internal double LastFrameWaitMilliseconds { get; private set; }
        internal double LastFramePresentMilliseconds { get; private set; }
        internal double LastFrameCpuCopyMilliseconds { get; private set; }
        internal double LastFrameSynchronousReadMilliseconds { get; private set; }
        internal double LastFrameCullAndPackMilliseconds { get; private set; }
        internal double LastFrameBufferUploadMilliseconds { get; private set; }
        internal double LastFrameReadbackCopyMilliseconds { get; private set; }
        internal SceneFrameTimingBreakdown LastFrameTimingBreakdown { get; private set; }
        internal long LastFrameId { get; private set; }

        private enum FrameTimingPhase : byte
        {
            None = 0,
            Preparation = 1,
            CullAndPack = 2,
            BufferUpload = 3,
            CommandRecord = 4,
            Submit = 5,
            Wait = 6,
            ReadbackCopy = 7,
            Present = 8
        }

        private FrameTimingPhase _activeTimingPhase;
        private long _activeTimingPhaseStartTicks;
        private long _timingPreparationTicks;
        private long _timingCullAndPackTicks;
        private long _timingBufferUploadTicks;
        private long _timingCommandRecordTicks;
        private long _timingSubmitTicks;
        private long _timingWaitTicks;
        private long _timingReadbackCopyTicks;
        private long _timingPresentTicks;

        private readonly struct TimingPhaseScope : IDisposable
        {
            private readonly SceneRenderer? _owner;
            private readonly FrameTimingPhase _previous;

            internal TimingPhaseScope(SceneRenderer owner, FrameTimingPhase previous)
            {
                _owner = owner;
                _previous = previous;
            }

            public void Dispose()
            {
                _owner?.RestoreTimingPhase(_previous);
            }
        }

        private void ResetFrameTimingAccumulators()
        {
            _activeTimingPhase = FrameTimingPhase.None;
            _activeTimingPhaseStartTicks = 0L;
            _timingPreparationTicks = 0L;
            _timingCullAndPackTicks = 0L;
            _timingBufferUploadTicks = 0L;
            _timingCommandRecordTicks = 0L;
            _timingSubmitTicks = 0L;
            _timingWaitTicks = 0L;
            _timingReadbackCopyTicks = 0L;
            _timingPresentTicks = 0L;
        }

        private void CreditTimingPhaseTicks(FrameTimingPhase phase, long ticks)
        {
            if (ticks <= 0L)
            {
                return;
            }
            switch (phase)
            {
                case FrameTimingPhase.Preparation:
                    _timingPreparationTicks += ticks;
                    break;
                case FrameTimingPhase.CullAndPack:
                    _timingCullAndPackTicks += ticks;
                    break;
                case FrameTimingPhase.BufferUpload:
                    _timingBufferUploadTicks += ticks;
                    break;
                case FrameTimingPhase.CommandRecord:
                    _timingCommandRecordTicks += ticks;
                    break;
                case FrameTimingPhase.Submit:
                    _timingSubmitTicks += ticks;
                    break;
                case FrameTimingPhase.Wait:
                    _timingWaitTicks += ticks;
                    break;
                case FrameTimingPhase.ReadbackCopy:
                    _timingReadbackCopyTicks += ticks;
                    break;
                case FrameTimingPhase.Present:
                    _timingPresentTicks += ticks;
                    break;
            }
        }

        private void SwitchTimingPhase(FrameTimingPhase next)
        {
            long now = Stopwatch.GetTimestamp();
            if (_activeTimingPhase != FrameTimingPhase.None)
            {
                CreditTimingPhaseTicks(_activeTimingPhase, now - _activeTimingPhaseStartTicks);
            }
            _activeTimingPhase = next;
            _activeTimingPhaseStartTicks = now;
        }

        private TimingPhaseScope BeginTimingPhase(FrameTimingPhase next)
        {
            var prev = _activeTimingPhase;
            if (prev == FrameTimingPhase.None || prev == next)
            {
                return default;
            }
            SwitchTimingPhase(next);
            return new TimingPhaseScope(this, prev);
        }

        private void RestoreTimingPhase(FrameTimingPhase previous)
        {
            if (_activeTimingPhase == FrameTimingPhase.None || _activeTimingPhase == previous)
            {
                return;
            }
            SwitchTimingPhase(previous);
        }

        private byte[] CompletePresentationTimed(
            GpuTextureHandle texture,
            int width,
            int height,
            Scene3DShaderRenderOptions options)
        {
            var phase = options.RequireCpuReadback
                ? FrameTimingPhase.ReadbackCopy
                : (options.UseSharedPresent || HasExternalPresentTarget)
                    ? FrameTimingPhase.Present
                    : FrameTimingPhase.Submit;
            using (BeginTimingPhase(phase))
            {
                return _readback.CompletePresentation(
                    texture,
                    width,
                    height,
                    options.RequireCpuReadback,
                    options.ReuseReadbackBuffer);
            }
        }

        private void FinalizeFrameTimingBreakdown(GpuFrameProfiler? profiler)
        {
            SwitchTimingPhase(FrameTimingPhase.None);
            double tickToMs = 1000.0 / Stopwatch.Frequency;
            double prepMs = _timingPreparationTicks * tickToMs;
            double cullPackMs = _timingCullAndPackTicks * tickToMs;
            double uploadMs = _timingBufferUploadTicks * tickToMs;
            double recordMs = _timingCommandRecordTicks * tickToMs;
            double submitMs = _timingSubmitTicks * tickToMs;
            double waitMs = _timingWaitTicks * tickToMs;
            double readbackCopyMs = _timingReadbackCopyTicks * tickToMs;
            double presentMs = _timingPresentTicks * tickToMs;

            LastFrameCullAndPackMilliseconds = cullPackMs;
            LastFrameBufferUploadMilliseconds = uploadMs;
            LastFrameRecordMilliseconds = recordMs;
            LastFrameSubmitMilliseconds = submitMs;
            LastFrameReadbackCopyMilliseconds = readbackCopyMs;
            LastFramePresentMilliseconds = presentMs;

            if (profiler != null)
            {
                LastFrameWaitMilliseconds = profiler.LastRecordedWaitMilliseconds;
                LastFrameCpuCopyMilliseconds = profiler.LastRecordedCpuCopyMilliseconds;
                LastFrameSynchronousReadMilliseconds = profiler.LastRecordedSynchronousReadMilliseconds;
            }
            else
            {
                LastFrameWaitMilliseconds = waitMs;
                LastFrameCpuCopyMilliseconds = readbackCopyMs;
                LastFrameSynchronousReadMilliseconds = 0.0;
            }

            LastFrameTimingBreakdown = new SceneFrameTimingBreakdown(
                PreparationMilliseconds: prepMs,
                CullAndPackMilliseconds: cullPackMs,
                BufferUploadMilliseconds: uploadMs,
                CommandRecordMilliseconds: recordMs,
                SubmitMilliseconds: submitMs,
                WaitMilliseconds: waitMs,
                ReadbackCopyMilliseconds: readbackCopyMs,
                PresentMilliseconds: presentMs);
        }
        private GpuFrameProfiler? _gpuProfiler;
        private bool _retainCompletedGpuSamples;
        private bool _gpuPerFrameCalibration;
        internal GpuFrameMetrics? LastFrameGpuMetrics { get; private set; }

        internal void AddCullingMilliseconds(double milliseconds) =>
            LastFrameCullingMilliseconds = (LastFrameCullingMilliseconds ?? 0.0) + milliseconds;
        internal void AddInstancingMilliseconds(double milliseconds) =>
            LastFrameInstancingMilliseconds = (LastFrameInstancingMilliseconds ?? 0.0) + milliseconds;

        internal void SetRetainCompletedGpuSamples(bool retain)
        {
            _retainCompletedGpuSamples = retain;
            if (_gpuProfiler != null)
            {
                _gpuProfiler.RetainCompletedSamples = retain;
            }
        }

        internal void SetGpuPerFrameCalibration(bool enabled)
        {
            _gpuPerFrameCalibration = enabled;
            if (_gpuProfiler != null)
            {
                _gpuProfiler.PerFrameCalibration = enabled;
            }
        }

        internal int DrainCompletedGpuSamples(List<GpuFrameMetrics> destination, bool waitPending = false)
        {
            ArgumentNullException.ThrowIfNull(destination);
            if (_gpuProfiler == null)
            {
                return 0;
            }
            if (waitPending)
            {
                int before = destination.Count;
                using (_device.EnterContextScope())
                {
                    _gpuProfiler.DrainPending(destination);
                }
                return destination.Count - before;
            }
            return _gpuProfiler.DrainCompletedSamples(destination);
        }

        internal void ClearCompletedGpuSamples() => _gpuProfiler?.ClearCompletedSamples();
        internal int LastFrameCbRingMapCount { get; private set; }
        internal int LastFrameCbRingSliceCount { get; private set; }
        internal int LastFrameDrawCallCount { get; private set; }
        internal int LastFrameInstancedDrawCallCount { get; private set; }
        internal int LastFrameInstancedInstanceCount { get; private set; }
        internal int CompiledPipelineCount =>
            _pipelines.Count
            + _opaquePipelines.Count
            + _singlePassHdrpGBufferPipelines.Count
            + _transparentPipelines.Count
            + _depthOnlyPipelines.Count
            + _forwardAddPipelines.Count
            + _walkAvatarMainPipelines.Count
            + _walkAvatarOutlinePipelines.Count
            + _walkAvatarShadowPipelines.Count
            + _walkAvatarMotionPipelines.Count
            + _walkAvatarContactShadowPipelines.Count;

        private const byte ChunkFlagFallback = 1;
        private const byte ChunkFlagIncludeFragment = 2;
        private const byte ChunkFlagSkipped = 4;
        private const byte ChunkFlagInstanced = 8;

        private int[] _chunkItemIndices = new int[CbRingChunkMaxDraws];
        private int[] _chunkBatchCounts = new int[CbRingChunkMaxDraws];
        private DrawContext[] _chunkDrawContexts = new DrawContext[CbRingChunkMaxDraws];
        private DrawMatrixCache[] _chunkMatrixCaches = new DrawMatrixCache[CbRingChunkMaxDraws];
        private DrawMatrixCache[] _instancedBatchMatrixScratch = new DrawMatrixCache[512];
        private readonly byte[] _instancedCompileScratch = new byte[CbRingMaxSliceBytes];
        private byte[]? _instancedFallbackPackScratch;
        private readonly Dictionary<ShaderPreviewStage, ShaderPreviewStage> _expandedInstancedStages = new(ReferenceEqualityComparer.Instance);
        private readonly Dictionary<LegacyShaderPreviewPass, LegacyShaderPreviewPass> _expandedInstancedPasses = new(ReferenceEqualityComparer.Instance);
        private int[] _chunkFirstSlice = new int[CbRingChunkMaxDraws];
        private byte[] _chunkDrawFlags = new byte[CbRingChunkMaxDraws];
        private FallbackObjectCb[] _chunkFallbackCbs = new FallbackObjectCb[CbRingChunkMaxDraws];
        private ShadowCasterCb[] _chunkShadowCbs = new ShadowCasterCb[CbRingChunkMaxDraws];
        private CbRingSlice[] _chunkSlices = new CbRingSlice[CbRingChunkMaxDraws * 4];

        private void EnsureChunkCapacity(int requiredCount)
        {
            if (requiredCount <= _chunkItemIndices.Length)
            {
                return;
            }
            int newCap = GrowCapacity(_chunkItemIndices.Length, requiredCount, CbRingChunkMaxDraws);
            Array.Resize(ref _chunkItemIndices, newCap);
            Array.Resize(ref _chunkBatchCounts, newCap);
            Array.Resize(ref _chunkDrawContexts, newCap);
            Array.Resize(ref _chunkMatrixCaches, newCap);
            Array.Resize(ref _chunkFirstSlice, newCap);
            Array.Resize(ref _chunkDrawFlags, newCap);
            Array.Resize(ref _chunkFallbackCbs, newCap);
            Array.Resize(ref _chunkShadowCbs, newCap);
            Array.Resize(ref _chunkMdiCmdOffsets, newCap);
            Array.Resize(ref _chunkMdiCmdCounts, newCap);
            Array.Resize(ref _chunkMdiDrawBases, newCap);
        }
        private int _chunkSliceCount;
        private SharedPerDrawBufferEntry?[] _packSeenShared = new SharedPerDrawBufferEntry?[16];
        private CbRingSlice[] _packSeenSlices = new CbRingSlice[16];

        private readonly Dictionary<PassCacheKey, SceneGpuPass> _passes = new();
        private readonly Dictionary<LegacyShaderPreviewPass, SceneGpuPass> _depthPassMeta = new();
        private readonly Dictionary<PipelineCacheKey, GpuGraphicsPipelineHandle> _pipelines = new();
        private readonly HashSet<PipelineCacheKey> _deviceLifetimePipelineKeys = new();
        private readonly Dictionary<int, int> _pipelineSortIds = new();
        private int _nextPipelineSortId = 1;
        private int _inBackgroundPrecompile;
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ColorTargetFormatsKey ColorTargetFormats, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _opaquePipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ColorTargetFormatsKey ColorTargetFormats, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _singlePassHdrpGBufferPipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ColorTargetFormatsKey ColorTargetFormats, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _transparentPipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ColorTargetFormatsKey ColorTargetFormats, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _depthOnlyPipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ColorTargetFormatsKey ColorTargetFormats, bool FrontCcw, PreviewVertexLayoutKind Layout, bool TransparentAlphaAdd), GpuGraphicsPipelineHandle> _forwardAddPipelines = new();
        private readonly Dictionary<(int Length, ShaderContentDigest Digest), GpuBufferHandle> _sharedStaticConstantBuffers = new();
        private GpuBufferHandle _defaultVertexStreamBuffer;
        private sealed class InlineSamplerCache
        {
            private readonly Dictionary<(int Filter, int Wrap, bool Comparison), GpuSamplerHandle> _legacy = new();
            private readonly Dictionary<(int Filter, int Wrap, bool Comparison, ShaderPreviewDepth ComparisonFunc, bool BorderZero), GpuSamplerHandle> _detailed = new();

            public bool TryGetValue((int Filter, int Wrap, bool Comparison) key, out GpuSamplerHandle value) =>
                _legacy.TryGetValue(key, out value);

            public void Add((int Filter, int Wrap, bool Comparison) key, GpuSamplerHandle value) =>
                _legacy.Add(key, value);

            public bool TryGetValue((int Filter, int Wrap, bool Comparison, ShaderPreviewDepth ComparisonFunc, bool BorderZero) key, out GpuSamplerHandle value) =>
                _detailed.TryGetValue(key, out value);

            public void Add((int Filter, int Wrap, bool Comparison, ShaderPreviewDepth ComparisonFunc, bool BorderZero) key, GpuSamplerHandle value) =>
                _detailed.Add(key, value);

            public IEnumerable<GpuSamplerHandle> Values
            {
                get
                {
                    foreach (var sampler in _legacy.Values)
                    {
                        yield return sampler;
                    }
                    foreach (var sampler in _detailed.Values)
                    {
                        yield return sampler;
                    }
                }
            }

            public void Clear()
            {
                _legacy.Clear();
                _detailed.Clear();
            }
        }

        private readonly InlineSamplerCache _inlineSamplers = new();
        private readonly Dictionary<string, GpuBufferHandle> _namedStructuredBuffers = new(StringComparer.Ordinal);
        private readonly Dictionary<int, GpuBufferHandle> _defaultStructuredBuffers = new();
        private readonly Dictionary<SharedPerFrameBufferKey, SharedPerFrameBufferEntry> _sharedPerFrameBuffers = new();
        private readonly Dictionary<SharedPerDrawBucketKey, List<SharedPerDrawBufferEntry>> _sharedPerDrawBuffers = new();
        private readonly Dictionary<SharedPerFrameBufferKey, SharedShadowLayerBufferGroup> _sharedShadowLayerGroups = new();
        private readonly Dictionary<(ShaderPreviewProgramKind Stage, int Slot, int ByteSize), GpuBufferHandle> _sharedDynamicPerDrawBuffers = new();
        private readonly Dictionary<string, SharedFrameValuesEntry> _sharedFrameValues = new(StringComparer.Ordinal);
        private readonly Dictionary<string, NumericsVector4> _probeFrameValuesScratch = new(64, StringComparer.Ordinal);
        private readonly Dictionary<string, NumericsVector4> _sharedShadowCasterFrameValues = new(16, StringComparer.Ordinal);
        private readonly Dictionary<int, CachedPerObjectLightIndices> _perObjectLightIndicesCache = new();
        private Scene3DLightInfo[]? _cachedAdditionalLightsSource;
        private int _cachedAdditionalLightsProbeCount = -1;
        private ForwardPlusClusterCamera? _cachedAdditionalLightsClusterCamera;
        private ProbeAtlas? _cachedAdditionalLightsClusterAtlas;
        private PackedUrpAdditionalLights? _cachedPackedAdditionalLinear;
        private PackedUrpAdditionalLights? _cachedPackedAdditionalGamma;
        private long _packedAdditionalGeneration;
        private long _drawSeq;
        private static readonly ShaderPreviewTextureDimension[] ResidentStubProbeDimensions =
        [
            ShaderPreviewTextureDimension.Texture2D,
            ShaderPreviewTextureDimension.Cube,
            ShaderPreviewTextureDimension.Texture2DArray,
            ShaderPreviewTextureDimension.Texture3D,
            ShaderPreviewTextureDimension.TextureCubeArray
        ];

        private readonly ConditionalWeakTable<ShaderPreviewTexture, UploadedTextureRefEntry> _texturesByReference = new();
        private readonly Dictionary<SharedTextureKey, ShaderPreviewRenderer.GpuTexture> _sharedTextures = new();
        private readonly ConcurrentDictionary<(string AssetCacheKey, bool Srgb, ShaderPreviewTextureDimension Dimension), ShaderPreviewTexture> _residentTextureStubs = new();
        private readonly SceneFrameTargets _frameTargets;
        private readonly List<Scene3DShaderDraw> _visibleScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueLinearScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _builtinDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _hdrpDeferredScratch = new();
        private readonly List<Scene3DShaderDraw> _urpPostDeferredAddScratch = new();
        private readonly List<Scene3DShaderDraw> _opaqueGammaScratch = new();
        private readonly List<Scene3DShaderDraw> _transparentScratch = new();
        private readonly List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> _drawnTransparentsScratch = new();
        private readonly List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> _drawnUnblendedTransparentsScratch = new();
        private readonly List<(Scene3DShaderDraw Item, SceneMaterial Material, CompiledPass Pass)> _drawnBlendedTransparentsScratch = new();
        private readonly List<(float Score, int OriginalIndex, Scene3DLightInfo Light)> _forwardAddSortScratch = new();
        private readonly HashSet<(int MaterialKey, string PassName)> _warnedPassErrors = new();
        private ShaderPreviewRenderer.GpuTexture _defaultSpotCookieTex;
        private ShaderPreviewRenderer.GpuTexture _defaultPointLightLutTex;
        private ShaderPreviewRenderer.GpuTexture _builtinDepthNormalsFallbackTex;
        private bool _warnedMissingDepthNormals;
        private readonly Comparison<Scene3DShaderDraw> _transparentSortComparison;
        private readonly SceneFrameContext _frameContext = new();
        private bool _linearMaterials;
        private bool _linearTargets => _frameTargets.Linear;
        private bool _depthTargetHasStencil => _frameTargets.HasStencil;
        private int _stencilMaterialCount;
        internal bool LastDepthTargetHasStencil => _depthTargetHasStencil;
        private volatile bool _disposed;
        private long _frameId;
        private float _lastFrameTime;
        private bool _hasLastFrameTime;
        private AdvancedPostFxVolumeStack? _advancedPostFxStack;
        private EvaluatedAdvancedPostFxState? _advancedPostFxOverride;
        private NumericsMatrix4x4 _prevFrameViewProj;
        private NumericsVector3 _prevFrameEye;
        private bool _hasPrevFrameViewProj;
        private GpuTextureHandle _target, _depthTexture, _transparentDepthTexture;
        private ShaderPreviewRenderer.GpuTexture _opaqueCopy, _depthCopy;
        private GpuTextureHandle _depthArrayCopy => _frameTargets.DepthArrayCopy;
        private readonly HashSet<DynamicTextureKind> _decalInputs = new();
        private readonly Dictionary<DynamicTextureKind, GpuTextureHandle> _decalTargets = new();
        private GpuGraphicsPipelineHandle _skyPipeline;
        private GpuGraphicsPipelineHandle _skyDepthPipeline;
        private GpuBufferHandle _skyVertexBuffer, _skyIndexBuffer, _skyConstantBuffer;
        private bool _skyInitialized;

        // Reuse the geometry attachments between pipeline-specific lighting passes.
        private GpuTextureHandle _gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3;
        private int _gbufferWidth, _gbufferHeight;
        private GpuGraphicsPipelineHandle _gbufferResolvePipeline;
        private GpuGraphicsPipelineHandle _builtinGbufferResolvePipeline;
        private GpuBufferHandle _gbufferResolveCb;
        private GpuBufferHandle _builtinGbufferResolveCb;
        private GpuGraphicsPipelineHandle _hdrpResolvePipeline;
        private GpuBufferHandle _hdrpResolveCb;
        private GpuSamplerHandle _gbufferResolveSampler;
        private bool _gbufferResolveInitialized;

        // Dynamic mutable Forward+ structured buffers (lazily allocated per shader-declared LightData stride: 80B / 84B / etc.)
        private sealed class DynamicAdditionalLightsBufferEntry
        {
            public GpuBufferHandle Handle;
            public int ByteLen;
            public long LastUpdatedGeneration = -1;
            public PackedUrpAdditionalLights? LastUpdatedPacked;
        }
        private readonly Dictionary<(int Stride, bool IsLinear), DynamicAdditionalLightsBufferEntry> _dynamicAdditionalLightsByStride = new();
        private GpuBufferHandle _dynamicForwardPlusZBinSb;
        private int _dynamicForwardPlusZBinSbByteLen;
        private GpuBufferHandle _dynamicForwardPlusTileSb;
        private int _dynamicForwardPlusTileSbByteLen;
        private GpuBufferHandle _dynamicForwardPlusZBinSb4;
        private int _dynamicForwardPlusZBinSb4ByteLen;
        private GpuBufferHandle _dynamicForwardPlusTileSb4;
        private int _dynamicForwardPlusTileSb4ByteLen;

        private sealed class UploadedTextureRefEntry
        {
            public bool HasDirect;
            public ShaderPreviewRenderer.GpuTexture Direct;
            public bool HasGenerateMips;
            public ShaderPreviewRenderer.GpuTexture GenerateMips;
        }

        public SceneRenderer()
            : this(ShaderPreviewRendererFactory.Default.CreateDevice(), enableSharedPresent: false)
        {
        }

        public SceneRenderer(long? preferredAdapterLuid, bool enableSharedPresent = false, bool singleThreaded = false)
            : this(ShaderPreviewRendererFactory.Default.CreateDevice(preferredAdapterLuid, singleThreaded), enableSharedPresent)
        {
        }

        public SceneRenderer(IShaderPreviewDevice device)
            : this(device, enableSharedPresent: false)
        {
        }

        public SceneRenderer(IShaderPreviewDevice device, bool enableSharedPresent)
        {
            ArgumentNullException.ThrowIfNull(device);
            _device = device;
            _bufferRangeWriter = device.BackendKind == ShaderPreviewBackendKind.Vulkan && device.Capabilities.SupportsBufferRangeUpdate
                ? device.BufferRangeWriter : null;
            _sharedPresentRequested = enableSharedPresent;
            _presentTargets = new ScenePresentTargets(device);
            _readback = new SceneFrameReadback(device);
            _frameTargets = new SceneFrameTargets(device);
            // A device may use optional default interface implementations. Inspect
            // its implementation map once at construction, never during a frame.
            var deviceMethods = device.GetType().GetInterfaceMap(typeof(IShaderPreviewDevice));
            _deviceSupportsSplitStreams = ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.SetVertexStreams), expectedParameterCount: 2);
            _deviceSupportsCbRing = device.Capabilities.SupportsConstantBufferRange
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.MapDynamicBuffer))
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.UnmapDynamicBuffer))
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.SetConstantBufferRange));
            _deviceSupportsInstancedDrawing = device.Capabilities.SupportsInstancedDrawing
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.DrawIndexedInstanced));
            _deviceSupportsIndirectDrawing = device.Capabilities.SupportsIndirectDrawing
                && device.Capabilities.SupportsCompute
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.DrawIndexedInstancedIndirect))
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.CreateIndirectArgumentsBuffer))
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.SetTextureMip))
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.SetComputeOutputMip));
            _deviceSupportsIndex16 = device.Capabilities.SupportsIndex16;
            _deviceSupportsIndexBufferOffset = device.Capabilities.SupportsIndexBufferOffset
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.SetGeometry), expectedParameterCount: 5)
                && ImplementsDeviceMethod(in deviceMethods, nameof(IShaderPreviewDevice.SetVertexStreams), expectedParameterCount: 3);
            Array.Fill(_materialDirectSlots, -1);
            Array.Fill(_meshDirectSlots, -1);
            InitFallbackDenseTables();
            _decalSortComparison = CompareDecals;
            _transparentSortComparison = (a, b) =>
                CompareTransparentDraws(in a, GetDrawRenderQueue(in a), in b, GetDrawRenderQueue(in b));
        }

        private BitsetReadOnlySet AcquireRenderedSet()
        {
            int idx = _renderedSetRingCursor;
            _renderedSetRingCursor = (idx + 1) & 3;
            var set = _renderedSetRing[idx];
            set.Reset();
            return set;
        }

        public string BackendName => _device.BackendName;

        public ShaderPreviewBackendKind BackendKind => _device.BackendKind;

        public bool SupportsSharedPresent => _sharedPresentRequested &&
            (_device.BackendKind == ShaderPreviewBackendKind.Direct3D11 || _device is OpenGlPreviewDevice { SharesViewport: true });

        internal bool HasExternalPresentTarget => _presentTargets.HasExternalPresentTarget;
        internal void SetExternalPresentTarget(GpuTextureHandle target) => _presentTargets.SetExternalPresentTarget(target);
        internal void ClearExternalPresentTarget() => _presentTargets.ClearExternalPresentTarget();
        internal GpuTextureHandle ExternalPresentTarget => _presentTargets.ExternalPresentTarget;

        internal bool ForceMonolithicVertexLayout { get; set; }
        internal bool ForceHdrpDepthPrepass { get; set; }
        internal bool ForceDisableCbRingBuffer { get; set; }
        internal bool ForceDisableShadowCache { get; set; }
        internal bool ForceBruteForceShadowCulling { get; set; }
        internal bool ForceDisableInstancing { get; set; }
        internal bool ForceDisableIndex16 { get; set; }
        internal bool UsesSplitVertexStreams => _deviceSupportsSplitStreams && !ForceMonolithicVertexLayout;
        internal bool UsesCbRingBuffer => _deviceSupportsCbRing && !ForceDisableCbRingBuffer;
        internal bool UsesInstancedDrawing => _deviceSupportsInstancedDrawing && !ForceDisableInstancing;
        internal bool UsesIndex16Buffers => _deviceSupportsIndex16 && !ForceDisableIndex16;
        internal bool UsesIndexBufferOffsets => _deviceSupportsIndexBufferOffset;

        internal void SetAdvancedPostFxStack(AdvancedPostFxVolumeStack? stack)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _advancedPostFxStack = stack;
        }

        internal void SetAdvancedPostFxState(EvaluatedAdvancedPostFxState? state)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _advancedPostFxOverride = state;
        }

        internal void ResetMotionBlurHistory()
        {
            _hasPrevFrameViewProj = false;
        }

        private static bool ImplementsDeviceMethod(in System.Reflection.InterfaceMapping map, string methodName, int expectedParameterCount = -1)
        {
            for (int i = 0; i < map.InterfaceMethods.Length; i++)
            {
                var ifaceMethod = map.InterfaceMethods[i];
                if (ifaceMethod.Name == methodName
                    && (expectedParameterCount < 0 || ifaceMethod.GetParameters().Length == expectedParameterCount))
                {
                    if (map.TargetMethods[i].DeclaringType != typeof(IShaderPreviewDevice))
                    {
                        return true;
                    }
                    if (expectedParameterCount >= 0)
                    {
                        return false;
                    }
                }
            }
            return false;
        }

        public Scene3DShaderFrame Render(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting = null,
            float? cameraNear = null,
            float? cameraFar = null) =>
            RenderCore(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar,
                Scene3DShaderRenderOptions.LegacyDefault, drawListRevision: null);

        public Scene3DShaderFrame Render(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DShaderRenderOptions options,
            Scene3DEffectiveLighting? sceneLighting = null,
            float? cameraNear = null,
            float? cameraFar = null) =>
            RenderCore(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options, drawListRevision: null);

        public Scene3DShaderFrame Render(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DShaderRenderOptions options,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            long drawListRevision) =>
            RenderCore(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options, drawListRevision);

        private Scene3DShaderFrame RenderCore(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options,
            long? drawListRevision)
        {
            LastFrameGpuMetrics = null;
            long start = Stopwatch.GetTimestamp();
            try
            {
                return RenderCoreUnmeasured(draws, view, projection, eye, width, height, time, token,
                    sceneLighting, cameraNear, cameraFar, options, drawListRevision);
            }
            catch (Exception error) when (_device is D3D12PreviewDevice d3d12 &&
                SceneRenderFailure.FindDeviceError(error) is { } failure)
            {
                d3d12.RejectIncompleteScene(failure);
                throw;
            }
            finally
            {
                if (_device is OpenGlPreviewDevice) ClearExternalPresentTarget();
                LastFrameCpuMilliseconds = (Stopwatch.GetTimestamp() - start) * 1000.0 / Stopwatch.Frequency;
                var perfHub = PerformanceMetricsHub.Default;
                if (perfHub.IsDetailedCollectionEnabled)
                {
                    double? gpuFrameMs = LastFrameGpuMetrics is { HasFreshTimestamps: true } gpu
                        ? gpu.DrawMilliseconds + gpu.PostProcessingMilliseconds + gpu.OutputMilliseconds
                        : null;
                    perfHub.RecordFrameTime(
                        backendName: _device.BackendName,
                        totalMs: LastFrameCpuMilliseconds,
                        preparationMs: LastFramePreparationMilliseconds,
                        drawMs: LastFrameDrawMilliseconds,
                        postProcessingMs: LastFramePostProcessingMilliseconds,
                        finalCopyMs: LastFrameFinalCopyMilliseconds,
                        gpuFrameMs: gpuFrameMs);
                }
            }
        }

        private Scene3DShaderFrame RenderCoreUnmeasured(
            IReadOnlyList<Scene3DShaderDraw> draws,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            NumericsVector3 eye,
            int width,
            int height,
            float time,
            CancellationToken token,
            Scene3DEffectiveLighting? sceneLighting,
            float? cameraNear,
            float? cameraFar,
            Scene3DShaderRenderOptions options,
            long? drawListRevision)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            token.ThrowIfCancellationRequested();
            _renderCallSeq++;
            LastFrameCbRingMapCount = 0;
            LastFrameSurfaceMaps = 0;
            LastFramePackedSurfaces = 0;
            LastFrameReusedMdiMaterials = 0;
            LastFrameReusedMdiTextureIndices = 0;
            LastFrameCbRingSliceCount = 0;
            LastFrameDrawCallCount = 0;
            LastFrameInstancedDrawCallCount = 0;
            LastFrameInstancedInstanceCount = 0;
            LastFramePreparationMilliseconds = 0;
            LastFrameMaterialPrepMilliseconds = 0;
            LastFrameSortAndBatchMilliseconds = 0;
            LastFrameCullingMilliseconds = null;
            LastFrameInstancingMilliseconds = null;
            LastFrameDrawMilliseconds = 0;
            LastFramePostProcessingMilliseconds = 0;
            LastFrameFinalCopyMilliseconds = 0;
            LastFrameRecordMilliseconds = 0;
            LastFrameSubmitMilliseconds = 0;
            LastFrameWaitMilliseconds = 0;
            LastFramePresentMilliseconds = 0;
            LastFrameCpuCopyMilliseconds = 0;
            LastFrameSynchronousReadMilliseconds = 0;
            LastFrameCullAndPackMilliseconds = 0;
            LastFrameBufferUploadMilliseconds = 0;
            LastFrameReadbackCopyMilliseconds = 0;
            LastFrameTimingBreakdown = default;
            ResetFrameTimingAccumulators();
            LastFrameId = 0;
            LastFrameHdrpNormalBufferBuilt = false;
            LastFrameHdrpDepthPyramidBuilt = false;
            LastFrameHdrpColorPyramidBuilt = false;
            LastFrameHdrpDepthPrepassCount = 0;
            LastFrameHdrpSsrSharedColorPyramid = false;
            LastFrameHdrpSsrSharedDepthLevels = 0;
            LastFrameHdrpAuxiliaryPassCount = 0;
            LastFrameHdrpAuxiliaryCpuMilliseconds = 0;
            LastFrameDynamicAdditionalLightsUploadCount = 0;
            LastFrameForwardPlusUploadCount = 0;
            LastFrameUrpDepthNormalsUsedCbRing = false;
            LastFrameUnifiedDrawListCacheMode = UnifiedDrawListCacheMode.FullRebuild;
            LastFrameUsedIncrementalSceneUpdate = false;
            MarkTargetColorMutated();
            if (options.MeasureGpuTime && (!options.UnifiedMode || options.UseSharedPresent || HasExternalPresentTarget))
                throw new NotSupportedException("GPU measurements require a unified offscreen frame.");
            if (options.UseSharedPresent && !HasExternalPresentTarget &&
                _device.BackendKind != ShaderPreviewBackendKind.Direct3D11 &&
                _device is not OpenGlPreviewDevice { SharesViewport: true })
                throw new NotSupportedException($"{_device.BackendName} requires a shared viewport target for presentation.");
            LastGpuHiZBuildActive = false;
            LastIndirectDrawCount = 0;
            LastGpuPhase2RescueDispatched = false;
            LastFrameAdvancedPostFxPassCount = 0;
            LastFramePlanarReflectionActive = false;
            LastFrameVolumetricFogActive = false;
            LastFrameVolumetricFogUsedCompute = false;
            LastFrameSsrActive = false;
            LastSsrSceneInputs = default;
            LastFrameApvActive = false;
            _hdrpAoReadyLastFrame = false;
            _urpAoReadyLastFrame = false;
            HasUnconvergedTemporalState = false;

            FlushDeferredTextureAndBindlessCleanup();
            try
            {
                using (BeginFrameResidencyScope())
                {
                    AdvanceResidencyFrame();
                    if (!options.UnifiedMode)
                    {
                        InvalidateGpuOcclusionHistory();
                        InvalidateUnifiedDrawListCache();
                        return RenderLegacyOverlay(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options);
                    }

                    return RenderUnifiedScene(draws, view, projection, eye, width, height, time, token, sceneLighting, cameraNear, cameraFar, options, drawListRevision);
                }
            }
            finally
            {
                FlushDeferredTextureAndBindlessCleanup();
            }
        }

        private readonly struct FrameMeasurement(GpuFrameProfiler? profiler) : IDisposable
        {
            public void Dispose() => profiler?.Abort();
        }
    }
}
