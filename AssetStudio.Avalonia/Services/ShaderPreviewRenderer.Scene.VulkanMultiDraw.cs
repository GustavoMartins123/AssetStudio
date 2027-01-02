#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Intrinsics;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private const byte ChunkFlagVulkanMdi = 16;
        private const byte ChunkFlagVulkanBindless = 32;
        private const byte ChunkFlagVulkanMdiExtended = 64;
        private const byte ChunkFlagVulkanMdiStatic = 128;
        private const int VulkanBindlessSet1Slot0 = 1 << 16;

        [StructLayout(LayoutKind.Sequential)]
        private struct FallbackMdiDrawData
        {
            public const int SizeInBytes = 272;

            public FallbackObjectCb ObjectCb;
            public uint BaseMapIdx;
            public uint NormalMapIdx;
            public uint MaskMapIdx;
            public uint EmissionMapIdx;
            public uint LightmapIdx;
            public uint LightmapDirIdx;
            public uint ShadowMaskIdx;
            public uint Pad;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct FallbackMdiExtendedDrawData
        {
            public const int SizeInBytes = 464;

            public FallbackObjectCb ObjectCb;
            public uint BaseMapIdx;
            public uint NormalMapIdx;
            public uint MaskMapIdx;
            public uint EmissionMapIdx;
            public uint LightmapIdx;
            public uint LightmapDirIdx;
            public uint ShadowMaskIdx;
            public uint DetailAlbedoMapIdx;
            public uint DetailNormalMapIdx;
            public uint HeightMapIdx;
            public uint Pad0;
            public uint Pad1;
            public FallbackExtendedCb ExtendedCb;
        }

        private readonly record struct VulkanMdiPipelineKey(
            FallbackPbrPipelineStateKey State,
            bool FrontCcw,
            PreviewVertexLayoutKind Layout,
            PbrPass Pass,
            bool Ssr,
            bool Extended,
            ShaderPreviewStencil? Stencil);

        private readonly record struct DirectMdiBypassCommand(
            uint DrawDataBase,
            int IndexCount,
            int InstanceCount,
            int StartIndex,
            int BaseVertex);

        private struct PersistentMdiItemSlot
        {
            public int DrawSlot;
            public int RunIndex;
            public bool IsExtended;
            public bool IsMirrored;
            public bool IsBindless;
            public NumericsMatrix4x4 WorldUnity;
            public NumericsVector3 WorldCenterUnity;
            public NumericsVector3 WorldBoundsExtentUnity;
            public NumericsVector4 LightmapScaleOffset;
        }

        private bool UsesD3D12RootConstantMdi => _device.BackendKind == ShaderPreviewBackendKind.Direct3D12;
        private bool UsesDeviceGlobalBindlessIndices => _device is D3D12PreviewDevice { BindlessEnabled: true };
        private int FallbackMdiCmdUIntStride => UsesD3D12RootConstantMdi ? D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride : 5;
        private int FallbackMdiCmdByteStride => UsesD3D12RootConstantMdi ? D3D12GpuDrivenShaders.FallbackMdiCommandByteStride : 20;

        private bool CanUseFallbackMdiForMaterial(SceneFrameContext frameCtx, FallbackSceneMaterial material) =>
            !UsesD3D12RootConstantMdi || !UsesHdrpLit(frameCtx, material);

        // Bindless + Multi-Draw Indirect state (disposed via DisposeVulkanMdiResources)
        private readonly Dictionary<bool, byte[]> _vkFallbackMdiVsSpirV = new();
        private readonly Dictionary<(PbrPass Pass, bool Bindless, bool Extended), byte[]> _vkFallbackMdiPsSpirV = new();
        private readonly Dictionary<VulkanMdiPipelineKey, GpuGraphicsPipelineHandle> _vkFallbackMdiBindlessPipelines = new();
        private readonly Dictionary<VulkanMdiPipelineKey, GpuGraphicsPipelineHandle> _vkFallbackMdiNonBindlessPipelines = new();
        private readonly Dictionary<bool, byte[]> _d3d12FallbackMdiVsDxil = new();
        private readonly Dictionary<(bool Bindless, bool Extended), byte[]> _d3d12FallbackMdiPsDxil = new();
        private readonly Dictionary<VulkanMdiPipelineKey, GpuGraphicsPipelineHandle> _d3d12FallbackMdiBindlessPipelines = new();
        private readonly Dictionary<VulkanMdiPipelineKey, GpuGraphicsPipelineHandle> _d3d12FallbackMdiNonBindlessPipelines = new();
        private readonly Dictionary<ShaderContentDigest, ShaderPreviewStage?> _d3d12MdiPatchedVsCache = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ColorTargetFormatsKey ColorTargetFormats, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _d3d12MdiOpaquePipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ColorTargetFormatsKey ColorTargetFormats, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _d3d12MdiSinglePassHdrpGBufferPipelines = new();
        private readonly Dictionary<(LegacyShaderPreviewPass Pass, ShaderPreviewCull Cull, bool FrontCcw, PreviewVertexLayoutKind Layout), GpuGraphicsPipelineHandle> _d3d12MdiRealShadowCasterPipelines = new();
        private GpuBufferHandle _d3d12InstanceIdBuffer;
        private int _d3d12InstanceIdCapacity;
        private readonly Dictionary<GpuTextureHandle, uint> _vkBindlessSlotByHandle = new();
        private readonly List<GpuTextureHandle> _vkBindlessSlots = new();
        private readonly Queue<(uint Slot, long RetiredSeq)> _vkBindlessRetiredSlots = new();
        private GpuTextureHandle[] _vkBindlessBindScratch = Array.Empty<GpuTextureHandle>();
        private int _vkBindlessPipelineCapacity;
        private int _vkBindlessLastBoundCount = -1;
        private long _vkBindlessLastBoundSeq = -1;
        private long _vkBindlessMutationVersion;

        // Persistent cross-frame GPU-resident scene buffers with incremental dirty-range updates
        private readonly record struct StaticVulkanMdiCacheKey(
            long UnifiedCacheVersion,
            ulong ResourceRevision,
            ulong EnvironmentResourceRevision,
            long BindlessMutationVersion,
            int ListKind,
            bool UseBindless,
            bool AllowInstancing,
            bool ShadowActive,
            bool UseBuiltInStandard,
            bool HasHdrpLitDraws,
            bool HdrpLitContactShadows,
            bool HdrpLitSsr,
            bool IsHdrpScene,
            int ActiveFogMode,
            int DefaultSpecCubeId,
            NumericsVector4 DefaultSpecCubeHdrFallback,
            NumericsVector4 DefaultSpecCubeHdrLinear,
            int HdrpSceneReflectionId,
            NumericsVector4 HdrpSceneReflectionParams,
            int ReflectionProbeCount,
            int LightmapCount,
            int MainLightHash,
            int DrawListCount);

        private readonly record struct StaticVulkanMdiRun(
            int FirstItemIndex,
            int BatchCount,
            int CmdOffset,
            int CmdCount,
            bool IsBindless,
            bool IsExtended,
            bool IsMirrored,
            DrawContext DrawCtx,
            DirectMdiBypassCommand? SingleDirectCmd = null);

        private readonly record struct StaticVulkanCullMdiRun(
            int FirstItemIndex,
            int BatchCount,
            int MdiInstanceStart,
            int MdiOutCmdBase,
            int MdiGroupCounterSlot,
            bool IsBindless,
            bool IsExtended,
            bool IsMirrored,
            DrawContext DrawCtx);

        private StaticVulkanMdiCacheKey _vkStaticMdiKey;
        private bool _vkStaticMdiValid;
        private GpuBufferHandle _vkStaticMdiStdBuffer;
        private GpuBufferHandle _vkStaticMdiExtBuffer;
        private GpuIndirectBufferHandle _vkStaticMdiIndirectBuffer;
        private readonly List<StaticVulkanMdiRun> _vkStaticMdiRuns = new();
        private FallbackMdiDrawData[] _persistentMdiStdMirror = Array.Empty<FallbackMdiDrawData>();
        private FallbackMdiExtendedDrawData[] _persistentMdiExtMirror = Array.Empty<FallbackMdiExtendedDrawData>();
        private PersistentMdiItemSlot[] _persistentMdiItemSlots = Array.Empty<PersistentMdiItemSlot>();
        private int _persistentMdiItemCount;
        private long _persistentMdiTotalBytes;
        private long _persistentMdiSyncedTransformSeq = -1;

        private StaticVulkanMdiCacheKey _vkStaticCullMdiKey;
        private bool _vkStaticCullMdiValid;
        private GpuBufferHandle _vkStaticCullStdBuffer;
        private GpuBufferHandle _vkStaticCullExtBuffer;
        private GpuBufferHandle _vkStaticCullTemplateBuffer;
        private GpuBufferHandle _vkStaticCullInstancesBuffer;
        private GpuBufferHandle _vkStaticCullBatchesBuffer;
        private bool _vkStaticCullInstancesValid;
        private readonly List<StaticVulkanCullMdiRun> _vkStaticCullMdiRuns = new();
        private readonly List<GpuCullBatchRecord> _vkStaticCullBatchRecords = new();
        private FallbackMdiDrawData[] _persistentCullStdMirror = Array.Empty<FallbackMdiDrawData>();
        private FallbackMdiExtendedDrawData[] _persistentCullExtMirror = Array.Empty<FallbackMdiExtendedDrawData>();
        private GpuCullInstanceInput[] _persistentCullInstancesMirror = Array.Empty<GpuCullInstanceInput>();
        private PersistentMdiItemSlot[] _persistentCullItemSlots = Array.Empty<PersistentMdiItemSlot>();
        private int _persistentCullItemCount;
        private int _persistentCullInstanceCount;
        private int _persistentCullBatchCount;
        private int _persistentCullMdiOutCmds;
        private int _persistentCullMdiGroupCount;
        private int _persistentCullRingNeededBytes;
        private long _persistentCullTotalBytes;
        private long _persistentCullSyncedTransformSeq = -1;

        private readonly List<int> _dirtyStdSlotsScratch = new();
        private readonly List<int> _dirtyExtSlotsScratch = new();
        private readonly List<int> _dirtyCullInstanceSlotsScratch = new();
        private readonly List<(int StartSlot, int Count)> _mdiUploadRangesScratch = new();
        private const int MdiSparseCoalesceGapBytes = 2048;

        // Reusable per-frame MDI SSBO & indirect command arenas (zero mid-frame flushes)
        private GpuBufferHandle _vkMdiDrawDataBuffer;
        private int _vkMdiDrawCapacity;
        private int _vkMdiDrawCursor;
        private GpuBufferHandle _vkMdiExtendedDrawDataBuffer;
        private int _vkMdiExtDrawCapacity;
        private int _vkMdiExtDrawCursor;
        private GpuIndirectBufferHandle _vkMdiIndirectBuffer;
        private int _vkMdiCmdCapacity;
        private int _vkMdiCmdCursor;
        private (GpuIndirectBufferHandle Buffer, int Count) _residentVulkanCommands;
        private GpuIndirectBufferHandle _d3d12MdiIndirectBuffer;
        private int _d3d12MdiCmdCapacity;
        private int _d3d12MdiCmdCursor;
        private long _vkMdiArenaFrameSeq = -1;

        private FallbackMdiDrawData[] _cpuFallbackMdiDraws = Array.Empty<FallbackMdiDrawData>();
        private FallbackMdiExtendedDrawData[] _cpuFallbackMdiExtendedDraws = Array.Empty<FallbackMdiExtendedDrawData>();
        private uint[] _cpuMdiCommands = Array.Empty<uint>();
        private uint[] _cpuD3d12MdiCommands = Array.Empty<uint>();
        private int[] _chunkMdiCmdOffsets = new int[CbRingChunkMaxDraws];
        private int[] _chunkMdiCmdCounts = new int[CbRingChunkMaxDraws];
        private int[] _chunkMdiDrawBases = new int[CbRingChunkMaxDraws];

        // Per-frame MDI/Bindless/GPU-driven telemetry (auto-reset on _renderCallSeq change without touching Scene.cs)
        private long _vkMdiTelemetrySeq = -1;
        private int _lastFrameMdiCallCount;
        private int _lastFrameMdiDrawCount;
        private int _lastFrameMdiCommandCount;
        private int _lastFrameDirectDrawBypassCount;
        private int _lastFrameGpuCompactionDispatches;
        private double _lastFrameHiZBuildMilliseconds;
        private double _lastFrameGpuCullMilliseconds;
        private double _lastFrameGpuCompactionMilliseconds;
        private long _lastFramePersistentSceneUploadBytes;
        private long _lastFramePersistentSceneFullBytes;
        private int _lastFramePersistentSceneDirtyDraws;
        private int _lastFramePersistentSceneDirtyRanges;
        private bool _lastFramePersistentSceneHit;
        private bool _lastFramePersistentSceneIncrementalUpdate;
        private bool _lastFrameGpuOcclusionAdaptiveBypassed;
        private bool _lastFrameBindlessActive;
        internal bool RebuildVulkanMdiMaterialsOnTransform { get; set; }
        internal int LastFrameReusedMdiMaterials { get; private set; }
        internal long LastFrameReusedMdiTextureIndices { get; private set; }
        private bool _lastFrameMdiCountActive;

        internal int LastFrameMdiCallCount => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameMdiCallCount : 0;
        internal int LastFrameMdiDrawCount => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameMdiDrawCount : 0;
        internal int LastFrameMdiCommandCount => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameMdiCommandCount : 0;
        internal int LastFrameDirectDrawBypassCount => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameDirectDrawBypassCount : 0;
        internal int LastFrameGpuCompactionDispatches => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameGpuCompactionDispatches : 0;
        internal double LastFrameHiZBuildMilliseconds => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameHiZBuildMilliseconds : 0.0;
        internal double LastFrameGpuCullMilliseconds => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameGpuCullMilliseconds : 0.0;
        internal double LastFrameGpuCompactionMilliseconds => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFrameGpuCompactionMilliseconds : 0.0;
        internal long LastFramePersistentSceneUploadBytes => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFramePersistentSceneUploadBytes : 0L;
        internal long LastFramePersistentSceneFullBytes => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFramePersistentSceneFullBytes : 0L;
        internal int LastFramePersistentSceneDirtyDraws => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFramePersistentSceneDirtyDraws : 0;
        internal int LastFramePersistentSceneDirtyRanges => _vkMdiTelemetrySeq == _renderCallSeq ? _lastFramePersistentSceneDirtyRanges : 0;
        internal bool LastFramePersistentSceneHit => _vkMdiTelemetrySeq == _renderCallSeq && _lastFramePersistentSceneHit;
        internal bool LastFramePersistentSceneIncrementalUpdate => _vkMdiTelemetrySeq == _renderCallSeq && _lastFramePersistentSceneIncrementalUpdate;
        internal bool LastFrameGpuOcclusionAdaptiveBypassed => _vkMdiTelemetrySeq == _renderCallSeq && _lastFrameGpuOcclusionAdaptiveBypassed;
        internal bool LastFrameBindlessActive => _vkMdiTelemetrySeq == _renderCallSeq && _lastFrameBindlessActive;
        internal bool LastFrameMdiCountActive => _vkMdiTelemetrySeq == _renderCallSeq && _lastFrameMdiCountActive;

        private void EnsureMdiTelemetryFrameCurrent()
        {
            if (_vkMdiTelemetrySeq != _renderCallSeq)
            {
                _vkMdiTelemetrySeq = _renderCallSeq;
                _lastFrameMdiCallCount = 0;
                _lastFrameMdiDrawCount = 0;
                _lastFrameMdiCommandCount = 0;
                _lastFrameDirectDrawBypassCount = 0;
                _lastFrameGpuCompactionDispatches = 0;
                _lastFrameHiZBuildMilliseconds = 0.0;
                _lastFrameGpuCullMilliseconds = 0.0;
                _lastFrameGpuCompactionMilliseconds = 0.0;
                _lastFramePersistentSceneUploadBytes = 0L;
                _lastFramePersistentSceneFullBytes = 0L;
                _lastFramePersistentSceneDirtyDraws = 0;
                _lastFramePersistentSceneDirtyRanges = 0;
                _lastFramePersistentSceneHit = false;
                _lastFramePersistentSceneIncrementalUpdate = false;
                _lastFrameGpuOcclusionAdaptiveBypassed = false;
                _lastFrameBindlessActive = false;
                _lastFrameMdiCountActive = false;
            }
        }

        private void RecordVulkanMdiTelemetry(int submittedDrawCount, bool bindlessActive, bool indirectCountActive, int? commandCount = null)
        {
            EnsureMdiTelemetryFrameCurrent();
            _lastFrameMdiCallCount++;
            _lastFrameMdiDrawCount += submittedDrawCount;
            _lastFrameMdiCommandCount += commandCount ?? submittedDrawCount;
            _lastFrameBindlessActive |= bindlessActive;
            _lastFrameMdiCountActive |= indirectCountActive;
        }

        private void RecordDirectDrawBypassTelemetry(int submittedDrawCount, bool bindlessActive)
        {
            EnsureMdiTelemetryFrameCurrent();
            _lastFrameDirectDrawBypassCount++;
            _lastFrameMdiDrawCount += submittedDrawCount;
            _lastFrameBindlessActive |= bindlessActive;
        }

        private void RecordGpuCompactionTelemetry(int dispatches, double elapsedMilliseconds)
        {
            EnsureMdiTelemetryFrameCurrent();
            _lastFrameGpuCompactionDispatches += dispatches;
            _lastFrameGpuCompactionMilliseconds += elapsedMilliseconds;
        }

        private void RecordHiZBuildTelemetry(double elapsedMilliseconds)
        {
            EnsureMdiTelemetryFrameCurrent();
            _lastFrameHiZBuildMilliseconds += elapsedMilliseconds;
        }

        private void RecordGpuCullTelemetry(double elapsedMilliseconds)
        {
            EnsureMdiTelemetryFrameCurrent();
            _lastFrameGpuCullMilliseconds += elapsedMilliseconds;
        }

        private void RecordPersistentSceneTelemetry(bool hit, bool incrementalUpdate, int dirtyDraws, int dirtyRanges, long uploadBytes, long fullBytes)
        {
            EnsureMdiTelemetryFrameCurrent();
            _lastFramePersistentSceneHit |= hit;
            _lastFramePersistentSceneIncrementalUpdate |= incrementalUpdate;
            _lastFramePersistentSceneDirtyDraws += dirtyDraws;
            _lastFramePersistentSceneDirtyRanges += dirtyRanges;
            _lastFramePersistentSceneUploadBytes += uploadBytes;
            _lastFramePersistentSceneFullBytes = Math.Max(_lastFramePersistentSceneFullBytes, fullBytes);
        }

        private void RecordGpuOcclusionAdaptiveBypass()
        {
            EnsureMdiTelemetryFrameCurrent();
            _lastFrameGpuOcclusionAdaptiveBypassed = true;
        }

        private const int VulkanMdiArenaRingMultiplier = 3;

        private void BeginVulkanMdiArenaFrame()
        {
            if (_vkMdiArenaFrameSeq != _renderCallSeq)
            {
                _vkMdiArenaFrameSeq = _renderCallSeq;
                // Keep _vkMdiDrawCursor and _vkMdiCmdCursor advancing monotonically across frames
                // so in-flight Vulkan frames never collide at offset 0 (noOverwrite stays true until wrap).
            }
        }

        private void EnsureD3D12InstanceIdBuffer(int minInstances)
        {
            if (_d3d12InstanceIdBuffer.IsValid && minInstances <= _d3d12InstanceIdCapacity)
            {
                return;
            }
            int newCap = GrowCapacity(_d3d12InstanceIdCapacity, Math.Max(1, minInstances), 1024);
            ReleaseBuffer(_d3d12InstanceIdBuffer);
            var ids = new uint[newCap];
            for (int i = 0; i < newCap; i++)
            {
                ids[i] = checked((uint)i);
            }
            _d3d12InstanceIdBuffer = _device.CreateBuffer<uint>(ids, PreviewBufferKind.Vertex, mutable: false);
            _device.TagBufferCategory(_d3d12InstanceIdBuffer, GpuMemoryCategory.VertexBuffers);
            _d3d12InstanceIdCapacity = newCap;
        }

        private bool TryGetD3D12MdiPatchedVertexStage(ShaderPreviewStage original, out ShaderPreviewStage patched)
        {
            var digest = GetShaderContentDigest(original.Bytecode);
            if (_d3d12MdiPatchedVsCache.TryGetValue(digest, out var cached))
            {
                patched = cached!;
                return cached != null;
            }
            if (D3D12GpuDrivenShaders.TryPatchDxbcInstanceIdToVertexInput(original.Bytecode, out var patchedBytes))
            {
                patched = original with { Bytecode = patchedBytes };
                _d3d12MdiPatchedVsCache.Add(digest, patched);
                return true;
            }
            _d3d12MdiPatchedVsCache.Add(digest, null);
            patched = null!;
            return false;
        }

        private static PreviewVertexAttribute[] AppendD3D12InstanceIdAttribute(PreviewVertexAttribute[] baseAttrs)
        {
            var extended = new PreviewVertexAttribute[baseAttrs.Length + 1];
            Array.Copy(baseAttrs, extended, baseAttrs.Length);
            extended[baseAttrs.Length] = new PreviewVertexAttribute(
                D3D12GpuDrivenShaders.InstanceIdSemanticName,
                SemanticIndex: 0,
                ByteOffset: 0,
                ComponentCount: 1,
                Format: PreviewVertexAttributeFormat.UInt32,
                InputSlot: D3D12GpuDrivenShaders.InstanceIdInputSlot)
            {
                InstanceStepRate = 1
            };
            return extended;
        }

        private GpuGraphicsPipelineHandle GetD3D12MdiOpaquePipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var formatsKey = ColorTargetFormatsKey.From(gpu.ColorTargetFormats);
            var key = (pass, formatsKey, frontCounterClockwise, vertexLayout);
            if (_d3d12MdiOpaquePipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }
            if (!TryGetD3D12MdiPatchedVertexStage(pass.Vertex, out var patchedVs))
            {
                throw new InvalidOperationException("Instanced vertex shader is not eligible for D3D12 multi-draw indirect instance-id patching.");
            }
            var attrs = AppendD3D12InstanceIdAttribute(gpu.VertexAttributes);
            var pipeline = GetOrCreateGraphicsPipeline(
                patchedVs,
                pass.Fragment,
                pass.State,
                attrs,
                depthOnly: false,
                frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats,
                vertexLayout: vertexLayout);
            _d3d12MdiOpaquePipelines.Add((pass, formatsKey.ToOwned(), frontCounterClockwise, vertexLayout), pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetD3D12MdiSinglePassHdrpGBufferPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var formatsKey = ColorTargetFormatsKey.From(gpu.ColorTargetFormats);
            var key = (pass, formatsKey, frontCounterClockwise, vertexLayout);
            if (_d3d12MdiSinglePassHdrpGBufferPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }
            if (!TryGetD3D12MdiPatchedVertexStage(pass.Vertex, out var patchedVs))
            {
                throw new InvalidOperationException("Instanced vertex shader is not eligible for D3D12 multi-draw indirect instance-id patching.");
            }
            var singlePassState = pass.State with
            {
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true
            };
            var attrs = AppendD3D12InstanceIdAttribute(gpu.VertexAttributes);
            var pipeline = GetOrCreateGraphicsPipeline(
                patchedVs,
                pass.Fragment,
                singlePassState,
                attrs,
                depthOnly: false,
                frontCounterClockwise: frontCounterClockwise,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                targetFormats: gpu.ColorTargetFormats,
                vertexLayout: vertexLayout);
            _d3d12MdiSinglePassHdrpGBufferPipelines.Add((pass, formatsKey.ToOwned(), frontCounterClockwise, vertexLayout), pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetD3D12MdiRealShadowCasterPipeline(
            LegacyShaderPreviewPass pass,
            SceneGpuPass gpu,
            ShaderPreviewCull cullOverride,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout)
        {
            var key = (pass, cullOverride, frontCounterClockwise, vertexLayout);
            if (_d3d12MdiRealShadowCasterPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }
            if (!TryGetD3D12MdiPatchedVertexStage(pass.Vertex, out var patchedVs))
            {
                throw new InvalidOperationException("Instanced shadow caster vertex shader is not eligible for D3D12 multi-draw indirect instance-id patching.");
            }
            bool useDefaultBias = pass.State.OffsetFactor == 0f && pass.State.OffsetUnits == 0;
            var state = new ShaderPreviewState
            {
                Cull = cullOverride,
                ZTest = ShaderPreviewDepth.LEqual,
                ZWrite = true,
                ZClip = pass.State.ZClip,
                Blend = false,
                AlphaToMask = pass.State.AlphaToMask,
                OffsetFactor = useDefaultBias ? 1.5f : pass.State.OffsetFactor,
                OffsetUnits = useDefaultBias ? 2 : pass.State.OffsetUnits
            };
            var attrs = AppendD3D12InstanceIdAttribute(gpu.VertexAttributes);
            var pipeline = GetOrCreateGraphicsPipeline(
                patchedVs,
                pass.Fragment,
                state,
                attrs,
                depthOnly: true,
                frontCounterClockwise: frontCounterClockwise,
                keepFragmentForDepthOnly: true,
                geometry: pass.Geometry,
                hull: pass.Hull,
                domain: pass.Domain,
                vertexLayout: vertexLayout);
            _d3d12MdiRealShadowCasterPipelines.Add(key, pipeline);
            return pipeline;
        }

        private void BindMeshGeometryZeroIndexOffset(
            in SceneMesh mesh,
            PreviewVertexLayoutKind layout,
            PreviewPrimitiveTopology topology,
            ref PassBindState bindState,
            bool bindInstanceIdStream = false)
        {
            var primaryVb = layout == PreviewVertexLayoutKind.Monolithic240 ? mesh.MonolithicVertices : mesh.Stream0;
            if (bindState.HasVertexBinding
                && bindState.LastHasInstanceIdStream == bindInstanceIdStream
                && (!bindInstanceIdStream || bindState.LastInstanceIdBuffer == _d3d12InstanceIdBuffer)
                && bindState.LastVertexBuffer == primaryVb
                && bindState.LastIndexBuffer == mesh.Indices
                && bindState.LastIndexByteOffset == 0
                && bindState.LastVertexLayout == layout
                && bindState.LastTopology == topology)
            {
                return;
            }

            if (bindInstanceIdStream)
            {
                var instIdBinding = new GpuVertexStreamBinding(_d3d12InstanceIdBuffer, sizeof(uint));
                if (layout == PreviewVertexLayoutKind.Monolithic240)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.MonolithicVertices, ShaderPreviewRenderer.VertexStride),
                        default,
                        default,
                        default,
                        instIdBinding
                    ];
                    _device.SetVertexStreams(streams, mesh.Indices);
                }
                else
                {
                    EnsureDefaultVertexStreamBuffer();
                    if (layout == PreviewVertexLayoutKind.SplitDepth20)
                    {
                        ReadOnlySpan<GpuVertexStreamBinding> streams =
                        [
                            new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                            new(_defaultVertexStreamBuffer, 0),
                            default,
                            default,
                            instIdBinding
                        ];
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else if (layout == PreviewVertexLayoutKind.SplitCompact64)
                    {
                        ReadOnlySpan<GpuVertexStreamBinding> streams =
                        [
                            new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                            new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                            new(_defaultVertexStreamBuffer, 0),
                            default,
                            instIdBinding
                        ];
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                    else
                    {
                        ReadOnlySpan<GpuVertexStreamBinding> streams =
                        [
                            new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                            new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                            new(mesh.Stream2, ShaderPreviewRenderer.ExtendedVertexStride),
                            new(_defaultVertexStreamBuffer, 0),
                            instIdBinding
                        ];
                        _device.SetVertexStreams(streams, mesh.Indices);
                    }
                }
                _device.SetTopology(topology);
            }
            else if (layout == PreviewVertexLayoutKind.Monolithic240)
            {
                _device.SetGeometry(mesh.MonolithicVertices, mesh.Indices, ShaderPreviewRenderer.VertexStride, topology);
            }
            else
            {
                EnsureDefaultVertexStreamBuffer();
                if (layout == PreviewVertexLayoutKind.SplitDepth20)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    _device.SetVertexStreams(streams, mesh.Indices);
                }
                else if (layout == PreviewVertexLayoutKind.SplitCompact64)
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    _device.SetVertexStreams(streams, mesh.Indices);
                }
                else
                {
                    ReadOnlySpan<GpuVertexStreamBinding> streams =
                    [
                        new(mesh.Stream0, ShaderPreviewRenderer.PositionUv0VertexStride),
                        new(mesh.Stream1, ShaderPreviewRenderer.ShadingVertexStride),
                        new(mesh.Stream2, ShaderPreviewRenderer.ExtendedVertexStride),
                        new(_defaultVertexStreamBuffer, 0)
                    ];
                    _device.SetVertexStreams(streams, mesh.Indices);
                }
                _device.SetTopology(topology);
            }

            bindState.HasVertexBinding = true;
            bindState.LastHasInstanceIdStream = bindInstanceIdStream;
            bindState.LastInstanceIdBuffer = bindInstanceIdStream ? _d3d12InstanceIdBuffer : default;
            bindState.LastVertexBuffer = primaryVb;
            bindState.LastIndexBuffer = mesh.Indices;
            bindState.LastIndexByteOffset = 0;
            bindState.LastVertexLayout = layout;
            bindState.LastTopology = topology;
        }

        private bool TryRegisterVulkanBindlessTexture(GpuTextureHandle texture, out uint slotIndex)
        {
            if (_vkBindlessSlotByHandle.TryGetValue(texture, out slotIndex))
            {
                return true;
            }
            if (UsesDeviceGlobalBindlessIndices)
            {
                slotIndex = _device.AllocateGlobalBindlessTextureIndex(texture);
                _vkBindlessSlotByHandle.Add(texture, slotIndex);
                _vkBindlessMutationVersion++;
                return true;
            }
            while (_vkBindlessRetiredSlots.TryPeek(out var retired)
                && _renderCallSeq - retired.RetiredSeq >= VulkanMdiArenaRingMultiplier)
            {
                _vkBindlessRetiredSlots.Dequeue();
                slotIndex = retired.Slot;
                _vkBindlessSlots[(int)slotIndex] = texture;
                _vkBindlessSlotByHandle.Add(texture, slotIndex);
                _vkBindlessLastBoundCount = -1;
                _vkBindlessMutationVersion++;
                return true;
            }
            int maxAllowed = _device.Capabilities.MaxBindlessTextures;
            if (_vkBindlessSlots.Count >= maxAllowed)
            {
                slotIndex = 0u;
                return false;
            }
            slotIndex = (uint)_vkBindlessSlots.Count;
            _vkBindlessSlots.Add(texture);
            _vkBindlessSlotByHandle.Add(texture, slotIndex);
            _vkBindlessLastBoundCount = -1;
            _vkBindlessMutationVersion++;
            if (_vkBindlessPipelineCapacity > 0 && _vkBindlessSlots.Count > _vkBindlessPipelineCapacity)
            {
                InvalidateVulkanBindlessPipelines();
            }
            return true;
        }

        private void RetireVulkanBindlessTexture(GpuTextureHandle handle)
        {
            if (!handle.IsValid || !_vkBindlessSlotByHandle.Remove(handle, out uint slot))
            {
                return;
            }

            if (UsesDeviceGlobalBindlessIndices)
            {
                _device.FreeGlobalBindlessTextureIndex(handle);
                _vkBindlessMutationVersion++;
                return;
            }

            if (slot < (uint)_vkBindlessSlots.Count)
            {
                _vkBindlessSlots[(int)slot] = _fallbackWhiteTex.Image;
            }
            _vkBindlessRetiredSlots.Enqueue((slot, _renderCallSeq));
            _vkBindlessLastBoundCount = -1;
            _vkBindlessMutationVersion++;
        }

        private StaticVulkanMdiCacheKey BuildStaticVulkanMdiCacheKey(
            SceneFrameContext frameCtx,
            int drawListCount,
            bool useBindless,
            bool allowInstancing,
            int listKind)
        {
            var mainInfo = frameCtx.SceneLighting?.MainLightInfo;
            var hash = new HashCode();
            hash.Add(BitConverter.SingleToInt32Bits(ResolveFallbackHdrpExposureScale(frameCtx)));
            hash.Add(frameCtx.HasHdrpLitLightTiles);
            hash.Add((frameCtx.ResolvedHdrpFrameSettings ?? frameCtx.SceneLighting?.Environment?.HdrpSettings)?.LightLayers ?? false);
            hash.Add(frameCtx.ResolvedUrpSettings?.LightLayers ?? false);
            if (mainInfo != null)
            {
                hash.Add(mainInfo.OcclusionMaskChannel);
                hash.Add(mainInfo.OcclusionProbeChannels);
                hash.Add(mainInfo.IsSubtractive);
                hash.Add(mainInfo.CullingMask);
                hash.Add(mainInfo.RenderingLayerMask);
            }
            return new StaticVulkanMdiCacheKey(
                UnifiedCacheVersion: _unifiedCacheVersion,
                ResourceRevision: _shadowResourceRevision,
                EnvironmentResourceRevision: _environmentResourceRevision,
                BindlessMutationVersion: _vkBindlessMutationVersion,
                ListKind: listKind,
                UseBindless: useBindless,
                AllowInstancing: allowInstancing,
                ShadowActive: frameCtx.ShadowActive,
                UseBuiltInStandard: frameCtx.UseBuiltInStandard,
                HasHdrpLitDraws: frameCtx.HasHdrpLitDraws,
                HdrpLitContactShadows: frameCtx.HdrpLitContactShadows,
                HdrpLitSsr: frameCtx.HdrpLitSsr,
                IsHdrpScene: frameCtx.IsHdrpScene,
                ActiveFogMode: frameCtx.ActiveFogMode,
                DefaultSpecCubeId: frameCtx.DefaultSpecCube.Image.Id,
                DefaultSpecCubeHdrFallback: frameCtx.DefaultSpecCubeHdrFallback,
                DefaultSpecCubeHdrLinear: frameCtx.DefaultSpecCubeHdrLinear,
                HdrpSceneReflectionId: frameCtx.HdrpSceneReflection.Image.Id,
                HdrpSceneReflectionParams: frameCtx.HdrpSceneReflectionParams,
                ReflectionProbeCount: _reflectionProbes.Count,
                LightmapCount: _lightmaps.Count,
                MainLightHash: hash.ToHashCode(),
                DrawListCount: drawListCount);
        }

        private void ReleaseStaticVulkanMdiBuffers()
        {
            ReleaseBuffer(_vkStaticMdiStdBuffer);
            ReleaseBuffer(_vkStaticMdiExtBuffer);
            if (_vkStaticMdiIndirectBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_vkStaticMdiIndirectBuffer);
            }
            _vkStaticMdiStdBuffer = default;
            _vkStaticMdiExtBuffer = default;
            _vkStaticMdiIndirectBuffer = default;
            _vkStaticMdiRuns.Clear();
            _vkStaticMdiValid = false;
            _vkStaticMdiKey = default;
            _persistentMdiItemCount = 0;
            _persistentMdiTotalBytes = 0;
            _persistentMdiSyncedTransformSeq = -1;
        }

        private void ReleaseStaticVulkanCullMdiBuffers()
        {
            ReleaseBuffer(_vkStaticCullStdBuffer);
            ReleaseBuffer(_vkStaticCullExtBuffer);
            ReleaseBuffer(_vkStaticCullTemplateBuffer);
            ReleaseBuffer(_vkStaticCullInstancesBuffer);
            ReleaseBuffer(_vkStaticCullBatchesBuffer);
            _vkStaticCullStdBuffer = default;
            _vkStaticCullExtBuffer = default;
            _vkStaticCullTemplateBuffer = default;
            _vkStaticCullInstancesBuffer = default;
            _vkStaticCullBatchesBuffer = default;
            _vkStaticCullInstancesValid = false;
            _vkStaticCullMdiRuns.Clear();
            _vkStaticCullBatchRecords.Clear();
            _vkStaticCullMdiValid = false;
            _vkStaticCullMdiKey = default;
            _persistentCullItemCount = 0;
            _persistentCullInstanceCount = 0;
            _persistentCullBatchCount = 0;
            _persistentCullMdiOutCmds = 0;
            _persistentCullMdiGroupCount = 0;
            _persistentCullRingNeededBytes = 0;
            _persistentCullTotalBytes = 0;
            _persistentCullSyncedTransformSeq = -1;
        }

        private void CommitStaticVulkanMdiSnapshot(
            in StaticVulkanMdiCacheKey key,
            ReadOnlySpan<Scene3DShaderDraw> span,
            int stdDrawCount,
            int extDrawCount,
            int cmdCount,
            int chunkCount,
            ReadOnlySpan<int> chunkItemIndices,
            ReadOnlySpan<int> chunkBatchCounts,
            ReadOnlySpan<int> chunkMdiCmdOffsets,
            ReadOnlySpan<int> chunkMdiCmdCounts,
            ReadOnlySpan<int> chunkMdiDrawBases,
            ReadOnlySpan<byte> chunkFlags,
            ReadOnlySpan<DrawContext> chunkDrawContexts,
            ReadOnlySpan<DrawMatrixCache> chunkMatrixCaches)
        {
            ReleaseStaticVulkanMdiBuffers();
            if (cmdCount <= 0 || (stdDrawCount <= 0 && extDrawCount <= 0))
            {
                return;
            }
            bool usePersistentRangeUpdate = _device.Capabilities.SupportsBufferRangeUpdate;
            long fullBytes = 0L;
            if (stdDrawCount > 0)
            {
                var stdSpan = _cpuFallbackMdiDraws.AsSpan(0, stdDrawCount);
                fullBytes += (long)stdDrawCount * FallbackMdiDrawData.SizeInBytes;
                if (usePersistentRangeUpdate)
                {
                    _vkStaticMdiStdBuffer = _device.CreateDeviceLocalStructuredBuffer(
                        MemoryMarshal.AsBytes(stdSpan),
                        FallbackMdiDrawData.SizeInBytes);
                    EnsureArrayCapacity(ref _persistentMdiStdMirror, stdDrawCount, 256);
                    stdSpan.CopyTo(_persistentMdiStdMirror);
                }
                else
                {
                    _vkStaticMdiStdBuffer = _device.CreateBuffer(
                        MemoryMarshal.AsBytes(stdSpan),
                        PreviewBufferKind.StructuredShaderResource,
                        mutable: false,
                        structureStride: FallbackMdiDrawData.SizeInBytes);
                }
            }
            if (extDrawCount > 0)
            {
                var extSpan = _cpuFallbackMdiExtendedDraws.AsSpan(0, extDrawCount);
                fullBytes += (long)extDrawCount * FallbackMdiExtendedDrawData.SizeInBytes;
                if (usePersistentRangeUpdate)
                {
                    _vkStaticMdiExtBuffer = _device.CreateDeviceLocalStructuredBuffer(
                        MemoryMarshal.AsBytes(extSpan),
                        FallbackMdiExtendedDrawData.SizeInBytes);
                    EnsureArrayCapacity(ref _persistentMdiExtMirror, extDrawCount, 128);
                    extSpan.CopyTo(_persistentMdiExtMirror);
                }
                else
                {
                    _vkStaticMdiExtBuffer = _device.CreateBuffer(
                        MemoryMarshal.AsBytes(extSpan),
                        PreviewBufferKind.StructuredShaderResource,
                        mutable: false,
                        structureStride: FallbackMdiExtendedDrawData.SizeInBytes);
                }
            }
            if (_device is D3D12PreviewDevice d3d12)
            {
                _vkStaticMdiIndirectBuffer = d3d12.CreateIndirectArgumentsBufferWithStride(cmdCount, D3D12GpuDrivenShaders.FallbackMdiCommandByteStride);
                d3d12.UpdateIndirectArgumentsBufferBytes(
                    _vkStaticMdiIndirectBuffer,
                    0L,
                    _cpuD3d12MdiCommands.AsSpan(0, checked(cmdCount * D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride)));
            }
            else
            {
                _vkStaticMdiIndirectBuffer = _device.CreateIndirectArgumentsBuffer(cmdCount);
                _device.UpdateIndirectArgumentsBuffer(_vkStaticMdiIndirectBuffer, _cpuMdiCommands.AsSpan(0, cmdCount * 5));
            }

            if (usePersistentRangeUpdate)
            {
                EnsureArrayCapacity(ref _persistentMdiItemSlots, span.Length, 256);
                for (int i = 0; i < span.Length; i++)
                {
                    _persistentMdiItemSlots[i].DrawSlot = -1;
                }
                _persistentMdiItemCount = span.Length;
            }

            for (int k = 0; k < chunkCount; k++)
            {
                byte f = chunkFlags[k];
                if ((f & (ChunkFlagFallback | ChunkFlagVulkanMdi)) == (ChunkFlagFallback | ChunkFlagVulkanMdi)
                    && (f & ChunkFlagSkipped) == 0)
                {
                    int firstIdx = chunkItemIndices[k];
                    int count = chunkBatchCounts[k];
                    int cmdOffset = chunkMdiCmdOffsets[k];
                    int cmdCnt = chunkMdiCmdCounts[k];
                    bool isBindless = (f & ChunkFlagVulkanBindless) != 0;
                    bool isExtended = (f & ChunkFlagVulkanMdiExtended) != 0;
                    bool isMirrored = chunkMatrixCaches[k].IsMirrored;
                    DirectMdiBypassCommand? singleDirectCmd = null;
                    if (UsesD3D12RootConstantMdi && cmdCnt == 1)
                    {
                        int w = cmdOffset * D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride;
                        singleDirectCmd = new DirectMdiBypassCommand(
                            DrawDataBase: _cpuD3d12MdiCommands[w],
                            IndexCount: checked((int)_cpuD3d12MdiCommands[w + 1]),
                            InstanceCount: checked((int)_cpuD3d12MdiCommands[w + 2]),
                            StartIndex: checked((int)_cpuD3d12MdiCommands[w + 3]),
                            BaseVertex: unchecked((int)_cpuD3d12MdiCommands[w + 4]));
                    }
                    int runIdx = _vkStaticMdiRuns.Count;
                    _vkStaticMdiRuns.Add(new StaticVulkanMdiRun(
                        FirstItemIndex: firstIdx,
                        BatchCount: count,
                        CmdOffset: cmdOffset,
                        CmdCount: cmdCnt,
                        IsBindless: isBindless,
                        IsExtended: isExtended,
                        IsMirrored: isMirrored,
                        DrawCtx: chunkDrawContexts[k],
                        SingleDirectCmd: singleDirectCmd));

                    if (usePersistentRangeUpdate)
                    {
                        int drawBase = chunkMdiDrawBases[k];
                        for (int b = 0; b < count; b++)
                        {
                            int itemPos = firstIdx + b;
                            ref readonly var d = ref span[itemPos];
                            _persistentMdiItemSlots[itemPos] = new PersistentMdiItemSlot
                            {
                                DrawSlot = drawBase + b,
                                RunIndex = runIdx,
                                IsExtended = isExtended,
                                IsMirrored = isMirrored,
                                IsBindless = isBindless,
                                WorldUnity = d.WorldUnity,
                                WorldCenterUnity = d.WorldCenterUnity,
                                WorldBoundsExtentUnity = d.WorldBoundsExtentUnity,
                                LightmapScaleOffset = d.LightmapScaleOffset
                            };
                        }
                    }
                }
            }
            _vkStaticMdiKey = key with { BindlessMutationVersion = _vkBindlessMutationVersion };
            _vkStaticMdiValid = _vkStaticMdiRuns.Count > 0;
            _persistentMdiTotalBytes = fullBytes;
            _persistentMdiSyncedTransformSeq = _unifiedTransformUpdateSeq;
            if (_vkStaticMdiValid)
            {
                RecordPersistentSceneTelemetry(
                    hit: false,
                    incrementalUpdate: false,
                    dirtyDraws: stdDrawCount + extDrawCount,
                    dirtyRanges: (stdDrawCount > 0 ? 1 : 0) + (extDrawCount > 0 ? 1 : 0),
                    uploadBytes: fullBytes,
                    fullBytes: fullBytes);
            }
        }

        private void CommitStaticVulkanCullMdiSnapshot(
            in StaticVulkanMdiCacheKey key,
            ReadOnlySpan<Scene3DShaderDraw> span,
            int stdDrawCount,
            int extDrawCount,
            int instanceCount,
            int batchCount,
            int ringNeededBytes)
        {
            ReleaseStaticVulkanCullMdiBuffers();
            if (instanceCount <= 0 || (stdDrawCount <= 0 && extDrawCount <= 0))
            {
                return;
            }
            bool usePersistentRangeUpdate = _device.Capabilities.SupportsBufferRangeUpdate;
            long fullBytes = 0L;
            if (stdDrawCount > 0)
            {
                var stdSpan = _cpuFallbackMdiDraws.AsSpan(0, stdDrawCount);
                fullBytes += (long)stdDrawCount * FallbackMdiDrawData.SizeInBytes;
                if (usePersistentRangeUpdate)
                {
                    _vkStaticCullStdBuffer = _device.CreateDeviceLocalStructuredBuffer(
                        MemoryMarshal.AsBytes(stdSpan),
                        FallbackMdiDrawData.SizeInBytes);
                    EnsureArrayCapacity(ref _persistentCullStdMirror, stdDrawCount, 256);
                    stdSpan.CopyTo(_persistentCullStdMirror);
                }
                else
                {
                    _vkStaticCullStdBuffer = _device.CreateBuffer(
                        MemoryMarshal.AsBytes(stdSpan),
                        PreviewBufferKind.StructuredShaderResource,
                        mutable: false,
                        structureStride: FallbackMdiDrawData.SizeInBytes);
                }
            }
            if (extDrawCount > 0)
            {
                var extSpan = _cpuFallbackMdiExtendedDraws.AsSpan(0, extDrawCount);
                fullBytes += (long)extDrawCount * FallbackMdiExtendedDrawData.SizeInBytes;
                if (usePersistentRangeUpdate)
                {
                    _vkStaticCullExtBuffer = _device.CreateDeviceLocalStructuredBuffer(
                        MemoryMarshal.AsBytes(extSpan),
                        FallbackMdiExtendedDrawData.SizeInBytes);
                    EnsureArrayCapacity(ref _persistentCullExtMirror, extDrawCount, 128);
                    extSpan.CopyTo(_persistentCullExtMirror);
                }
                else
                {
                    _vkStaticCullExtBuffer = _device.CreateBuffer(
                        MemoryMarshal.AsBytes(extSpan),
                        PreviewBufferKind.StructuredShaderResource,
                        mutable: false,
                        structureStride: FallbackMdiExtendedDrawData.SizeInBytes);
                }
            }
            int cmdStride = FallbackMdiCmdUIntStride;
            _vkStaticCullTemplateBuffer = _device.CreateBuffer(
                MemoryMarshal.AsBytes(_cpuGpuCullMdiTemplates.AsSpan(0, checked(instanceCount * cmdStride))),
                PreviewBufferKind.StructuredShaderResource,
                mutable: false,
                structureStride: sizeof(uint));

            if (usePersistentRangeUpdate)
            {
                EnsureArrayCapacity(ref _persistentCullItemSlots, span.Length, 256);
                for (int i = 0; i < span.Length; i++)
                {
                    _persistentCullItemSlots[i].DrawSlot = -1;
                }
                _persistentCullItemCount = span.Length;
            }

            int stdCursor = 0;
            int extCursor = 0;
            int totalMdiRunItems = 0;
            int totalCachedItems = 0;
            bool allBatchesCacheable = batchCount > 0 && instanceCount == span.Length;
            for (int b = 0; b < batchCount; b++)
            {
                ref readonly var rec = ref _cpuBatchRecords[b];
                if (!rec.Skipped && rec.Kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                {
                    int runIdx = _vkStaticCullMdiRuns.Count;
                    if (rec.MdiGroupCounterSlot != runIdx) allBatchesCacheable = false;
                    _vkStaticCullMdiRuns.Add(new StaticVulkanCullMdiRun(
                        FirstItemIndex: rec.FirstItemIndex,
                        BatchCount: rec.BatchCount,
                        MdiInstanceStart: rec.MdiInstanceStart,
                        MdiOutCmdBase: rec.MdiOutCmdBase,
                        MdiGroupCounterSlot: rec.MdiGroupCounterSlot,
                        IsBindless: rec.MdiBindless,
                        IsExtended: rec.MdiExtended,
                        IsMirrored: rec.IsMirrored,
                        DrawCtx: rec.DrawCtx));
                    _vkStaticCullBatchRecords.Add(rec);
                    totalMdiRunItems += rec.BatchCount;
                    totalCachedItems += rec.BatchCount;

                    int drawBase = rec.MdiExtended ? extCursor : stdCursor;
                    if (rec.MdiExtended) extCursor += rec.BatchCount;
                    else stdCursor += rec.BatchCount;

                    if (usePersistentRangeUpdate)
                    {
                        for (int i = 0; i < rec.BatchCount; i++)
                        {
                            int itemPos = rec.FirstItemIndex + i;
                            ref readonly var d = ref span[itemPos];
                            _persistentCullItemSlots[itemPos] = new PersistentMdiItemSlot
                            {
                                DrawSlot = drawBase + i,
                                RunIndex = runIdx,
                                IsExtended = rec.MdiExtended,
                                IsMirrored = rec.IsMirrored,
                                IsBindless = rec.MdiBindless,
                                WorldUnity = d.WorldUnity,
                                WorldCenterUnity = d.WorldCenterUnity,
                                WorldBoundsExtentUnity = d.WorldBoundsExtentUnity,
                                LightmapScaleOffset = d.LightmapScaleOffset
                            };
                        }
                    }
                }
                else if (!rec.Skipped && rec.Kind == GpuCullBatchKind.FallbackSingle && rec.BatchCount == 1)
                {
                    _vkStaticCullBatchRecords.Add(rec);
                    totalCachedItems += 1;
                }
                else
                {
                    allBatchesCacheable = false;
                }
            }
            if (allBatchesCacheable && totalCachedItems == span.Length && _vkStaticCullMdiRuns.Count > 0 && _vkStaticCullBatchRecords.Count == batchCount)
            {
                if (usePersistentRangeUpdate)
                {
                    for (int b = 0; b < _vkStaticCullBatchRecords.Count; b++)
                    {
                        var rec = _vkStaticCullBatchRecords[b];
                        if (rec.Kind != GpuCullBatchKind.FallbackSingle) continue;
                        int itemPos = rec.FirstItemIndex;
                        ref readonly var d = ref span[itemPos];
                        _persistentCullItemSlots[itemPos] = new PersistentMdiItemSlot
                        {
                            DrawSlot = -2,
                            RunIndex = b,
                            IsExtended = false,
                            IsMirrored = rec.IsMirrored,
                            IsBindless = false,
                            WorldUnity = d.WorldUnity,
                            WorldCenterUnity = d.WorldCenterUnity,
                            WorldBoundsExtentUnity = d.WorldBoundsExtentUnity,
                            LightmapScaleOffset = d.LightmapScaleOffset
                        };
                    }
                }
                var cullInstancesSpan = _cpuCullInstances.AsSpan(0, instanceCount);
                if (usePersistentRangeUpdate)
                {
                    _vkStaticCullInstancesBuffer = _device.CreateDeviceLocalStructuredBuffer(
                        MemoryMarshal.AsBytes(cullInstancesSpan),
                        GpuCullInstanceInput.SizeInBytes);
                    EnsureArrayCapacity(ref _persistentCullInstancesMirror, instanceCount, GpuCullInitialInstanceCapacity);
                    cullInstancesSpan.CopyTo(_persistentCullInstancesMirror);
                }
                else
                {
                    _vkStaticCullInstancesBuffer = _device.CreateBuffer(
                        MemoryMarshal.AsBytes(cullInstancesSpan),
                        PreviewBufferKind.StructuredShaderResource,
                        mutable: false,
                        structureStride: GpuCullInstanceInput.SizeInBytes);
                }
                _vkStaticCullBatchesBuffer = _device.CreateBuffer(
                    MemoryMarshal.AsBytes(_cpuCullBatches.AsSpan(0, batchCount)),
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: false,
                    structureStride: GpuCullBatchDesc.SizeInBytes);
                _persistentCullInstanceCount = instanceCount;
                _persistentCullBatchCount = batchCount;
                _persistentCullMdiOutCmds = totalMdiRunItems;
                _persistentCullMdiGroupCount = _vkStaticCullMdiRuns.Count;
                _persistentCullRingNeededBytes = ringNeededBytes;
                _vkStaticCullInstancesValid = true;
            }
            else
            {
                _vkStaticCullBatchRecords.Clear();
            }
            _vkStaticCullMdiKey = key with { BindlessMutationVersion = _vkBindlessMutationVersion };
            _vkStaticCullMdiValid = _vkStaticCullMdiRuns.Count > 0;
            _persistentCullTotalBytes = fullBytes;
            _persistentCullSyncedTransformSeq = _unifiedTransformUpdateSeq;
            if (_vkStaticCullMdiValid)
            {
                RecordPersistentSceneTelemetry(
                    hit: false,
                    incrementalUpdate: false,
                    dirtyDraws: stdDrawCount + extDrawCount,
                    dirtyRanges: (stdDrawCount > 0 ? 1 : 0) + (extDrawCount > 0 ? 1 : 0),
                    uploadBytes: fullBytes,
                    fullBytes: fullBytes);
            }
        }

        private bool TrySyncPersistentMdiSceneBuffers(
            ReadOnlySpan<Scene3DShaderDraw> span,
            SceneFrameContext frameCtx,
            bool isCullCache)
        {
            long syncedSeq = isCullCache ? _persistentCullSyncedTransformSeq : _persistentMdiSyncedTransformSeq;
            long fullBytes = isCullCache ? _persistentCullTotalBytes : _persistentMdiTotalBytes;
            if (syncedSeq == _unifiedTransformUpdateSeq)
            {
                RecordPersistentSceneTelemetry(
                    hit: true,
                    incrementalUpdate: false,
                    dirtyDraws: 0,
                    dirtyRanges: 0,
                    uploadBytes: 0L,
                    fullBytes: fullBytes);
                return true;
            }

            if (!_device.Capabilities.SupportsBufferRangeUpdate)
            {
                if (isCullCache) ReleaseStaticVulkanCullMdiBuffers();
                else ReleaseStaticVulkanMdiBuffers();
                return false;
            }

            int itemCount = isCullCache ? _persistentCullItemCount : _persistentMdiItemCount;
            if (itemCount != span.Length)
            {
                if (isCullCache) ReleaseStaticVulkanCullMdiBuffers();
                else ReleaseStaticVulkanMdiBuffers();
                return false;
            }

            // A failed upload must not publish a CPU mirror that is newer than the GPU contents.
            if (isCullCache) _vkStaticCullMdiValid = false;
            else _vkStaticMdiValid = false;
            var itemSlots = isCullCache ? _persistentCullItemSlots : _persistentMdiItemSlots;
            var stdMirror = isCullCache ? _persistentCullStdMirror : _persistentMdiStdMirror;
            var extMirror = isCullCache ? _persistentCullExtMirror : _persistentMdiExtMirror;
            var stdBuf = isCullCache ? _vkStaticCullStdBuffer : _vkStaticMdiStdBuffer;
            var extBuf = isCullCache ? _vkStaticCullExtBuffer : _vkStaticMdiExtBuffer;
            var cullRuns = CollectionsMarshal.AsSpan(_vkStaticCullMdiRuns);
            var drawRuns = CollectionsMarshal.AsSpan(_vkStaticMdiRuns);

            _dirtyStdSlotsScratch.Clear();
            _dirtyExtSlotsScratch.Clear();
            bool updateStaticCullInstances = isCullCache && _vkStaticCullInstancesValid && _vkStaticCullInstancesBuffer.IsValid;
            if (updateStaticCullInstances)
            {
                _dirtyCullInstanceSlotsScratch.Clear();
            }
            int dirtySingleFallbackCount = 0;
            // The caller has matched scene identity, material and environment
            // revisions. Transform-only changes preserve the lightmap index.
            bool reuseMaterials = _device.BackendKind == ShaderPreviewBackendKind.Vulkan
                && !RebuildVulkanMdiMaterialsOnTransform;
            long bindingVersion = (isCullCache ? _vkStaticCullMdiKey : _vkStaticMdiKey).BindlessMutationVersion;
            int reusedMaterials = 0;
            long reusedIndices = 0;
            int previousRun = -1;
            var runDrawCtx = default(DrawContext);

            int prevStdSlot = -1;
            bool stdAlreadySorted = true;
            int minStdSlot = int.MaxValue;
            int maxStdSlot = -1;

            int prevExtSlot = -1;
            bool extAlreadySorted = true;
            int minExtSlot = int.MaxValue;
            int maxExtSlot = -1;

            int prevCullSlot = -1;
            bool cullAlreadySorted = true;
            int minCullSlot = int.MaxValue;
            int maxCullSlot = -1;

            using (BeginTimingPhase(FrameTimingPhase.CullAndPack))
            {
                for (int i = 0; i < itemCount; i++)
                {
                    ref readonly var slotInfo = ref itemSlots[i];
                    if (slotInfo.DrawSlot == -1)
                    {
                        continue;
                    }
                    ref readonly var d = ref span[i];
                    if (d.WorldUnity == slotInfo.WorldUnity
                        && d.WorldCenterUnity == slotInfo.WorldCenterUnity
                        && d.WorldBoundsExtentUnity == slotInfo.WorldBoundsExtentUnity
                        && d.LightmapScaleOffset == slotInfo.LightmapScaleOffset)
                    {
                        continue;
                    }

                    if (isCullCache && slotInfo.DrawSlot == -2)
                    {
                        if (!updateStaticCullInstances || (uint)slotInfo.RunIndex >= (uint)_vkStaticCullBatchRecords.Count)
                        {
                            continue;
                        }
                        var singleFbMat = GetFallbackMaterialByKey(d.MaterialKey);
                        var singleDrawCtx = default(DrawContext);
                        ResolvePerDrawEnvironment(in d, frameCtx, ref singleDrawCtx);
                        var cachedRec = _vkStaticCullBatchRecords[slotInfo.RunIndex];
                        cachedRec.DrawCtx = singleDrawCtx;
                        cachedRec.MatrixCache = new DrawMatrixCache { World = d.WorldUnity, IsMirrored = cachedRec.IsMirrored };
                        cachedRec.FallbackObjCb = BuildFallbackObjectCb(in d, singleFbMat, frameCtx, in singleDrawCtx, cachedRec.IsMirrored);
                        _vkStaticCullBatchRecords[slotInfo.RunIndex] = cachedRec;
                        itemSlots[i].WorldUnity = d.WorldUnity;
                        itemSlots[i].WorldCenterUnity = d.WorldCenterUnity;
                        itemSlots[i].WorldBoundsExtentUnity = d.WorldBoundsExtentUnity;
                        itemSlots[i].LightmapScaleOffset = d.LightmapScaleOffset;
                        int instSlot = cachedRec.MdiInstanceStart;
                        ComputeConservativeDrawAabb(in d, out var minW, out var maxW);
                        _persistentCullInstancesMirror[instSlot].AabbMin = minW;
                        _persistentCullInstancesMirror[instSlot].AabbMax = maxW;
                        if (instSlot < prevCullSlot) cullAlreadySorted = false;
                        prevCullSlot = instSlot;
                        if (instSlot < minCullSlot) minCullSlot = instSlot;
                        if (instSlot > maxCullSlot) maxCullSlot = instSlot;
                        _dirtyCullInstanceSlotsScratch.Add(instSlot);
                        dirtySingleFallbackCount++;
                        continue;
                    }

                    var fbMat = GetFallbackMaterialByKey(d.MaterialKey);
                    var drawCtx = default(DrawContext);
                    ResolvePerDrawEnvironment(in d, frameCtx, ref drawCtx);
                    if (previousRun != slotInfo.RunIndex)
                    {
                        previousRun = slotInfo.RunIndex;
                        runDrawCtx = isCullCache ? cullRuns[previousRun].DrawCtx : drawRuns[previousRun].DrawCtx;
                    }
                    var candSpecImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
                    var runSpecImg = runDrawCtx.SpecCube.Image.IsValid ? runDrawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
                    if (candSpecImg != runSpecImg
                        || drawCtx.SpecCube1.Image != runDrawCtx.SpecCube1.Image
                        || drawCtx.SpecCubeBoxMin != runDrawCtx.SpecCubeBoxMin
                        || drawCtx.SpecCubeBoxMax != runDrawCtx.SpecCubeBoxMax
                        || drawCtx.SpecCubeProbePos != runDrawCtx.SpecCubeProbePos
                        || drawCtx.SpecCubeRotation != runDrawCtx.SpecCubeRotation
                        || drawCtx.SpecCube1BoxMin != runDrawCtx.SpecCube1BoxMin
                        || drawCtx.SpecCube1BoxMax != runDrawCtx.SpecCube1BoxMax
                        || drawCtx.SpecCube1ProbePos != runDrawCtx.SpecCube1ProbePos
                        || drawCtx.SpecCube1Rotation != runDrawCtx.SpecCube1Rotation
                        || drawCtx.Draw.HasProbeAnchor != runDrawCtx.Draw.HasProbeAnchor
                        || drawCtx.SpecCubeHdrLinear != runDrawCtx.SpecCubeHdrLinear
                        || drawCtx.SpecCube1HdrLinear != runDrawCtx.SpecCube1HdrLinear
                        || drawCtx.SpecCubeHdrFallback != runDrawCtx.SpecCubeHdrFallback
                        || drawCtx.HdrpFirstProbe != runDrawCtx.HdrpFirstProbe
                        || drawCtx.HdrpSecondProbe != runDrawCtx.HdrpSecondProbe
                        || (!slotInfo.IsBindless && (drawCtx.Lightmap?.Index ?? -1) != (runDrawCtx.Lightmap?.Index ?? -1)))
                    {
                        _dirtyStdSlotsScratch.Clear();
                        _dirtyExtSlotsScratch.Clear();
                        _dirtyCullInstanceSlotsScratch.Clear();
                        if (isCullCache) ReleaseStaticVulkanCullMdiBuffers();
                        else ReleaseStaticVulkanMdiBuffers();
                        return false;
                    }

                    int drawSlot = slotInfo.DrawSlot;
                    bool keepMaterial = reuseMaterials && bindingVersion == _vkBindlessMutationVersion;
                    if (keepMaterial)
                    {
                        reusedMaterials++;
                        if (slotInfo.IsBindless)
                            reusedIndices += slotInfo.IsExtended ? 10 : 7;
                    }
                    if (slotInfo.IsExtended)
                    {
                        if (keepMaterial)
                        {
                            extMirror[drawSlot].ObjectCb = BuildFallbackObjectCb(in d, fbMat, frameCtx, in drawCtx, slotInfo.IsMirrored);
                        }
                        else if (!TryBuildFallbackMdiExtendedDrawData(in d, fbMat, frameCtx, in drawCtx, slotInfo.IsMirrored, slotInfo.IsBindless, out extMirror[drawSlot]))
                        {
                            _dirtyStdSlotsScratch.Clear();
                            _dirtyExtSlotsScratch.Clear();
                            _dirtyCullInstanceSlotsScratch.Clear();
                            if (isCullCache) ReleaseStaticVulkanCullMdiBuffers();
                            else ReleaseStaticVulkanMdiBuffers();
                            return false;
                        }
                        if (drawSlot < prevExtSlot) extAlreadySorted = false;
                        prevExtSlot = drawSlot;
                        if (drawSlot < minExtSlot) minExtSlot = drawSlot;
                        if (drawSlot > maxExtSlot) maxExtSlot = drawSlot;
                        _dirtyExtSlotsScratch.Add(drawSlot);
                    }
                    else
                    {
                        if (keepMaterial)
                        {
                            stdMirror[drawSlot].ObjectCb = BuildFallbackObjectCb(in d, fbMat, frameCtx, in drawCtx, slotInfo.IsMirrored);
                        }
                        else if (!TryBuildFallbackMdiDrawData(in d, fbMat, frameCtx, in drawCtx, slotInfo.IsMirrored, slotInfo.IsBindless, out stdMirror[drawSlot]))
                        {
                            _dirtyStdSlotsScratch.Clear();
                            _dirtyExtSlotsScratch.Clear();
                            _dirtyCullInstanceSlotsScratch.Clear();
                            if (isCullCache) ReleaseStaticVulkanCullMdiBuffers();
                            else ReleaseStaticVulkanMdiBuffers();
                            return false;
                        }
                        if (drawSlot < prevStdSlot) stdAlreadySorted = false;
                        prevStdSlot = drawSlot;
                        if (drawSlot < minStdSlot) minStdSlot = drawSlot;
                        if (drawSlot > maxStdSlot) maxStdSlot = drawSlot;
                        _dirtyStdSlotsScratch.Add(drawSlot);
                    }

                    itemSlots[i].WorldUnity = d.WorldUnity;
                    itemSlots[i].WorldCenterUnity = d.WorldCenterUnity;
                    itemSlots[i].WorldBoundsExtentUnity = d.WorldBoundsExtentUnity;
                    itemSlots[i].LightmapScaleOffset = d.LightmapScaleOffset;
                    if (updateStaticCullInstances)
                    {
                        ref readonly var run = ref cullRuns[slotInfo.RunIndex];
                        int instSlot = run.MdiInstanceStart + (i - run.FirstItemIndex);
                        ComputeConservativeDrawAabb(in d, out var minW, out var maxW);
                        _persistentCullInstancesMirror[instSlot].AabbMin = minW;
                        _persistentCullInstancesMirror[instSlot].AabbMax = maxW;
                        if (instSlot < prevCullSlot) cullAlreadySorted = false;
                        prevCullSlot = instSlot;
                        if (instSlot < minCullSlot) minCullSlot = instSlot;
                        if (instSlot > maxCullSlot) maxCullSlot = instSlot;
                        _dirtyCullInstanceSlotsScratch.Add(instSlot);
                    }
                }
            }

            long uploadedBytes = 0L;
            int dirtyRanges = 0;
            using (BeginTimingPhase(FrameTimingPhase.BufferUpload))
            {
                if (_dirtyStdSlotsScratch.Count > 0 && stdBuf.IsValid)
                {
                    UploadDirtyMdiRanges(stdBuf, stdMirror, _dirtyStdSlotsScratch, stdAlreadySorted, minStdSlot, maxStdSlot, FallbackMdiDrawData.SizeInBytes, ref uploadedBytes, ref dirtyRanges);
                }
                if (_dirtyExtSlotsScratch.Count > 0 && extBuf.IsValid)
                {
                    UploadDirtyMdiRanges(extBuf, extMirror, _dirtyExtSlotsScratch, extAlreadySorted, minExtSlot, maxExtSlot, FallbackMdiExtendedDrawData.SizeInBytes, ref uploadedBytes, ref dirtyRanges);
                }
                if (updateStaticCullInstances && _dirtyCullInstanceSlotsScratch.Count > 0)
                {
                    UploadDirtyMdiRanges(_vkStaticCullInstancesBuffer, _persistentCullInstancesMirror, _dirtyCullInstanceSlotsScratch, cullAlreadySorted, minCullSlot, maxCullSlot, GpuCullInstanceInput.SizeInBytes, ref uploadedBytes, ref dirtyRanges);
                }
            }

            if (isCullCache)
            {
                _persistentCullSyncedTransformSeq = _unifiedTransformUpdateSeq;
                _vkStaticCullMdiKey = _vkStaticCullMdiKey with { BindlessMutationVersion = _vkBindlessMutationVersion };
                _vkStaticCullMdiValid = true;
            }
            else
            {
                _persistentMdiSyncedTransformSeq = _unifiedTransformUpdateSeq;
                _vkStaticMdiKey = _vkStaticMdiKey with { BindlessMutationVersion = _vkBindlessMutationVersion };
                _vkStaticMdiValid = true;
            }

            int totalDirty = _dirtyStdSlotsScratch.Count + _dirtyExtSlotsScratch.Count + dirtySingleFallbackCount;
            LastFrameReusedMdiMaterials += reusedMaterials;
            LastFrameReusedMdiTextureIndices += reusedIndices;
            RecordPersistentSceneTelemetry(
                hit: true,
                incrementalUpdate: totalDirty > 0,
                dirtyDraws: totalDirty,
                dirtyRanges: dirtyRanges,
                uploadBytes: uploadedBytes,
                fullBytes: fullBytes);
            return true;
        }

        internal static int PlanDirtyMdiRanges(
            List<int> dirtySlots,
            bool alreadySorted,
            int minSlot,
            int maxSlot,
            int elementStride,
            List<(int StartSlot, int Count)> rangesOut)
        {
            rangesOut.Clear();
            int n = dirtySlots.Count;
            if (n == 0)
            {
                return 0;
            }

            int spanCount = maxSlot - minSlot + 1;
            if (n == 1 || (long)n * 4L >= spanCount)
            {
                rangesOut.Add((minSlot, spanCount));
                return 1;
            }

            if (!alreadySorted)
            {
                dirtySlots.Sort();
            }

            int maxGapElements = Math.Max(1, MdiSparseCoalesceGapBytes / Math.Max(1, elementStride));
            int idx = 0;
            while (idx < n)
            {
                int rangeStart = dirtySlots[idx];
                int rangeEnd = rangeStart;
                idx++;
                while (idx < n && dirtySlots[idx] <= rangeEnd + 1 + maxGapElements)
                {
                    if (dirtySlots[idx] > rangeEnd)
                    {
                        rangeEnd = dirtySlots[idx];
                    }
                    idx++;
                }
                rangesOut.Add((rangeStart, rangeEnd - rangeStart + 1));
            }
            return rangesOut.Count;
        }

        private void UploadDirtyMdiRanges<T>(
            GpuBufferHandle gpuBuffer,
            T[] mirror,
            List<int> dirtySlots,
            bool alreadySorted,
            int minSlot,
            int maxSlot,
            int elementStride,
            ref long uploadedBytes,
            ref int dirtyRanges) where T : unmanaged
        {
            if (_bufferRangeWriter is { } writer)
            {
                if (!alreadySorted) dirtySlots.Sort();
                var source = MemoryMarshal.AsBytes(mirror.AsSpan(0, checked(maxSlot + 1)));
                var written = writer.UpdateStructuredElements(gpuBuffer, source, elementStride, CollectionsMarshal.AsSpan(dirtySlots));
                uploadedBytes += written.Bytes;
                dirtyRanges += written.Ranges;
                return;
            }
            int rangeCount = PlanDirtyMdiRanges(dirtySlots, alreadySorted, minSlot, maxSlot, elementStride, _mdiUploadRangesScratch);
            for (int r = 0; r < rangeCount; r++)
            {
                var (rangeStart, count) = _mdiUploadRangesScratch[r];
                int byteOffset = checked(rangeStart * elementStride);
                var slice = MemoryMarshal.AsBytes(mirror.AsSpan(rangeStart, count));
                _device.UpdateBufferRange(gpuBuffer, byteOffset, slice);
                uploadedBytes += slice.Length;
                dirtyRanges++;
            }
        }

        private void SeedVulkanBindlessDefaultTextures()
        {
            EnsureFallbackPbrResources();
            if (UsesDeviceGlobalBindlessIndices)
            {
                if (_vkBindlessSlotByHandle.Count == 0)
                {
                    _ = TryRegisterVulkanBindlessTexture(_fallbackWhiteTex.Image, out _);
                    _ = TryRegisterVulkanBindlessTexture(_fallbackNormalTex.Image, out _);
                    _ = TryRegisterVulkanBindlessTexture(_fallbackDirLightmapTex.Image, out _);
                }
                return;
            }
            if (_vkBindlessSlots.Count == 0)
            {
                _ = TryRegisterVulkanBindlessTexture(_fallbackWhiteTex.Image, out _);
                _ = TryRegisterVulkanBindlessTexture(_fallbackNormalTex.Image, out _);
                _ = TryRegisterVulkanBindlessTexture(_fallbackDirLightmapTex.Image, out _);
            }
        }

        private void InvalidateVulkanBindlessPipelines()
        {
            foreach (var handle in _vkFallbackMdiBindlessPipelines.Values)
            {
                if (handle.IsValid)
                {
                    _device.DestroyGraphicsPipeline(handle);
                }
            }
            _vkFallbackMdiBindlessPipelines.Clear();
            _vkBindlessPipelineCapacity = 0;
        }

        private void BindVulkanBindlessTextureTable()
        {
            int count = _vkBindlessSlots.Count;
            if (count == 0)
            {
                return;
            }

            if (_device.Capabilities.SupportsPartiallyBoundDescriptors)
            {
                _device.SetTextures(
                    ShaderPreviewProgramKind.Pixel,
                    VulkanBindlessSet1Slot0,
                    CollectionsMarshal.AsSpan(_vkBindlessSlots));
                _vkBindlessLastBoundCount = count;
                _vkBindlessLastBoundSeq = _renderCallSeq;
                return;
            }

            int fullCap = Math.Max(count, _vkBindlessPipelineCapacity);
            if (_vkBindlessBindScratch.Length < fullCap)
            {
                _vkBindlessBindScratch = new GpuTextureHandle[fullCap];
            }
            CollectionsMarshal.AsSpan(_vkBindlessSlots).CopyTo(_vkBindlessBindScratch);
            var fallbackWhite = _fallbackWhiteTex.Image;
            for (int i = count; i < fullCap; i++)
            {
                _vkBindlessBindScratch[i] = fallbackWhite;
            }
            _device.SetTextures(
                ShaderPreviewProgramKind.Pixel,
                VulkanBindlessSet1Slot0,
                _vkBindlessBindScratch.AsSpan(0, fullCap));
            _vkBindlessLastBoundCount = count;
            _vkBindlessLastBoundSeq = _renderCallSeq;
        }

        private GpuGraphicsPipelineHandle GetD3D12FallbackMdiPipeline(
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            bool bindless,
            bool extended,
            ShaderPreviewStencil? stencil,
            PbrPass pass,
            bool ssr)
        {
            var cache = bindless ? _d3d12FallbackMdiBindlessPipelines : _d3d12FallbackMdiNonBindlessPipelines;
            var key = new VulkanMdiPipelineKey(stateKey, frontCounterClockwise, vertexLayout, pass, ssr, extended, stencil);
            if (cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            if (_device is not D3D12PreviewDevice d3d12)
            {
                throw new NotSupportedException($"D3D12 fallback MDI pipelines require a Direct3D 12 device ({_device.BackendName}).");
            }

            if (!_d3d12FallbackMdiVsDxil.TryGetValue(extended, out var vsDxil))
            {
                vsDxil = D3D12GpuDrivenShaders.CompileFallbackPbrMdiVs(d3d12.ShaderModel, extended, CancellationToken.None);
                _d3d12FallbackMdiVsDxil.Add(extended, vsDxil);
            }
            if (!_d3d12FallbackMdiPsDxil.TryGetValue((bindless, extended), out var psDxil))
            {
                psDxil = D3D12GpuDrivenShaders.CompileFallbackPbrMdiPs(d3d12.ShaderModel, bindless, extended, CancellationToken.None);
                _d3d12FallbackMdiPsDxil.Add((bindless, extended), psDxil);
            }

            var targetFormats = PbrTargetFormats(pass, ssr);
            var state = BuildFallbackPbrState(stateKey, stencil);
            var vsStage = new ShaderPreviewStage(vsDxil, [], []) { EntryPoint = "FallbackPbrMdiVs" };
            var psStage = new ShaderPreviewStage(psDxil, [], []) { EntryPoint = "FallbackPbrMdiPs" };
            var desc = new PreviewGraphicsPipelineDesc(
                Vertex: vsStage,
                Fragment: psStage,
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: false,
                ColorTargetCount: targetFormats.Length,
                ColorTargetFormats: targetFormats,
                NativeVertex: new PreviewNativeShaderStage(PreviewShaderIrFormat.Dxil, vsDxil, "FallbackPbrMdiVs") { IsEngineInternal = true },
                NativeFragment: new PreviewNativeShaderStage(PreviewShaderIrFormat.Dxil, psDxil, "FallbackPbrMdiPs") { IsEngineInternal = true },
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout);

            var pipeline = _device.CreateGraphicsPipeline(desc);
            cache.Add(key, pipeline);
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetVulkanFallbackMdiPipeline(
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            bool bindless,
            bool extended,
            ShaderPreviewStencil? stencil,
            PbrPass pass,
            bool ssr)
        {
            if (UsesD3D12RootConstantMdi)
            {
                return GetD3D12FallbackMdiPipeline(stateKey, frontCounterClockwise, vertexLayout, bindless, extended, stencil, pass, ssr);
            }

            var cache = bindless ? _vkFallbackMdiBindlessPipelines : _vkFallbackMdiNonBindlessPipelines;
            if (bindless && _vkBindlessPipelineCapacity < _vkBindlessSlots.Count)
            {
                InvalidateVulkanBindlessPipelines();
            }

            var key = new VulkanMdiPipelineKey(stateKey, frontCounterClockwise, vertexLayout, pass, ssr, extended, stencil);
            if (cache.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var targetProfile = _device is VulkanPreviewDevice vkProfile
                ? vkProfile.ShaderTargetProfile
                : throw new NotSupportedException($"Pretranslated Vulkan MDI pipelines require Vulkan target profile ({_device.BackendName}).");
            var layoutMode = extended ? FallbackMdiLayoutMode.Extended : FallbackMdiLayoutMode.Standard;

            if (!_vkFallbackMdiVsSpirV.TryGetValue(extended, out var vsSpirV))
            {
                var vsBytes = SceneRendererBuiltinShaders.FallbackPbrVs;
                var vsProg = DxbcProgramCache.GetOrParse(ShaderArtifactShareHub.Default, vsBytes, GetShaderContentDigest(vsBytes));
                vsSpirV = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(
                    vsProg, targetProfile, bindless: false, layoutMode);
                _vkFallbackMdiVsSpirV.Add(extended, vsSpirV);
            }
            var fragment = GetPbrFragment(pass);
            if (!_vkFallbackMdiPsSpirV.TryGetValue((pass, bindless, extended), out var psSpirV))
            {
                var psProg = DxbcProgramCache.GetOrParse(
                    ShaderArtifactShareHub.Default,
                    fragment.Bytecode,
                    GetShaderContentDigest(fragment.Bytecode));
                psSpirV = VulkanDxbcToSpirVTranslator.TranslateFallbackPbrMdi(
                    psProg, targetProfile, bindless, layoutMode);
                _vkFallbackMdiPsSpirV.Add((pass, bindless, extended), psSpirV);
            }
            int runtimeTexCount = 0;
            if (bindless)
            {
                if (_vkBindlessPipelineCapacity == 0)
                {
                    int minNeeded = Math.Max(64, _vkBindlessSlots.Count);
                    int rounded = (int)BitOperations.RoundUpToPowerOf2((uint)minNeeded);
                    _vkBindlessPipelineCapacity = Math.Min(_device.Capabilities.MaxBindlessTextures, Math.Max(_vkBindlessSlots.Count, Math.Max(256, rounded)));
                }
                runtimeTexCount = _vkBindlessPipelineCapacity;
            }

            var state = BuildFallbackPbrState(stateKey, stencil);

            var desc = new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrVs),
                Fragment: fragment,
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: false,
                ColorTargetCount: PbrTargetFormats(pass, ssr).Length,
                ColorTargetFormats: PbrTargetFormats(pass, ssr),
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout);

            var pipeline = _device.CreatePretranslatedGraphicsPipeline(desc, vsSpirV, psSpirV, runtimeTexCount);
            cache.Add(key, pipeline);
            return pipeline;
        }

        private unsafe int UploadVulkanMdiDrawDataArena(ReadOnlySpan<FallbackMdiDrawData> draws)
        {
            BeginVulkanMdiArenaFrame();
            int count = draws.Length;
            if (count <= 0)
            {
                return 0;
            }

            int desiredMinCap = checked(count * VulkanMdiArenaRingMultiplier);
            bool needNewBuffer = !_vkMdiDrawDataBuffer.IsValid || desiredMinCap > _vkMdiDrawCapacity;
            if (needNewBuffer)
            {
                int newCap = GrowCapacity(_vkMdiDrawCapacity, desiredMinCap, 1024 * VulkanMdiArenaRingMultiplier);
                ReleaseBuffer(_vkMdiDrawDataBuffer);
                int byteCount = checked(newCap * FallbackMdiDrawData.SizeInBytes);
                byte[] zeros = BigArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    zeros.AsSpan(0, byteCount).Clear();
                    _vkMdiDrawDataBuffer = _device.CreateBuffer(
                        zeros.AsSpan(0, byteCount),
                        PreviewBufferKind.StructuredShaderResource,
                        mutable: true,
                        structureStride: FallbackMdiDrawData.SizeInBytes);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(zeros);
                }
                _vkMdiDrawCapacity = newCap;
                _vkMdiDrawCursor = 0;
            }

            bool noOverwrite = _vkMdiDrawCursor > 0 && _vkMdiDrawCursor + count <= _vkMdiDrawCapacity;
            if (!noOverwrite)
            {
                _vkMdiDrawCursor = 0;
            }

            int baseIdx = _vkMdiDrawCursor;
            int writtenBytes = 0;
            using (BeginTimingPhase(FrameTimingPhase.BufferUpload))
            {
                nint mapped = _device.MapDynamicBuffer(_vkMdiDrawDataBuffer, noOverwrite);
                try
                {
                    var dst = new Span<FallbackMdiDrawData>((FallbackMdiDrawData*)mapped + baseIdx, count);
                    draws.CopyTo(dst);
                    writtenBytes = checked(count * FallbackMdiDrawData.SizeInBytes);
                    _bufferRangeWriter?.RecordMappedWrite(_vkMdiDrawDataBuffer, checked(baseIdx * FallbackMdiDrawData.SizeInBytes), writtenBytes);
                }
                finally
                {
                    _device.UnmapDynamicBuffer(_vkMdiDrawDataBuffer, writtenBytes);
                }
            }
            _vkMdiDrawCursor = baseIdx + count;
            return baseIdx;
        }

        private unsafe int UploadVulkanMdiExtendedDrawDataArena(ReadOnlySpan<FallbackMdiExtendedDrawData> draws)
        {
            BeginVulkanMdiArenaFrame();
            int count = draws.Length;
            if (count <= 0)
            {
                return 0;
            }

            int desiredMinCap = checked(count * VulkanMdiArenaRingMultiplier);
            bool needNewBuffer = !_vkMdiExtendedDrawDataBuffer.IsValid || desiredMinCap > _vkMdiExtDrawCapacity;
            if (needNewBuffer)
            {
                int newCap = GrowCapacity(_vkMdiExtDrawCapacity, desiredMinCap, 256 * VulkanMdiArenaRingMultiplier);
                ReleaseBuffer(_vkMdiExtendedDrawDataBuffer);
                int byteCount = checked(newCap * FallbackMdiExtendedDrawData.SizeInBytes);
                byte[] zeros = BigArrayPool<byte>.Shared.Rent(byteCount);
                try
                {
                    zeros.AsSpan(0, byteCount).Clear();
                    _vkMdiExtendedDrawDataBuffer = _device.CreateBuffer(
                        zeros.AsSpan(0, byteCount),
                        PreviewBufferKind.StructuredShaderResource,
                        mutable: true,
                        structureStride: FallbackMdiExtendedDrawData.SizeInBytes);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(zeros);
                }
                _vkMdiExtDrawCapacity = newCap;
                _vkMdiExtDrawCursor = 0;
            }

            bool noOverwrite = _vkMdiExtDrawCursor > 0 && _vkMdiExtDrawCursor + count <= _vkMdiExtDrawCapacity;
            if (!noOverwrite)
            {
                _vkMdiExtDrawCursor = 0;
            }

            int baseIdx = _vkMdiExtDrawCursor;
            int writtenBytes = 0;
            using (BeginTimingPhase(FrameTimingPhase.BufferUpload))
            {
                nint mapped = _device.MapDynamicBuffer(_vkMdiExtendedDrawDataBuffer, noOverwrite);
                try
                {
                    var dst = new Span<FallbackMdiExtendedDrawData>((FallbackMdiExtendedDrawData*)mapped + baseIdx, count);
                    draws.CopyTo(dst);
                    writtenBytes = checked(count * FallbackMdiExtendedDrawData.SizeInBytes);
                    _bufferRangeWriter?.RecordMappedWrite(_vkMdiExtendedDrawDataBuffer, checked(baseIdx * FallbackMdiExtendedDrawData.SizeInBytes), writtenBytes);
                }
                finally
                {
                    _device.UnmapDynamicBuffer(_vkMdiExtendedDrawDataBuffer, writtenBytes);
                }
            }
            _vkMdiExtDrawCursor = baseIdx + count;
            return baseIdx;
        }

        private void WriteInstancedMdiCommand(int commandIndex, int indexCount, int instanceCount, int startIndex, int firstInstance)
        {
            Span<uint> command = _cpuMdiCommands.AsSpan(checked(commandIndex * 5), 5);
            // The CPU scratch is also the exact image of the last upload. Invalidate before
            // the first changed word, including writes to a chunk that might later be rolled back.
            if (commandIndex < _residentVulkanCommands.Count)
            {
                if (command[0] == (uint)indexCount && command[1] == (uint)instanceCount &&
                    command[2] == (uint)startIndex && command[3] == 0 && command[4] == (uint)firstInstance)
                    return;
                _residentVulkanCommands = default;
            }
            command[0] = checked((uint)indexCount);
            command[1] = checked((uint)instanceCount);
            command[2] = checked((uint)startIndex);
            command[3] = 0;
            command[4] = checked((uint)firstInstance);
        }

        private int UploadVulkanMdiCommandsArena(int cmdCount)
        {
            BeginVulkanMdiArenaFrame();
            if (cmdCount <= 0)
            {
                return 0;
            }
            if (_residentVulkanCommands.Count == cmdCount && _residentVulkanCommands.Buffer == _vkMdiIndirectBuffer)
            {
                return _vkMdiCmdCursor - cmdCount;
            }
            _residentVulkanCommands = default;
            var commandWords = _cpuMdiCommands.AsSpan(0, checked(cmdCount * 5));

            int desiredMinCap = checked(cmdCount * VulkanMdiArenaRingMultiplier);
            if (!_vkMdiIndirectBuffer.IsValid || desiredMinCap > _vkMdiCmdCapacity)
            {
                int newCap = GrowCapacity(_vkMdiCmdCapacity, desiredMinCap, 1024 * VulkanMdiArenaRingMultiplier);
                if (_vkMdiIndirectBuffer.IsValid)
                {
                    _device.DestroyIndirectArgumentsBuffer(_vkMdiIndirectBuffer);
                }
                _vkMdiIndirectBuffer = _device.CreateIndirectArgumentsBuffer(newCap);
                _vkMdiCmdCapacity = newCap;
                _vkMdiCmdCursor = 0;
            }

            bool noOverwrite = _vkMdiCmdCursor > 0 && cmdCount <= _vkMdiCmdCapacity - _vkMdiCmdCursor;
            if (!noOverwrite)
            {
                _vkMdiCmdCursor = 0;
            }

            int baseCmd = _vkMdiCmdCursor;
            _device.UpdateIndirectArgumentsBufferRange(_vkMdiIndirectBuffer, baseCmd, commandWords, noOverwrite);
            _vkMdiCmdCursor = baseCmd + cmdCount;
            if (_device.BackendKind == ShaderPreviewBackendKind.Vulkan)
                _residentVulkanCommands = (_vkMdiIndirectBuffer, cmdCount);
            return baseCmd;
        }

        private int UploadD3D12MdiCommandsArena(ReadOnlySpan<uint> commandWords)
        {
            BeginVulkanMdiArenaFrame();
            const int strideUInts = D3D12GpuDrivenShaders.FallbackMdiCommandUIntStride;
            const int strideBytes = D3D12GpuDrivenShaders.FallbackMdiCommandByteStride;
            int cmdCount = commandWords.Length / strideUInts;
            if (cmdCount <= 0)
            {
                return 0;
            }
            if (_device is not D3D12PreviewDevice d3d12)
            {
                throw new InvalidOperationException("D3D12 root-constant indirect command arena requires a Direct3D 12 device.");
            }

            int desiredMinCap = checked(cmdCount * VulkanMdiArenaRingMultiplier);
            if (!_d3d12MdiIndirectBuffer.IsValid || desiredMinCap > _d3d12MdiCmdCapacity)
            {
                int newCap = GrowCapacity(_d3d12MdiCmdCapacity, desiredMinCap, 1024 * VulkanMdiArenaRingMultiplier);
                if (_d3d12MdiIndirectBuffer.IsValid)
                {
                    _device.DestroyIndirectArgumentsBuffer(_d3d12MdiIndirectBuffer);
                }
                _d3d12MdiIndirectBuffer = d3d12.CreateIndirectArgumentsBufferWithStride(newCap, strideBytes);
                _d3d12MdiCmdCapacity = newCap;
                _d3d12MdiCmdCursor = 0;
            }

            bool noOverwrite = _d3d12MdiCmdCursor > 0 && _d3d12MdiCmdCursor + cmdCount <= _d3d12MdiCmdCapacity;
            if (!noOverwrite)
            {
                _d3d12MdiCmdCursor = 0;
            }

            int baseCmd = _d3d12MdiCmdCursor;
            d3d12.UpdateIndirectArgumentsBufferBytes(_d3d12MdiIndirectBuffer, (long)baseCmd * strideBytes, commandWords);
            _d3d12MdiCmdCursor = baseCmd + cmdCount;
            return baseCmd;
        }

        private const FallbackSurfaceFlags ExtendedMdiFlags =
            FallbackSurfaceFlags.SpecularWorkflow
            | FallbackSurfaceFlags.HasDetailAlbedoMap
            | FallbackSurfaceFlags.HasDetailNormalMap
            | FallbackSurfaceFlags.HasHeightMap
            | FallbackSurfaceFlags.HasClearCoat
            | FallbackSurfaceFlags.HasAnisotropy
            | FallbackSurfaceFlags.HasTransmission
            | FallbackSurfaceFlags.HasSubsurface;

        private static bool RequiresExtendedFallbackBinding(FallbackSceneMaterial material) =>
            material.OwnsExtendedCbBuffer
            || (material.StaticFlags & ExtendedMdiFlags) != 0
            || material.DetailAlbedoMap.Image.IsValid
            || material.DetailNormalMap.Image.IsValid
            || material.HeightMap.Image.IsValid;

        private GpuSamplerHandle ResolveEffectiveFallbackSampler(GpuSamplerHandle handle, GpuSamplerHandle baseFallback) =>
            handle.IsValid ? handle : baseFallback;

        private bool SameFallbackMaterialSamplers(FallbackSceneMaterial firstMat, FallbackSceneMaterial candMat)
        {
            var fb0 = ResolveEffectiveFallbackSampler(firstMat.MaterialSampler, _fallbackLinearWrapSampler);
            var fb1 = ResolveEffectiveFallbackSampler(candMat.MaterialSampler, _fallbackLinearWrapSampler);
            return fb0 == fb1
                && ResolveEffectiveFallbackSampler(firstMat.NormalSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.NormalSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.MaskSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.MaskSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.EmissionSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.EmissionSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.DetailAlbedoSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.DetailAlbedoSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.DetailNormalSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.DetailNormalSampler, fb1)
                && ResolveEffectiveFallbackSampler(firstMat.HeightSampler, fb0) == ResolveEffectiveFallbackSampler(candMat.HeightSampler, fb1);
        }

        private bool TryBuildFallbackMdiDrawData(
            in Scene3DShaderDraw draw,
            FallbackSceneMaterial material,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool isMirrored,
            bool bindless,
            out FallbackMdiDrawData data)
        {
            data = new FallbackMdiDrawData
            {
                ObjectCb = BuildFallbackObjectCb(in draw, material, frameCtx, in drawCtx, isMirrored)
            };
            if (!bindless)
            {
                return true;
            }

            var baseTex = material.BaseMap.Image.IsValid ? material.BaseMap.Image : _fallbackWhiteTex.Image;
            var normTex = material.NormalMap.Image.IsValid ? material.NormalMap.Image : _fallbackNormalTex.Image;
            var maskTex = material.MaskMap.Image.IsValid ? material.MaskMap.Image : _fallbackWhiteTex.Image;
            var emisTex = material.EmissionMap.Image.IsValid ? material.EmissionMap.Image : _fallbackWhiteTex.Image;
            var lm = drawCtx.Lightmap;
            var lmColorTex = lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image;
            var lmDirTex = lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image;
            var lmShadowTex = lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image;

            if (!TryRegisterVulkanBindlessTexture(baseTex, out data.BaseMapIdx)
                || !TryRegisterVulkanBindlessTexture(normTex, out data.NormalMapIdx)
                || !TryRegisterVulkanBindlessTexture(maskTex, out data.MaskMapIdx)
                || !TryRegisterVulkanBindlessTexture(emisTex, out data.EmissionMapIdx)
                || !TryRegisterVulkanBindlessTexture(lmColorTex, out data.LightmapIdx)
                || !TryRegisterVulkanBindlessTexture(lmDirTex, out data.LightmapDirIdx)
                || !TryRegisterVulkanBindlessTexture(lmShadowTex, out data.ShadowMaskIdx))
            {
                return false;
            }
            return true;
        }

        private bool TryBuildFallbackMdiExtendedDrawData(
            in Scene3DShaderDraw draw,
            FallbackSceneMaterial material,
            SceneFrameContext frameCtx,
            in DrawContext drawCtx,
            bool isMirrored,
            bool bindless,
            out FallbackMdiExtendedDrawData data)
        {
            data = new FallbackMdiExtendedDrawData
            {
                ObjectCb = BuildFallbackObjectCb(in draw, material, frameCtx, in drawCtx, isMirrored),
                ExtendedCb = material.OwnsExtendedCbBuffer ? material.ExtendedCb : FallbackExtendedCb.CreateDefault()
            };
            if (!bindless)
            {
                return true;
            }

            var baseTex = material.BaseMap.Image.IsValid ? material.BaseMap.Image : _fallbackWhiteTex.Image;
            var normTex = material.NormalMap.Image.IsValid ? material.NormalMap.Image : _fallbackNormalTex.Image;
            var maskTex = material.MaskMap.Image.IsValid ? material.MaskMap.Image : _fallbackWhiteTex.Image;
            var emisTex = material.EmissionMap.Image.IsValid ? material.EmissionMap.Image : _fallbackWhiteTex.Image;
            var lm = drawCtx.Lightmap;
            var lmColorTex = lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image;
            var lmDirTex = lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image;
            var lmShadowTex = lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image;
            var detailAlbedoTex = material.DetailAlbedoMap.Image.IsValid ? material.DetailAlbedoMap.Image : _fallbackWhiteTex.Image;
            var detailNormalTex = material.DetailNormalMap.Image.IsValid ? material.DetailNormalMap.Image : _fallbackNormalTex.Image;
            var heightTex = material.HeightMap.Image.IsValid ? material.HeightMap.Image : _fallbackWhiteTex.Image;

            if (!TryRegisterVulkanBindlessTexture(baseTex, out data.BaseMapIdx)
                || !TryRegisterVulkanBindlessTexture(normTex, out data.NormalMapIdx)
                || !TryRegisterVulkanBindlessTexture(maskTex, out data.MaskMapIdx)
                || !TryRegisterVulkanBindlessTexture(emisTex, out data.EmissionMapIdx)
                || !TryRegisterVulkanBindlessTexture(lmColorTex, out data.LightmapIdx)
                || !TryRegisterVulkanBindlessTexture(lmDirTex, out data.LightmapDirIdx)
                || !TryRegisterVulkanBindlessTexture(lmShadowTex, out data.ShadowMaskIdx)
                || !TryRegisterVulkanBindlessTexture(detailAlbedoTex, out data.DetailAlbedoMapIdx)
                || !TryRegisterVulkanBindlessTexture(detailNormalTex, out data.DetailNormalMapIdx)
                || !TryRegisterVulkanBindlessTexture(heightTex, out data.HeightMapIdx))
            {
                return false;
            }
            return true;
        }

        private bool CanMergeFallbackMdiDraw(
            in Scene3DShaderDraw first,
            FallbackSceneMaterial firstMat,
            bool firstIsExtended,
            in SceneMesh firstMesh,
            PreviewVertexLayoutKind firstLayout,
            GpuTextureHandle firstSpecImg,
            in DrawContext firstDrawCtx,
            int firstLmIdx,
            bool firstIsMirrored,
            in Scene3DShaderDraw candidate,
            SceneFrameContext frameCtx,
            bool bindless,
            out FallbackSceneMaterial candMat,
            out DrawContext candDrawCtx)
        {
            candMat = null!;
            candDrawCtx = default;
            if (!candidate.IsFallbackPbr
                || first.HeightFog != null
                || candidate.HeightFog != null
                || IsMirroredTransform(candidate.WorldUnity) != firstIsMirrored)
            {
                return false;
            }
            candMat = GetFallbackMaterialByKey(candidate.MaterialKey);
            if (RequiresExtendedFallbackBinding(candMat) != firstIsExtended)
            {
                return false;
            }
            if (!ReferenceEquals(candMat.HdrpLit, firstMat.HdrpLit))
                return false;
            if (candMat.PipelineStateKey != firstMat.PipelineStateKey
                || candMat.Data.Stencil != firstMat.Data.Stencil
                || candMat.Transparent != firstMat.Transparent
                || UsesHdrpLit(frameCtx, candMat) != UsesHdrpLit(frameCtx, firstMat))
            {
                return false;
            }
            if (!SameFallbackMaterialSamplers(firstMat, candMat))
            {
                return false;
            }
            ref readonly var candMesh = ref GetMeshByKey(candidate.MeshKey);
            var candLayout = ResolveMeshVertexLayout(in candMesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            if (!SameSharedGeometryBuffers(in firstMesh, in candMesh, firstLayout, candLayout))
            {
                return false;
            }
            if (!bindless && candidate.MaterialKey != first.MaterialKey)
            {
                return false;
            }

            ResolvePerDrawEnvironment(in candidate, frameCtx, ref candDrawCtx);
            var candSpecImg = candDrawCtx.SpecCube.Image.IsValid ? candDrawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            if (candSpecImg != firstSpecImg
                || candDrawCtx.SpecCube1.Image != firstDrawCtx.SpecCube1.Image
                || candDrawCtx.SpecCubeBoxMin != firstDrawCtx.SpecCubeBoxMin
                || candDrawCtx.SpecCubeBoxMax != firstDrawCtx.SpecCubeBoxMax
                || candDrawCtx.SpecCubeProbePos != firstDrawCtx.SpecCubeProbePos
                || candDrawCtx.SpecCubeRotation != firstDrawCtx.SpecCubeRotation
                || candDrawCtx.SpecCube1BoxMin != firstDrawCtx.SpecCube1BoxMin
                || candDrawCtx.SpecCube1BoxMax != firstDrawCtx.SpecCube1BoxMax
                || candDrawCtx.SpecCube1ProbePos != firstDrawCtx.SpecCube1ProbePos
                || candDrawCtx.SpecCube1Rotation != firstDrawCtx.SpecCube1Rotation
                || candDrawCtx.Draw.HasProbeAnchor != firstDrawCtx.Draw.HasProbeAnchor
                || candDrawCtx.SpecCubeHdrLinear != firstDrawCtx.SpecCubeHdrLinear
                || candDrawCtx.SpecCube1HdrLinear != firstDrawCtx.SpecCube1HdrLinear
                || candDrawCtx.SpecCubeHdrFallback != firstDrawCtx.SpecCubeHdrFallback
                || candDrawCtx.HdrpFirstProbe != firstDrawCtx.HdrpFirstProbe
                || candDrawCtx.HdrpSecondProbe != firstDrawCtx.HdrpSecondProbe)
            {
                return false;
            }
            if (!bindless && (candDrawCtx.Lightmap?.Index ?? -1) != firstLmIdx)
            {
                return false;
            }
            return true;
        }

        private void DrawFallbackPbrVulkanMdiGroup(
            GpuTextureHandle colorTarget,
            in Scene3DShaderDraw firstDraw,
            FallbackSceneMaterial firstMat,
            in SceneMesh firstMesh,
            SceneFrameContext frameCtx,
            in DrawContext firstDrawCtx,
            bool isMirrored,
            bool bindless,
            bool extended,
            GpuIndirectBufferHandle indirectBuffer,
            int indirectCmdOffset,
            int drawCount,
            int itemCount,
            GpuComputeBufferHandle countBuffer,
            int countWordOffset,
            ref PassBindState bindState,
            ref bool vkBindlessBound,
            GpuBufferHandle drawDataBufferOverride = default,
            DirectMdiBypassCommand? singleDirectCmd = null)
        {
            EnsureFallbackPbrResources();

            var layout = ResolveMeshVertexLayout(in firstMesh, depthOrShadowPass: false, canUseSplitDepth20: false);
            var pass = SelectPbrPass(frameCtx, firstMat, in firstDrawCtx);
            bool ssr = frameCtx.HdrpLitSsr && !firstMat.Transparent && pass != PbrPass.Standard;
            var stencil = firstMat.Data.Stencil;
            byte stencilRef = stencil?.Reference ?? 0;
            var pipeline = GetVulkanFallbackMdiPipeline(
                firstMat.PipelineStateKey,
                frontCounterClockwise: !isMirrored,
                layout,
                bindless,
                extended,
                stencil,
                pass,
                ssr);

            bool pipelineChanged = !bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef;
            if (pipelineChanged)
            {
                _device.SetRenderPass(CreatePbrRenderPass(frameCtx, colorTarget, pipeline, pass, ssr) with
                {
                    StencilReference = stencilRef
                });
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
                bindState.LastMaterialPass = null;
            }

            BindMeshGeometryZeroIndexOffset(in firstMesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            var scaledSpecCubeHdr = ScaleFallbackSpecCubeHdr(firstDrawCtx.SpecCubeHdrFallback, ResolveFallbackHdrpExposureScale(frameCtx));
            UpdateFallbackSpecCubeHdrIfChanged(scaledSpecCubeHdr, ref bindState);

            var matSampler = ResolveEffectiveFallbackSampler(firstMat.MaterialSampler, _fallbackLinearWrapSampler);
            var normSampler = ResolveEffectiveFallbackSampler(firstMat.NormalSampler, matSampler);
            var maskSampler = ResolveEffectiveFallbackSampler(firstMat.MaskSampler, matSampler);
            var emisSampler = ResolveEffectiveFallbackSampler(firstMat.EmissionSampler, matSampler);
            var detailAlbedoSampler = ResolveEffectiveFallbackSampler(firstMat.DetailAlbedoSampler, matSampler);
            var detailNormalSampler = ResolveEffectiveFallbackSampler(firstMat.DetailNormalSampler, matSampler);
            var heightSampler = ResolveEffectiveFallbackSampler(firstMat.HeightSampler, matSampler);

            if (!bindState.IsFallbackBound || pipelineChanged)
            {
                BindCurrentFallbackFrameCb(ref bindState);
                var shadowTex = frameCtx.ShadowActive && _shadowMap.IsValid ? _shadowMap : _fallbackEmptyShadowMap;
                var shadowCmp = frameCtx.ShadowActive && _shadowComparisonSampler.IsValid ? _shadowComparisonSampler : _fallbackShadowCmpSampler;
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMapSlot, shadowTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowCmpSamplerSlot, shadowCmp);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearClampSamplerSlot, _fallbackLinearClampSampler);
                if (!extended && _fallbackDefaultExtendedCb.IsValid)
                {
                    SetConstantBufferTracked(ref bindState, trackBindState: true, ShaderPreviewProgramKind.Pixel, FallbackExtendedCb.Slot, _fallbackDefaultExtendedCb);
                }
                BindHdrpLitTexture(frameCtx, firstMat);

                bindState.IsFallbackBound = true;
                bindState.LastFallbackSampler = default;
                bindState.LastFallbackMaterialKey = int.MinValue;
                bindState.LastLightmapIndex = int.MinValue;
                bindState.LastSpecCubeImage = default;
                bindState.LastSpecCube1Image = default;
            }
            else if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }

            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLinearSamplerSlot, matSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalSamplerSlot, normSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskSamplerSlot, maskSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionSamplerSlot, emisSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailAlbedoSamplerSlot, detailAlbedoSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailNormalSamplerSlot, detailNormalSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackHeightSamplerSlot, heightSampler);
            bindState.LastFallbackSampler = matSampler;

            var specImg = firstDrawCtx.SpecCube.Image.IsValid ? firstDrawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
            BindPbrReflection(frameCtx, firstMat, in firstDrawCtx, specImg, ref bindState);
            if (_fallbackFrameRingValidSeq != _renderCallSeq && EnsureCbRingBuffer())
            {
                BindCurrentFallbackFrameCb(ref bindState);
            }
            if (firstMat.HdrpLit is { } lit) BindHdrpLitMaterial(frameCtx, lit);

            var drawDataBuffer = drawDataBufferOverride.IsValid
                ? drawDataBufferOverride
                : (extended ? _vkMdiExtendedDrawDataBuffer : _vkMdiDrawDataBuffer);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, VulkanDxbcToSpirVTranslator.FallbackMdiDrawDataSlot, drawDataBuffer);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, VulkanDxbcToSpirVTranslator.FallbackMdiDrawDataSlot, drawDataBuffer);

            if (bindless)
            {
                if (!UsesDeviceGlobalBindlessIndices
                    && (!vkBindlessBound
                        || _vkBindlessLastBoundCount != _vkBindlessSlots.Count
                        || _vkBindlessLastBoundSeq != _renderCallSeq))
                {
                    BindVulkanBindlessTextureTable();
                    vkBindlessBound = true;
                }
            }
            else
            {
                if (bindState.LastFallbackMaterialKey != firstDraw.MaterialKey)
                {
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackBaseMapSlot,
                        firstMat.BaseMap.Image.IsValid ? firstMat.BaseMap.Image : _fallbackWhiteTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackNormalMapSlot,
                        firstMat.NormalMap.Image.IsValid ? firstMat.NormalMap.Image : _fallbackNormalTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackMaskMapSlot,
                        firstMat.MaskMap.Image.IsValid ? firstMat.MaskMap.Image : _fallbackWhiteTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackEmissionMapSlot,
                        firstMat.EmissionMap.Image.IsValid ? firstMat.EmissionMap.Image : _fallbackWhiteTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailAlbedoMapSlot,
                        extended && firstMat.DetailAlbedoMap.Image.IsValid ? firstMat.DetailAlbedoMap.Image : _fallbackWhiteTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackDetailNormalMapSlot,
                        extended && firstMat.DetailNormalMap.Image.IsValid ? firstMat.DetailNormalMap.Image : _fallbackNormalTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackHeightMapSlot,
                        extended && firstMat.HeightMap.Image.IsValid ? firstMat.HeightMap.Image : _fallbackWhiteTex.Image);
                    bindState.LastFallbackMaterialKey = firstDraw.MaterialKey;
                }
                int effectiveLmIdx = firstDrawCtx.Lightmap?.Index ?? -1;
                if (bindState.LastLightmapIndex != effectiveLmIdx)
                {
                    var lm = firstDrawCtx.Lightmap;
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapSlot,
                        lm is { Color.Image.IsValid: true } ? lm.Color.Image : _fallbackWhiteTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackLightmapDirSlot,
                        lm is { Dir.Image.IsValid: true } ? lm.Dir.Image : _fallbackDirLightmapTex.Image);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.FallbackShadowMaskSlot,
                        lm is { ShadowMask.Image.IsValid: true } ? lm.ShadowMask.Image : _fallbackWhiteTex.Image);
                    bindState.LastLightmapIndex = effectiveLmIdx;
                }
            }

            if (_device is D3D12PreviewDevice d3d12)
            {
                const int strideBytes = D3D12GpuDrivenShaders.FallbackMdiCommandByteStride;
                if (countBuffer.IsValid)
                {
                    d3d12.MultiDrawIndexedIndirectCountWithRootConstants(
                        indirectBuffer,
                        checked(indirectCmdOffset * strideBytes),
                        countBuffer,
                        checked(countWordOffset * sizeof(uint)),
                        drawCount,
                        num32BitConstants: 1,
                        destOffsetIn32BitValues: 0,
                        byteStride: strideBytes);
                    RecordVulkanMdiTelemetry(itemCount, bindlessActive: bindless, indirectCountActive: true, commandCount: drawCount);
                }
                else if (drawCount == 1 && singleDirectCmd is { } direct)
                {
                    uint drawBase = direct.DrawDataBase;
                    _device.SetPushConstants(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref drawBase, 1)));
                    _device.DrawIndexedInstanced(direct.IndexCount, direct.InstanceCount, direct.StartIndex, direct.BaseVertex, 0);
                    RecordDirectDrawBypassTelemetry(itemCount, bindlessActive: bindless);
                }
                else
                {
                    d3d12.MultiDrawIndexedIndirectWithRootConstants(
                        indirectBuffer,
                        checked(indirectCmdOffset * strideBytes),
                        drawCount,
                        num32BitConstants: 1,
                        destOffsetIn32BitValues: 0,
                        byteStride: strideBytes);
                    RecordVulkanMdiTelemetry(itemCount, bindlessActive: bindless, indirectCountActive: false, commandCount: drawCount);
                }
            }
            else if (countBuffer.IsValid)
            {
                _device.MultiDrawIndexedIndirectCount(
                    indirectBuffer,
                    checked(indirectCmdOffset * 20),
                    countBuffer,
                    checked(countWordOffset * sizeof(uint)),
                    drawCount);
                RecordVulkanMdiTelemetry(itemCount, bindlessActive: bindless, indirectCountActive: true, commandCount: drawCount);
            }
            else
            {
                _device.MultiDrawIndexedIndirect(indirectBuffer, checked(indirectCmdOffset * 20), drawCount);
                RecordVulkanMdiTelemetry(itemCount, bindlessActive: bindless, indirectCountActive: false, commandCount: drawCount);
            }
            LastFrameDrawCallCount++;
        }

        private void ResetVulkanMdiSceneBuffers()
        {
            _residentVulkanCommands = default;
            ReleaseStaticVulkanMdiBuffers();
            ReleaseStaticVulkanCullMdiBuffers();
            if (_vkMdiIndirectBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_vkMdiIndirectBuffer);
            }
            if (_d3d12MdiIndirectBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_d3d12MdiIndirectBuffer);
            }
            ReleaseBuffer(_vkMdiDrawDataBuffer);
            ReleaseBuffer(_vkMdiExtendedDrawDataBuffer);

            if (UsesDeviceGlobalBindlessIndices)
            {
                foreach (var handle in _vkBindlessSlotByHandle.Keys)
                {
                    _device.FreeGlobalBindlessTextureIndex(handle);
                }
            }

            _d3d12MdiOpaquePipelines.Clear();
            _d3d12MdiSinglePassHdrpGBufferPipelines.Clear();
            _d3d12MdiRealShadowCasterPipelines.Clear();
            _vkBindlessSlotByHandle.Clear();
            _vkBindlessSlots.Clear();
            _vkBindlessRetiredSlots.Clear();
            _vkBindlessLastBoundCount = -1;
            _vkBindlessLastBoundSeq = -1;
            _vkBindlessMutationVersion++;

            _vkMdiDrawDataBuffer = default;
            _vkMdiDrawCapacity = 0;
            _vkMdiDrawCursor = 0;
            _vkMdiExtendedDrawDataBuffer = default;
            _vkMdiExtDrawCapacity = 0;
            _vkMdiExtDrawCursor = 0;
            _vkMdiIndirectBuffer = default;
            _vkMdiCmdCapacity = 0;
            _vkMdiCmdCursor = 0;
            _d3d12MdiIndirectBuffer = default;
            _d3d12MdiCmdCapacity = 0;
            _d3d12MdiCmdCursor = 0;
            _vkMdiArenaFrameSeq = -1;
            _cpuFallbackMdiDraws = Array.Empty<FallbackMdiDrawData>();
            _cpuFallbackMdiExtendedDraws = Array.Empty<FallbackMdiExtendedDrawData>();
            _cpuMdiCommands = Array.Empty<uint>();
            _cpuD3d12MdiCommands = Array.Empty<uint>();
            _persistentMdiStdMirror = Array.Empty<FallbackMdiDrawData>();
            _persistentMdiExtMirror = Array.Empty<FallbackMdiExtendedDrawData>();
            _persistentMdiItemSlots = Array.Empty<PersistentMdiItemSlot>();
            _persistentCullStdMirror = Array.Empty<FallbackMdiDrawData>();
            _persistentCullExtMirror = Array.Empty<FallbackMdiExtendedDrawData>();
            _persistentCullInstancesMirror = Array.Empty<GpuCullInstanceInput>();
            _persistentCullItemSlots = Array.Empty<PersistentMdiItemSlot>();
        }

        internal static void PackFallbackInstancesScalar(
            ReadOnlySpan<Scene3DShaderDraw> items,
            bool hasLightmap,
            Span<FallbackInstanceData> destination)
        {
            var identitySt = new NumericsVector4(1f, 1f, 0f, 0f);
            for (int i = 0; i < items.Length; i++)
            {
                ref readonly var d = ref items[i];
                if (!NumericsMatrix4x4.Invert(d.WorldUnity, out var invWorld))
                {
                    invWorld = NumericsMatrix4x4.Identity;
                }
                var st = d.LightmapScaleOffset;
                destination[i] = new FallbackInstanceData
                {
                    ObjectToWorld = d.WorldUnity,
                    WorldToObject = invWorld,
                    LightmapST = hasLightmap && !(st.X == 0f && st.Y == 0f) ? st : identitySt
                };
            }
        }

        internal static void PackFallbackInstancesSimd(
            ReadOnlySpan<Scene3DShaderDraw> items,
            bool hasLightmap,
            Span<FallbackInstanceData> destination)
        {
            if (!Vector128.IsHardwareAccelerated)
            {
                PackFallbackInstancesScalar(items, hasLightmap, destination);
                return;
            }

            var identitySt = new NumericsVector4(1f, 1f, 0f, 0f);
            var shufYzxw = Vector128.Create(1, 2, 0, 3);
            var shufZxyw = Vector128.Create(2, 0, 1, 3);

            for (int i = 0; i < items.Length; i++)
            {
                ref readonly var d = ref items[i];
                var m = d.WorldUnity;
                NumericsMatrix4x4 invWorld;
                if (m.M14 == 0f && m.M24 == 0f && m.M34 == 0f && m.M44 == 1f)
                {
                    var r0 = Vector128.Create(m.M11, m.M12, m.M13, 0f);
                    var r1 = Vector128.Create(m.M21, m.M22, m.M23, 0f);
                    var r2 = Vector128.Create(m.M31, m.M32, m.M33, 0f);

                    var c0 = Vector128.Shuffle(r1, shufYzxw) * Vector128.Shuffle(r2, shufZxyw)
                           - Vector128.Shuffle(r1, shufZxyw) * Vector128.Shuffle(r2, shufYzxw);
                    float det = Vector128.Dot(r0, c0);
                    if (float.IsFinite(det) && MathF.Abs(det) > 1e-20f)
                    {
                        var c1 = Vector128.Shuffle(r2, shufYzxw) * Vector128.Shuffle(r0, shufZxyw)
                               - Vector128.Shuffle(r2, shufZxyw) * Vector128.Shuffle(r0, shufYzxw);
                        var c2 = Vector128.Shuffle(r0, shufYzxw) * Vector128.Shuffle(r1, shufZxyw)
                               - Vector128.Shuffle(r0, shufZxyw) * Vector128.Shuffle(r1, shufYzxw);
                        var invDet = Vector128.Create(1f / det);
                        var ic0 = c0 * invDet;
                        var ic1 = c1 * invDet;
                        var ic2 = c2 * invDet;

                        var ir0 = Vector128.Create(ic0.GetElement(0), ic1.GetElement(0), ic2.GetElement(0), 0f);
                        var ir1 = Vector128.Create(ic0.GetElement(1), ic1.GetElement(1), ic2.GetElement(1), 0f);
                        var ir2 = Vector128.Create(ic0.GetElement(2), ic1.GetElement(2), ic2.GetElement(2), 0f);
                        var ir3 = -(Vector128.Create(m.M41) * ir0
                                  + Vector128.Create(m.M42) * ir1
                                  + Vector128.Create(m.M43) * ir2);

                        invWorld = new NumericsMatrix4x4(
                            ir0.GetElement(0), ir0.GetElement(1), ir0.GetElement(2), 0f,
                            ir1.GetElement(0), ir1.GetElement(1), ir1.GetElement(2), 0f,
                            ir2.GetElement(0), ir2.GetElement(1), ir2.GetElement(2), 0f,
                            ir3.GetElement(0), ir3.GetElement(1), ir3.GetElement(2), 1f);
                    }
                    else if (!NumericsMatrix4x4.Invert(m, out invWorld))
                    {
                        invWorld = NumericsMatrix4x4.Identity;
                    }
                }
                else if (!NumericsMatrix4x4.Invert(m, out invWorld))
                {
                    invWorld = NumericsMatrix4x4.Identity;
                }

                var st = d.LightmapScaleOffset;
                destination[i] = new FallbackInstanceData
                {
                    ObjectToWorld = m,
                    WorldToObject = invWorld,
                    LightmapST = hasLightmap && !(st.X == 0f && st.Y == 0f) ? st : identitySt
                };
            }
        }

        private void DisposeVulkanMdiResources()
        {
            _residentVulkanCommands = default;
            ReleaseStaticVulkanMdiBuffers();
            ReleaseStaticVulkanCullMdiBuffers();
            foreach (var handle in _vkFallbackMdiBindlessPipelines.Values)
            {
                if (handle.IsValid) _device.DestroyGraphicsPipeline(handle);
            }
            foreach (var handle in _vkFallbackMdiNonBindlessPipelines.Values)
            {
                if (handle.IsValid) _device.DestroyGraphicsPipeline(handle);
            }
            foreach (var handle in _d3d12FallbackMdiBindlessPipelines.Values)
            {
                if (handle.IsValid) _device.DestroyGraphicsPipeline(handle);
            }
            foreach (var handle in _d3d12FallbackMdiNonBindlessPipelines.Values)
            {
                if (handle.IsValid) _device.DestroyGraphicsPipeline(handle);
            }
            if (_vkMdiIndirectBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_vkMdiIndirectBuffer);
            }
            if (_d3d12MdiIndirectBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_d3d12MdiIndirectBuffer);
            }
            ReleaseBuffer(_vkMdiDrawDataBuffer);
            ReleaseBuffer(_vkMdiExtendedDrawDataBuffer);
            ReleaseBuffer(_d3d12InstanceIdBuffer);

            if (UsesDeviceGlobalBindlessIndices)
            {
                foreach (var handle in _vkBindlessSlotByHandle.Keys)
                {
                    _device.FreeGlobalBindlessTextureIndex(handle);
                }
            }

            _vkFallbackMdiBindlessPipelines.Clear();
            _vkFallbackMdiNonBindlessPipelines.Clear();
            _vkFallbackMdiVsSpirV.Clear();
            _vkFallbackMdiPsSpirV.Clear();
            _d3d12FallbackMdiBindlessPipelines.Clear();
            _d3d12FallbackMdiNonBindlessPipelines.Clear();
            _d3d12FallbackMdiVsDxil.Clear();
            _d3d12FallbackMdiPsDxil.Clear();
            _d3d12MdiPatchedVsCache.Clear();
            _d3d12MdiOpaquePipelines.Clear();
            _d3d12MdiSinglePassHdrpGBufferPipelines.Clear();
            _d3d12MdiRealShadowCasterPipelines.Clear();
            _vkBindlessSlotByHandle.Clear();
            _vkBindlessSlots.Clear();
            _vkBindlessRetiredSlots.Clear();
            _vkBindlessBindScratch = Array.Empty<GpuTextureHandle>();
            _vkBindlessPipelineCapacity = 0;
            _vkBindlessLastBoundCount = -1;
            _vkBindlessLastBoundSeq = -1;

            _vkMdiDrawDataBuffer = default;
            _vkMdiDrawCapacity = 0;
            _vkMdiDrawCursor = 0;
            _vkMdiExtendedDrawDataBuffer = default;
            _vkMdiExtDrawCapacity = 0;
            _vkMdiExtDrawCursor = 0;
            _vkMdiIndirectBuffer = default;
            _vkMdiCmdCapacity = 0;
            _vkMdiCmdCursor = 0;
            _d3d12MdiIndirectBuffer = default;
            _d3d12MdiCmdCapacity = 0;
            _d3d12MdiCmdCursor = 0;
            _d3d12InstanceIdBuffer = default;
            _d3d12InstanceIdCapacity = 0;
            _vkMdiArenaFrameSeq = -1;
            _cpuFallbackMdiDraws = Array.Empty<FallbackMdiDrawData>();
            _cpuFallbackMdiExtendedDraws = Array.Empty<FallbackMdiExtendedDrawData>();
            _cpuMdiCommands = Array.Empty<uint>();
            _cpuD3d12MdiCommands = Array.Empty<uint>();
            _persistentMdiStdMirror = Array.Empty<FallbackMdiDrawData>();
            _persistentMdiExtMirror = Array.Empty<FallbackMdiExtendedDrawData>();
            _persistentMdiItemSlots = Array.Empty<PersistentMdiItemSlot>();
            _persistentCullStdMirror = Array.Empty<FallbackMdiDrawData>();
            _persistentCullExtMirror = Array.Empty<FallbackMdiExtendedDrawData>();
            _persistentCullItemSlots = Array.Empty<PersistentMdiItemSlot>();
            _dirtyStdSlotsScratch.Clear();
            _dirtyExtSlotsScratch.Clear();
            _dirtyCullInstanceSlotsScratch.Clear();
            _mdiUploadRangesScratch.Clear();
        }
    }
}
