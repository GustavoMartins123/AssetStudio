#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private const int GpuCullInitialBatchCapacity = 256;
        private const int GpuCullInitialInstanceCapacity = 1024;
        private const int GpuCullInitialUnityCbPoolBytes = 256 * 1024;
        private const int GpuCullMaxChunkDraws = 2048;
        private const float GpuCullHiZDepthBias = 1e-4f;

        private enum GpuCullBatchKind : byte
        {
            FallbackSingle = 0,
            FallbackInstanced = 1,
            RealSingle = 2,
            RealInstanced = 3,
            VulkanFallbackMdiGroup = 4
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct CompactMdiConstants
        {
            public uint StartDraw;
            public uint DrawCount;
            public uint ExpectedVisState;
            public uint OutBaseCmdOffset;
            public uint CounterWordOffset;
            public uint CompactMode;
            public uint Pad0;
            public uint Pad1;
        }

        private struct GpuCullBatchRecord
        {
            public int FirstItemIndex;
            public int BatchCount;
            public int IndirectArgSlot;
            public int VisibleIndicesBase;
            public int FirstRingSlice;
            public int FirstUnityCbSlice;
            public int UnityCbSliceCount;
            public int MdiInstanceStart;
            public int MdiOutCmdBase;
            public int MdiGroupCounterSlot;
            public GpuCullBatchKind Kind;
            public bool IsMirrored;
            public bool IncludeFragment;
            public bool Skipped;
            public bool MdiBindless;
            public DrawContext DrawCtx;
            public DrawMatrixCache MatrixCache;
            public FallbackObjectCb FallbackObjCb;
        }

        private readonly record struct UnityCbSliceRecord(
            ShaderPreviewProgramKind Stage,
            int Slot,
            int ByteOffset,
            int ByteSize);

        // GPU culling pipelines & constant buffers
        private GpuComputePipelineHandle _hiZBuildPipeline;
        private GpuComputePipelineHandle _frustumHiZCullPipeline;
        private GpuComputePipelineHandle _compactUnityCbPipeline;
        private GpuBufferHandle _hiZBuildCb;
        private GpuBufferHandle _gpuCullCb;
        private GpuBufferHandle _unityCbCompactCb;
        private bool _gpuCullPipelinesInitialized;

        // Double-buffered conservative NPOT Hi-Z pyramid textures
        private GpuTextureHandle _prevHiZTexture;
        private GpuTextureHandle _currHiZTexture;
        private int _hiZFullWidth;
        private int _hiZFullHeight;
        private int _hiZMip0Width;
        private int _hiZMip0Height;
        private int _hiZMipCount;

        // Temporal Hi-Z reprojection history
        private long _renderCallSeq;
        private bool _prevHiZValid;
        private long _prevHiZRenderSeq = -1;
        private NumericsMatrix4x4 _prevHiZViewProj;
        private NumericsMatrix4x4 _prevHiZProjection;
        private NumericsVector3 _prevHiZEye;
        private NumericsVector3 _prevHiZForward;
        private bool _prevHiZReversedZ;
        private bool _prevHiZOrtho;
        private bool _frameUsePrevHiZ;
        private bool _frameDirtyDepthSinceHiZ;

        // Dynamic GPU culling input/output buffers
        private GpuBufferHandle _cullInstancesBuffer;
        private int _cullInstancesCapacity;
        private GpuBufferHandle _cullBatchesBuffer;
        private int _cullBatchesCapacity;
        private GpuIndirectBufferHandle _cullIndirectArgsBuffer;
        private int _cullIndirectBatchCapacity;
        private GpuComputeBufferHandle _cullVisibilityStateBuffer;
        private int _cullVisibilityCapacity;
        private GpuComputeBufferHandle _cullVisibleIndicesBuffer;
        private int _cullVisibleIndicesCapacity;
        private GpuBufferHandle _cullFallbackInstancesBuffer;
        private int _cullFallbackInstancesCapacity;

        // Unity INSTANCING_ON GPU CB compaction pool (UAV -> DEFAULT CONSTANT_BUFFER)
        private GpuBufferHandle _cullUnitySrcCbBuffer;
        private GpuComputeBufferHandle _cullUnityCompactedCbUav;
        private GpuBufferHandle _cullUnityDefaultCbPool;
        private int _cullUnityCbPoolByteCapacity;
        private GpuBufferHandle _cullUnityTasksBuffer;
        private int _cullUnityTasksCapacity;
        private GpuBufferHandle _cullUnityArrayTasksBuffer;
        private int _cullUnityArrayTasksCapacity;

        // Reusable CPU staging arrays (zero steady-state GC allocations)
        private GpuCullInstanceInput[] _cpuCullInstances = Array.Empty<GpuCullInstanceInput>();
        private GpuCullBatchDesc[] _cpuCullBatches = Array.Empty<GpuCullBatchDesc>();
        private uint[] _cpuIndirectInitArgs = Array.Empty<uint>();
        private FallbackInstanceData[] _cpuFallbackInstances = Array.Empty<FallbackInstanceData>();
        private byte[] _cpuUnitySrcCbBytes = Array.Empty<byte>();
        private UnityCbCompactTask[] _cpuUnityTasks = Array.Empty<UnityCbCompactTask>();
        private UnityCbArrayTask[] _cpuUnityArrayTasks = Array.Empty<UnityCbArrayTask>();
        private GpuCullBatchRecord[] _cpuBatchRecords = Array.Empty<GpuCullBatchRecord>();
        private UnityCbSliceRecord[] _cpuUnityCbSlices = Array.Empty<UnityCbSliceRecord>();

        // Vulkan GPU-culled MDI compaction resources (allocated lazily on Vulkan when SupportsMultiDrawIndirect)
        private GpuComputePipelineHandle _vkCompactMdiPipeline;
        private GpuBufferHandle _vkGpuCullMdiTemplateBuffer;
        private int _vkGpuCullMdiTemplateCapacity;
        private GpuIndirectBufferHandle _vkGpuCullMdiOutBuffer;
        private int _vkGpuCullMdiOutCapacity;
        private GpuComputeBufferHandle _vkGpuCullMdiCountsBuffer;
        private int _vkGpuCullMdiCountsCapacity;
        private uint[] _cpuGpuCullMdiTemplates = Array.Empty<uint>();

        // Telemetry counters for verification and diagnostics
        internal bool LastGpuHiZBuildActive { get; private set; }
        internal int LastIndirectDrawCount { get; private set; }
        internal bool LastGpuPhase2RescueDispatched { get; private set; }

        private bool IsGpuOcclusionCullingActive(Scene3DShaderRenderOptions options) =>
            options.EnableGpuOcclusionCulling
            && options.UnifiedMode
            && _deviceSupportsIndirectDrawing
            && _deviceSupportsCbRing
            && _device.BackendKind is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Vulkan;

        internal void InvalidateGpuOcclusionHistory()
        {
            _prevHiZValid = false;
            _prevHiZRenderSeq = -1;
        }

        private void EnsureGpuCullingResources(int width, int height)
        {
            if (!_gpuCullPipelinesInitialized)
            {
                _hiZBuildPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                    SceneRendererBuiltinShaders.CreateComputeKernel("CSBuildHiZ", SceneRendererBuiltinShaders.HiZBuildCs, 8, 8, 1)));
                _frustumHiZCullPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                    SceneRendererBuiltinShaders.CreateComputeKernel("CSFrustumHiZCull", SceneRendererBuiltinShaders.FrustumHiZCullCs, 64, 1, 1)));
                _compactUnityCbPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                    SceneRendererBuiltinShaders.CreateComputeKernel("CSCompactUnityCb", SceneRendererBuiltinShaders.CompactUnityInstancedCbCs, 64, 1, 1)));

                _hiZBuildCb = _device.CreateBuffer<HiZBuildCb>([default], PreviewBufferKind.Constant, mutable: true);
                _gpuCullCb = _device.CreateBuffer<GpuCullConstants>([default], PreviewBufferKind.Constant, mutable: true);
                _unityCbCompactCb = _device.CreateBuffer<UnityCbCompactConstants>([default], PreviewBufferKind.Constant, mutable: true);
                _gpuCullPipelinesInitialized = true;
            }

            if (_prevHiZTexture.IsValid && _currHiZTexture.IsValid && _hiZFullWidth == width && _hiZFullHeight == height)
            {
                return;
            }

            ReleaseTexture(_prevHiZTexture);
            ReleaseTexture(_currHiZTexture);
            _prevHiZTexture = default;
            _currHiZTexture = default;

            int mip0W = Math.Max(1, width >> 1);
            int mip0H = Math.Max(1, height >> 1);
            int mipCount = PreviewTextureFormatInfo.ComputeFullMipCount(mip0W, mip0H);
            var hizDesc = new PreviewTextureDesc(
                Width: mip0W,
                Height: mip0H,
                Format: PreviewTextureFormat.R32Float,
                Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess,
                MipLevels: mipCount);

            _prevHiZTexture = _device.CreateTexture(hizDesc);
            _currHiZTexture = _device.CreateTexture(hizDesc);
            _hiZFullWidth = width;
            _hiZFullHeight = height;
            _hiZMip0Width = mip0W;
            _hiZMip0Height = mip0H;
            _hiZMipCount = mipCount;
            InvalidateGpuOcclusionHistory();
        }

        private void EnsureGpuCullBufferCapacities(
            int instanceCount,
            int batchCount,
            int visibleIndexSlots,
            int fallbackInstanceCount,
            int unityCbBytes,
            int unityTaskCount,
            int unityArrayTaskCount)
        {
            if (instanceCount > _cullInstancesCapacity)
            {
                int newCap = GrowCapacity(_cullInstancesCapacity, instanceCount, GpuCullInitialInstanceCapacity);
                ReleaseBuffer(_cullInstancesBuffer);
                _cullInstancesBuffer = _device.CreateBuffer(
                    new byte[checked(newCap * GpuCullInstanceInput.SizeInBytes)],
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: true,
                    structureStride: GpuCullInstanceInput.SizeInBytes);
                _cullInstancesCapacity = newCap;
            }
            if (instanceCount > _cullVisibilityCapacity)
            {
                int newCap = GrowCapacity(_cullVisibilityCapacity, instanceCount, GpuCullInitialInstanceCapacity);
                if (_cullVisibilityStateBuffer.IsValid)
                {
                    _device.DestroyComputeBuffer(_cullVisibilityStateBuffer);
                }
                _cullVisibilityStateBuffer = _device.CreateComputeBuffer(newCap, sizeof(uint));
                _cullVisibilityCapacity = newCap;
            }

            if (batchCount > _cullBatchesCapacity)
            {
                int newCap = GrowCapacity(_cullBatchesCapacity, batchCount, GpuCullInitialBatchCapacity);
                ReleaseBuffer(_cullBatchesBuffer);
                _cullBatchesBuffer = _device.CreateBuffer(
                    new byte[checked(newCap * GpuCullBatchDesc.SizeInBytes)],
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: true,
                    structureStride: GpuCullBatchDesc.SizeInBytes);
                _cullBatchesCapacity = newCap;
            }

            // Double capacity for two-pass indirect args (first half = initial pass, second half = rescue pass).
            if (batchCount > _cullIndirectBatchCapacity)
            {
                int newCap = GrowCapacity(_cullIndirectBatchCapacity, batchCount, GpuCullInitialBatchCapacity);
                if (_cullIndirectArgsBuffer.IsValid)
                {
                    _device.DestroyIndirectArgumentsBuffer(_cullIndirectArgsBuffer);
                }
                _cullIndirectArgsBuffer = _device.CreateIndirectArgumentsBuffer(checked(newCap * 2));
                _cullIndirectBatchCapacity = newCap;
            }

            int neededVisibleSlots = Math.Max(1, visibleIndexSlots);
            if (neededVisibleSlots > _cullVisibleIndicesCapacity)
            {
                int newCap = GrowCapacity(_cullVisibleIndicesCapacity, neededVisibleSlots, GpuCullInitialInstanceCapacity);
                if (_cullVisibleIndicesBuffer.IsValid)
                {
                    _device.DestroyComputeBuffer(_cullVisibleIndicesBuffer);
                }
                _cullVisibleIndicesBuffer = _device.CreateComputeBuffer(newCap, sizeof(uint));
                _cullVisibleIndicesCapacity = newCap;
            }

            if (fallbackInstanceCount > _cullFallbackInstancesCapacity)
            {
                int newCap = GrowCapacity(_cullFallbackInstancesCapacity, fallbackInstanceCount, GpuCullInitialBatchCapacity);
                ReleaseBuffer(_cullFallbackInstancesBuffer);
                _cullFallbackInstancesBuffer = _device.CreateBuffer(
                    new byte[checked(newCap * FallbackInstanceData.SizeInBytes)],
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: true,
                    structureStride: FallbackInstanceData.SizeInBytes);
                _cullFallbackInstancesCapacity = newCap;
            }

            if (unityCbBytes > _cullUnityCbPoolByteCapacity)
            {
                int alignedNeed = Math.Max(GpuCullInitialUnityCbPoolBytes, (unityCbBytes + 255) & ~255);
                int newCap = _cullUnityCbPoolByteCapacity > 0
                    ? Math.Max(alignedNeed, _cullUnityCbPoolByteCapacity * 2)
                    : alignedNeed;
                newCap = (newCap + 255) & ~255;

                ReleaseBuffer(_cullUnitySrcCbBuffer);
                if (_cullUnityCompactedCbUav.IsValid)
                {
                    _device.DestroyComputeBuffer(_cullUnityCompactedCbUav);
                }
                ReleaseBuffer(_cullUnityDefaultCbPool);

                // Double-buffer _cullUnityDefaultCbPool (and UAV scratch) across Pass 0 and Pass 1 rescue
                // so Phase 2 compaction NEVER overwrites Phase 1 in-flight vertex shader CB reads (zero WAR hazard).
                int doubledPoolBytes = checked(newCap * 2);
                _cullUnitySrcCbBuffer = _device.CreateBuffer(
                    new byte[newCap],
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: true,
                    structureStride: sizeof(uint));
                _cullUnityCompactedCbUav = _device.CreateComputeBuffer(doubledPoolBytes / sizeof(uint), sizeof(uint));
                _cullUnityDefaultCbPool = _device.CreateGpuWritableConstantBuffer(doubledPoolBytes);
                _cullUnityCbPoolByteCapacity = newCap;
            }

            if (unityTaskCount > _cullUnityTasksCapacity)
            {
                int newCap = GrowCapacity(_cullUnityTasksCapacity, unityTaskCount, 64);
                ReleaseBuffer(_cullUnityTasksBuffer);
                _cullUnityTasksBuffer = _device.CreateBuffer(
                    new byte[checked(newCap * UnityCbCompactTask.SizeInBytes)],
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: true,
                    structureStride: UnityCbCompactTask.SizeInBytes);
                _cullUnityTasksCapacity = newCap;
            }

            if (unityArrayTaskCount > _cullUnityArrayTasksCapacity)
            {
                int newCap = GrowCapacity(_cullUnityArrayTasksCapacity, unityArrayTaskCount, 64);
                ReleaseBuffer(_cullUnityArrayTasksBuffer);
                _cullUnityArrayTasksBuffer = _device.CreateBuffer(
                    new byte[checked(newCap * UnityCbArrayTask.SizeInBytes)],
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: true,
                    structureStride: UnityCbArrayTask.SizeInBytes);
                _cullUnityArrayTasksCapacity = newCap;
            }
        }

        private static int GrowCapacity(int current, int required, int minCapacity)
        {
            int cap = current > 0 ? current : minCapacity;
            while (cap < required)
            {
                cap = checked(cap * 2);
            }
            return cap;
        }

        private static void EnsureArrayCapacity<T>(ref T[] array, int required, int minCapacity)
        {
            if (array.Length < required)
            {
                Array.Resize(ref array, GrowCapacity(array.Length, required, minCapacity));
            }
        }

        private void BeginGpuOcclusionFrame(SceneFrameContext frameCtx)
        {
            EnsureGpuCullingResources(frameCtx.Width, frameCtx.Height);
            _frameDirtyDepthSinceHiZ = false;

            bool currReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            bool currOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            var rawForward = new NumericsVector3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33);
            var currForward = rawForward.LengthSquared() > 1e-8f
                ? NumericsVector3.Normalize(rawForward)
                : -NumericsVector3.UnitZ;

            if (_prevHiZValid)
            {
                bool consecutive = _prevHiZRenderSeq == _renderCallSeq - 1;
                bool projCompatible = _prevHiZReversedZ == currReversedZ
                    && _prevHiZOrtho == currOrtho
                    && MathF.Abs(_prevHiZProjection.M11 - frameCtx.RenderProjection.M11) <= MathF.Max(0.15f, MathF.Abs(_prevHiZProjection.M11) * 0.35f)
                    && MathF.Abs(_prevHiZProjection.M22 - frameCtx.RenderProjection.M22) <= MathF.Max(0.15f, MathF.Abs(_prevHiZProjection.M22) * 0.35f);
                bool rotationOk = NumericsVector3.Dot(_prevHiZForward, currForward) >= 0.25f;
                float teleportLimit = MathF.Max(250f, frameCtx.Far * 0.25f);
                bool translationOk = NumericsVector3.DistanceSquared(_prevHiZEye, frameCtx.Eye) <= teleportLimit * teleportLimit;

                if (!consecutive || !projCompatible || !rotationOk || !translationOk)
                {
                    _prevHiZValid = false;
                }
            }

            _frameUsePrevHiZ = _prevHiZValid;
        }

        private void EndGpuOcclusionOpaquePasses(SceneFrameContext frameCtx)
        {
            bool currReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            if (_frameDirtyDepthSinceHiZ || !LastGpuHiZBuildActive)
            {
                BuildHiZPyramid(_depthTexture, _currHiZTexture, frameCtx.Width, frameCtx.Height, currReversedZ);
            }

            (_prevHiZTexture, _currHiZTexture) = (_currHiZTexture, _prevHiZTexture);

            var rawForward = new NumericsVector3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33);
            _prevHiZForward = rawForward.LengthSquared() > 1e-8f
                ? NumericsVector3.Normalize(rawForward)
                : -NumericsVector3.UnitZ;
            _prevHiZEye = frameCtx.Eye;
            _prevHiZViewProj = frameCtx.ViewProj;
            _prevHiZProjection = frameCtx.RenderProjection;
            _prevHiZReversedZ = currReversedZ;
            _prevHiZOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            _prevHiZRenderSeq = _renderCallSeq;
            _prevHiZValid = true;
        }

        private void EnsureVulkanGpuCullMdiResources(int totalInstances, int totalMdiOutCmds, int mdiGroupCount)
        {
            if (!_vkCompactMdiPipeline.IsValid)
            {
                byte[] compactSpirV = VulkanDxbcToSpirVTranslator.BuildCompactVisibleIndirectDrawsSpirV();
                _vkCompactMdiPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                    Kernel: SceneRendererBuiltinShaders.CreateComputeKernel("CSCompactVisibleIndirectDraws", [], 64, 1, 1),
                    NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, compactSpirV, "main")));
            }
            if (totalInstances > _vkGpuCullMdiTemplateCapacity)
            {
                int newCap = GrowCapacity(_vkGpuCullMdiTemplateCapacity, totalInstances, GpuCullInitialInstanceCapacity);
                ReleaseBuffer(_vkGpuCullMdiTemplateBuffer);
                _vkGpuCullMdiTemplateBuffer = _device.CreateBuffer(
                    new byte[checked(newCap * 5 * sizeof(uint))],
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: true,
                    structureStride: sizeof(uint));
                _vkGpuCullMdiTemplateCapacity = newCap;
            }
            // Double capacity for two-pass GPU culling (Pass 0 + Pass 1 rescue without overwriting in-flight commands).
            int neededOutCmds = Math.Max(1, totalMdiOutCmds);
            if (neededOutCmds > _vkGpuCullMdiOutCapacity)
            {
                int newCap = GrowCapacity(_vkGpuCullMdiOutCapacity, neededOutCmds, GpuCullInitialInstanceCapacity);
                if (_vkGpuCullMdiOutBuffer.IsValid)
                {
                    _device.DestroyIndirectArgumentsBuffer(_vkGpuCullMdiOutBuffer);
                }
                _vkGpuCullMdiOutBuffer = _device.CreateIndirectArgumentsBuffer(checked(newCap * 2));
                _vkGpuCullMdiOutCapacity = newCap;
            }
            int neededCounters = Math.Max(1, mdiGroupCount);
            if (neededCounters > _vkGpuCullMdiCountsCapacity)
            {
                int newCap = GrowCapacity(_vkGpuCullMdiCountsCapacity, neededCounters, 64);
                if (_vkGpuCullMdiCountsBuffer.IsValid)
                {
                    _device.DestroyComputeBuffer(_vkGpuCullMdiCountsBuffer);
                }
                _vkGpuCullMdiCountsBuffer = _device.CreateComputeBuffer(checked(newCap * 2), sizeof(uint));
                _vkGpuCullMdiCountsCapacity = newCap;
            }
        }

        private unsafe void DispatchVulkanMdiCompaction(
            VulkanPreviewDevice vkDevice,
            int batchCount,
            int mdiGroupCount,
            uint expectedVisState,
            int outCmdBaseOffset,
            int counterBaseWord,
            int totalOutCmdsPerPass)
        {
            if (mdiGroupCount <= 0)
            {
                return;
            }

            bool compactWithCount = UsesVulkanIndirectCount;
            int cbAligned = AlignCbRingSize(Unsafe.SizeOf<CompactMdiConstants>());
            int totalCbBytes = checked(mdiGroupCount * cbAligned);

            // Pack all group constant buffers in ONE CB-ring map so compaction dispatches never flush mid-pass.
            nint mappedBase = BeginCbRingChunkMap(totalCbBytes, out int startOffset);
            int groupIdx = 0;
            try
            {
                for (int b = 0; b < batchCount; b++)
                {
                    ref readonly var rec = ref _cpuBatchRecords[b];
                    if (rec.Skipped || rec.Kind != GpuCullBatchKind.VulkanFallbackMdiGroup)
                    {
                        continue;
                    }
                    var cb = new CompactMdiConstants
                    {
                        StartDraw = checked((uint)rec.MdiInstanceStart),
                        DrawCount = checked((uint)rec.BatchCount),
                        ExpectedVisState = expectedVisState,
                        OutBaseCmdOffset = checked((uint)(outCmdBaseOffset + rec.MdiOutCmdBase)),
                        CounterWordOffset = checked((uint)(counterBaseWord + rec.MdiGroupCounterSlot)),
                        CompactMode = compactWithCount ? 1u : 0u
                    };
                    Unsafe.WriteUnaligned((void*)(mappedBase + startOffset + groupIdx * cbAligned), cb);
                    groupIdx++;
                }
            }
            finally
            {
                _device.UnmapDynamicBuffer(_cbRingBuffer);
                _cbRingOffset = startOffset + totalCbBytes;
            }

            _device.BindComputePipeline(_vkCompactMdiPipeline);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, _vkGpuCullMdiTemplateBuffer);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, _cullVisibilityStateBuffer);
            _device.SetComputeOutputIndirect(3, _vkGpuCullMdiOutBuffer);
            _device.SetComputeOutput(4, _vkGpuCullMdiCountsBuffer);

            int dispatchIdx = 0;
            for (int b = 0; b < batchCount; b++)
            {
                ref readonly var rec = ref _cpuBatchRecords[b];
                if (rec.Skipped || rec.Kind != GpuCullBatchKind.VulkanFallbackMdiGroup)
                {
                    continue;
                }
                _device.SetConstantBufferRange(
                    ShaderPreviewProgramKind.Compute,
                    0,
                    _cbRingBuffer,
                    startOffset + dispatchIdx * cbAligned,
                    cbAligned);
                _device.Dispatch((uint)((rec.BatchCount + 63) >> 6), 1u, 1u);
                dispatchIdx++;
            }
                // Unbind prior compute outputs before switching back to graphics indirect draws.
                _device.SetComputeOutput(3, default(GpuComputeBufferHandle));
                _device.SetComputeOutput(4, default(GpuComputeBufferHandle));
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, default(GpuBufferHandle));
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, default(GpuBufferHandle));
                vkDevice.MarkIndirectArgumentsWritten(_vkGpuCullMdiOutBuffer, checked(outCmdBaseOffset + totalOutCmdsPerPass));
        }

        private unsafe void BuildHiZPyramid(
            GpuTextureHandle depthSource,
            GpuTextureHandle dstHiZ,
            int fullWidth,
            int fullHeight,
            bool reversedZ)
        {
            _device.ClearBindings();
            _device.BindComputePipeline(_hiZBuildPipeline);

            bool useCbRing = _device.Capabilities.SupportsConstantBufferRange && EnsureCbRingBuffer();
            int ringStartOffset = 0;
            int cbAligned = 0;
            if (useCbRing)
            {
                cbAligned = AlignCbRingSize(Unsafe.SizeOf<HiZBuildCb>());
                int totalBytes = checked(_hiZMipCount * cbAligned);
                nint mapped = BeginCbRingChunkMap(totalBytes, out ringStartOffset);
                try
                {
                    for (int mip = 0; mip < _hiZMipCount; mip++)
                    {
                        int srcW = mip == 0 ? fullWidth : Math.Max(1, _hiZMip0Width >> (mip - 1));
                        int srcH = mip == 0 ? fullHeight : Math.Max(1, _hiZMip0Height >> (mip - 1));
                        int dstW = Math.Max(1, _hiZMip0Width >> mip);
                        int dstH = Math.Max(1, _hiZMip0Height >> mip);
                        var cb = new HiZBuildCb
                        {
                            SrcWidth = checked((uint)srcW),
                            SrcHeight = checked((uint)srcH),
                            DstWidth = checked((uint)dstW),
                            DstHeight = checked((uint)dstH),
                            IsReversedZ = reversedZ ? 1u : 0u
                        };
                        Unsafe.WriteUnaligned((void*)(mapped + ringStartOffset + mip * cbAligned), cb);
                    }
                }
                finally
                {
                    _device.UnmapDynamicBuffer(_cbRingBuffer);
                    _cbRingOffset = ringStartOffset + totalBytes;
                }
            }

            for (int mip = 0; mip < _hiZMipCount; mip++)
            {
                int srcW = mip == 0 ? fullWidth : Math.Max(1, _hiZMip0Width >> (mip - 1));
                int srcH = mip == 0 ? fullHeight : Math.Max(1, _hiZMip0Height >> (mip - 1));
                int dstW = Math.Max(1, _hiZMip0Width >> mip);
                int dstH = Math.Max(1, _hiZMip0Height >> mip);

                if (useCbRing)
                {
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Compute, HiZBuildCb.Slot, _cbRingBuffer,
                        ringStartOffset + mip * cbAligned, cbAligned);
                }
                else
                {
                    var cb = new HiZBuildCb
                    {
                        SrcWidth = checked((uint)srcW),
                        SrcHeight = checked((uint)srcH),
                        DstWidth = checked((uint)dstW),
                        DstHeight = checked((uint)dstH),
                        IsReversedZ = reversedZ ? 1u : 0u
                    };
                    _device.UpdateBuffer(_hiZBuildCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, HiZBuildCb.Slot, _hiZBuildCb);
                }

                // Unbind prior UAV before binding previous mip as SRV to prevent any D3D11 resource hazard.
                _device.SetComputeOutput(0, default(GpuTextureHandle));
                if (mip == 0)
                {
                    _device.SetTexture(ShaderPreviewProgramKind.Compute, 0, depthSource);
                }
                else
                {
                    _device.SetTextureMip(ShaderPreviewProgramKind.Compute, 0, dstHiZ, mip - 1);
                }
                _device.SetComputeOutputMip(0, dstHiZ, mip);
                _device.Dispatch((uint)((dstW + 7) >> 3), (uint)((dstH + 7) >> 3), 1u);
            }

            _device.SetComputeOutput(0, default(GpuTextureHandle));
            _device.SetTexture(ShaderPreviewProgramKind.Compute, 0, default);
            LastGpuHiZBuildActive = true;
            _frameDirtyDepthSinceHiZ = false;
        }

        private unsafe void DispatchGpuCullAndCompact(
            SceneFrameContext frameCtx,
            int instanceCount,
            int batchCount,
            int passMode,
            bool useHiZ,
            GpuTextureHandle hiZTexture,
            in NumericsMatrix4x4 hiZViewProj,
            uint indirectArgBaseUInt,
            int unityTaskCount,
            int totalUnityCbBytes,
            int unityCbDstByteOffset)
        {
            bool reversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            Span<NumericsVector4> planes = stackalloc NumericsVector4[6];
            ExtractFrustumPlanes6(in frameCtx.ViewProj, reversedZ, planes);

            var cullCb = new GpuCullConstants
            {
                CurrViewProj = frameCtx.ViewProj,
                HiZViewProj = hiZViewProj,
                FrustumPlane0 = planes[0],
                FrustumPlane1 = planes[1],
                FrustumPlane2 = planes[2],
                FrustumPlane3 = planes[3],
                FrustumPlane4 = planes[4],
                FrustumPlane5 = planes[5],
                InstanceCount = checked((uint)instanceCount),
                PassMode = checked((uint)passMode),
                UseHiZ = useHiZ ? 1u : 0u,
                IsReversedZ = reversedZ ? 1u : 0u,
                HiZMip0Width = checked((uint)_hiZMip0Width),
                HiZMip0Height = checked((uint)_hiZMip0Height),
                HiZMipCount = checked((uint)_hiZMipCount),
                DepthBias = GpuCullHiZDepthBias,
                FullResWidth = frameCtx.Width,
                FullResHeight = frameCtx.Height,
                IndirectArgBaseUInt = indirectArgBaseUInt
            };

            bool useCbRing = _device.Capabilities.SupportsConstantBufferRange && EnsureCbRingBuffer();
            bool hasUnityCompact = unityTaskCount > 0 && totalUnityCbBytes > 0;
            CbRingSlice cullSlice = default;
            CbRingSlice compactSlice = default;
            var compactCb = new UnityCbCompactConstants
            {
                TaskCount = checked((uint)unityTaskCount),
                IndirectArgBaseUInt = indirectArgBaseUInt
            };
            if (useCbRing)
            {
                int cullAligned = AlignCbRingSize(Unsafe.SizeOf<GpuCullConstants>());
                int compactAligned = hasUnityCompact ? AlignCbRingSize(Unsafe.SizeOf<UnityCbCompactConstants>()) : 0;
                nint mapped = BeginCbRingChunkMap(cullAligned + compactAligned, out int startOffset);
                int writeOffset = startOffset;
                try
                {
                    cullSlice = PackStructToRing(mapped, ref writeOffset, in cullCb);
                    if (hasUnityCompact)
                    {
                        compactSlice = PackStructToRing(mapped, ref writeOffset, in compactCb);
                    }
                }
                finally
                {
                    _device.UnmapDynamicBuffer(_cbRingBuffer);
                    _cbRingOffset = writeOffset;
                }
            }

            _device.BindComputePipeline(_frustumHiZCullPipeline);
            if (useCbRing)
            {
                _device.SetConstantBufferRange(ShaderPreviewProgramKind.Compute, GpuCullConstants.Slot, _cbRingBuffer, cullSlice.ByteOffset, cullSlice.ByteSize);
            }
            else
            {
                _device.UpdateBuffer(_gpuCullCb, MemoryMarshal.CreateReadOnlySpan(ref cullCb, 1));
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, GpuCullConstants.Slot, _gpuCullCb);
            }
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, _cullInstancesBuffer);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, _cullBatchesBuffer);
            _device.SetTexture(ShaderPreviewProgramKind.Compute, 2, hiZTexture);
            _device.SetComputeOutputIndirect(0, _cullIndirectArgsBuffer);
            _device.SetComputeOutput(1, _cullVisibilityStateBuffer);
            _device.SetComputeOutput(2, _cullVisibleIndicesBuffer);
            _device.Dispatch((uint)((instanceCount + 63) >> 6), 1u, 1u);

            if (hasUnityCompact)
            {
                // Unbind indirect args & visible indices UAVs before binding them as compute SRVs.
                _device.SetComputeOutput(0, default(GpuComputeBufferHandle));
                _device.SetComputeOutput(1, default(GpuComputeBufferHandle));
                _device.SetComputeOutput(2, default(GpuComputeBufferHandle));

                _device.BindComputePipeline(_compactUnityCbPipeline);
                if (useCbRing)
                {
                    _device.SetConstantBufferRange(ShaderPreviewProgramKind.Compute, UnityCbCompactConstants.Slot, _cbRingBuffer, compactSlice.ByteOffset, compactSlice.ByteSize);
                }
                else
                {
                    _device.UpdateBuffer(_unityCbCompactCb, MemoryMarshal.CreateReadOnlySpan(ref compactCb, 1));
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, UnityCbCompactConstants.Slot, _unityCbCompactCb);
                }
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, _cullUnityTasksBuffer);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, _cullUnityArrayTasksBuffer);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 2, _cullUnitySrcCbBuffer);
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 3, _cullVisibleIndicesBuffer);
                _device.SetIndirectArgumentsBuffer(ShaderPreviewProgramKind.Compute, 4, _cullIndirectArgsBuffer);
                _device.SetComputeOutput(0, _cullUnityCompactedCbUav);
                _device.Dispatch((uint)unityTaskCount, 1u, 1u);
                _device.SetComputeOutput(0, default(GpuComputeBufferHandle));
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 3, default(GpuBufferHandle));
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 4, default(GpuBufferHandle));

                _device.CopyBufferRegion(_cullUnityCompactedCbUav, 0, _cullUnityDefaultCbPool, unityCbDstByteOffset, totalUnityCbBytes);
            }
            else
            {
                _device.SetComputeOutput(0, default(GpuComputeBufferHandle));
                _device.SetComputeOutput(1, default(GpuComputeBufferHandle));
                _device.SetComputeOutput(2, default(GpuComputeBufferHandle));
            }
        }

        private uint ResolveGpuCullInstanceFlags(in Scene3DShaderDraw draw, SceneMaterial? material, bool depthOnly)
        {
            if (draw.HeightFog != null)
            {
                return GpuCullInstanceInput.FlagForceVisible;
            }
            if (draw.IsFallbackPbr || material == null)
            {
                return 0u;
            }
            if (material.Scene.Geometry == ShaderPreviewGeometry.Particles)
            {
                return GpuCullInstanceInput.FlagForceVisible;
            }
            if (depthOnly)
            {
                var dp = material.HdrpDepthPass;
                if (dp == null || dp.HasTessellation || dp.Geometry != null || !dp.Operation.Pass.State.ZClip
                    || dp.Operation.Pass.State.ZTest is not (ShaderPreviewDepth.LEqual or ShaderPreviewDepth.Less or ShaderPreviewDepth.Equal))
                {
                    return GpuCullInstanceInput.FlagForceVisible;
                }
                return 0u;
            }
            for (int p = 0; p < material.Passes.Length; p++)
            {
                var cp = material.Passes[p];
                var state = cp.Operation.Pass.State;
                if (cp.HasTessellation || cp.Geometry != null || !state.ZClip
                    || state.ZTest is not (ShaderPreviewDepth.LEqual or ShaderPreviewDepth.Less or ShaderPreviewDepth.Equal))
                {
                    return GpuCullInstanceInput.FlagForceVisible;
                }
            }
            return 0u;
        }

        private void ComputeConservativeDrawAabb(in Scene3DShaderDraw draw, out NumericsVector3 minW, out NumericsVector3 maxW)
        {
            ComputeDrawWorldAabb(in draw, out minW, out maxW);
            var pad = new NumericsVector3(1e-4f);
            minW -= pad;
            maxW += pad;
        }

        private static bool CanCompactUnityInstancedStage(CompiledStage stage)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays && cb.InstancedArrays != null)
                {
                    for (int a = 0; a < cb.InstancedArrays.Length; a++)
                    {
                        var arr = cb.InstancedArrays[a];
                        if ((arr.BaseOffset & 3) != 0 || (arr.ElementStride & 3) != 0 || arr.ElementStride <= 0)
                        {
                            return false;
                        }
                    }
                }
                if (cb.InstanceCountSlot is { } countSlot && (countSlot.Offset & 3) != 0)
                {
                    return false;
                }
            }
            return true;
        }

        private static bool CanCompactUnityInstancedPass(CompiledPass instPass, bool includeFragment) =>
            CanCompactUnityInstancedStage(instPass.Vertex)
            && (!includeFragment || CanCompactUnityInstancedStage(instPass.Fragment))
            && (instPass.Geometry == null || CanCompactUnityInstancedStage(instPass.Geometry));

        private int MeasureUniformOnlyInstancedStageCbRingBytes(CompiledStage stage)
        {
            var perDraw = stage.PerDrawBuffers;
            int total = 0;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (!cb.HasInstancedDynamicArrays && !cb.InstanceCountSlot.HasValue && CanUseCbRingForBuffer(cb))
                {
                    total += AlignCbRingSize(cb.BaseData!.Length);
                }
            }
            return total;
        }

        private int MeasureUniformOnlyInstancedPassCbRingBytes(CompiledPass instPass, bool includeFragment)
        {
            int total = MeasureUniformOnlyInstancedStageCbRingBytes(instPass.Vertex);
            if (includeFragment)
            {
                total += MeasureUniformOnlyInstancedStageCbRingBytes(instPass.Fragment);
            }
            if (instPass.Geometry != null)
            {
                total += MeasureUniformOnlyInstancedStageCbRingBytes(instPass.Geometry);
            }
            return total;
        }

        private unsafe void PackUniformOnlyInstancedStageToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            CompiledStage stage,
            ref DrawMatrixCache firstCache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays || cb.InstanceCountSlot.HasValue || !CanUseCbRingForBuffer(cb))
                {
                    continue;
                }
                int alignedLen = AlignCbRingSize(cb.BaseData!.Length);
                int offset = ringWriteOffset;
                ringWriteOffset += alignedLen;
                var dest = new Span<byte>((void*)(mappedBase + offset), alignedLen);
                cb.BaseData.AsSpan().CopyTo(dest);
                if (alignedLen > cb.BaseData.Length)
                {
                    dest[cb.BaseData.Length..].Clear();
                }
                if (cb.PerDrawMatrices is { Length: > 0 } matrixSlots)
                {
                    for (int s = 0; s < matrixSlots.Length; s++)
                    {
                        ref readonly var slot = ref matrixSlots[s];
                        var mat = ResolvePerDrawMatrix(slot.Kind, ref firstCache, view, projection);
                        WriteMatrixInto(dest, slot.Offset, slot.Rows, slot.Columns, in mat);
                    }
                }
                if (cb.PerDrawVectors is { Length: > 0 } vectorSlots)
                {
                    for (int s = 0; s < vectorSlots.Length; s++)
                    {
                        PatchPerDrawVector(dest, in vectorSlots[s], in firstCache, frameCtx, ref firstDrawCtx, isLinear);
                    }
                }
                AppendChunkSlice(new CbRingSlice(offset, alignedLen));
                LastFrameCbRingSliceCount++;
            }
        }

        private void PackUnityCompactedPassBuffers(
            CompiledPass instPass,
            bool includeFragment,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int batchCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            uint batchIndirectArgUIntOffset,
            uint visibleIndicesBase,
            ref int unityCbByteCursor,
            ref int unityTaskCount,
            ref int unityArrayTaskCount,
            ref int unitySliceCount)
        {
            PopulateInstancedBatchMatrixCaches(items, startIndex, batchCount, isMirrored);
            PackUnityCompactedStageBuffers(instPass.Vertex, ShaderPreviewProgramKind.Vertex, items, startIndex, batchCount,
                isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear,
                batchIndirectArgUIntOffset, visibleIndicesBase,
                ref unityCbByteCursor, ref unityTaskCount, ref unityArrayTaskCount, ref unitySliceCount);
            if (includeFragment)
            {
                PackUnityCompactedStageBuffers(instPass.Fragment, ShaderPreviewProgramKind.Pixel, items, startIndex, batchCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear,
                    batchIndirectArgUIntOffset, visibleIndicesBase,
                    ref unityCbByteCursor, ref unityTaskCount, ref unityArrayTaskCount, ref unitySliceCount);
            }
            if (instPass.Geometry != null)
            {
                PackUnityCompactedStageBuffers(instPass.Geometry, ShaderPreviewProgramKind.Geometry, items, startIndex, batchCount,
                    isMirrored, view, projection, frameCtx, ref firstDrawCtx, isLinear,
                    batchIndirectArgUIntOffset, visibleIndicesBase,
                    ref unityCbByteCursor, ref unityTaskCount, ref unityArrayTaskCount, ref unitySliceCount);
            }
        }

        private void PackUnityCompactedStageBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind stageKind,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int batchCount,
            bool isMirrored,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            uint batchIndirectArgUIntOffset,
            uint visibleIndicesBase,
            ref int unityCbByteCursor,
            ref int unityTaskCount,
            ref int unityArrayTaskCount,
            ref int unitySliceCount)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (!cb.HasInstancedDynamicArrays && !cb.InstanceCountSlot.HasValue)
                {
                    continue;
                }

                int alignedLen = cb.HasInstancedDynamicArrays
                    ? ComputeInstancedBufferSliceBytes(cb, batchCount)
                    : AlignCbRingSize(cb.BaseData!.Length);
                int byteOffset = unityCbByteCursor;
                unityCbByteCursor += alignedLen;

                EnsureArrayCapacity(ref _cpuUnitySrcCbBytes, unityCbByteCursor, GpuCullInitialUnityCbPoolBytes);
                var dest = _cpuUnitySrcCbBytes.AsSpan(byteOffset, alignedLen);
                dest.Clear();
                PackInstancedBufferInto(dest, cb, items, startIndex, batchCount, isMirrored,
                    view, projection, frameCtx, ref firstDrawCtx, isLinear);

                int firstArrayIdx = unityArrayTaskCount;
                int arrayCount = 0;
                if (cb.InstancedArrays is { Length: > 0 } dynArrays)
                {
                    EnsureArrayCapacity(ref _cpuUnityArrayTasks, unityArrayTaskCount + dynArrays.Length, 64);
                    for (int a = 0; a < dynArrays.Length; a++)
                    {
                        var arr = dynArrays[a];
                        _cpuUnityArrayTasks[unityArrayTaskCount++] = new UnityCbArrayTask
                        {
                            ArrayBaseOffsetUInt = checked((uint)(arr.BaseOffset >> 2)),
                            ElementStrideUInts = checked((uint)(arr.ElementStride >> 2)),
                            MaxElements = checked((uint)Math.Min(batchCount, arr.MaxInstances))
                        };
                        arrayCount++;
                    }
                }

                uint countFieldOffset = cb.InstanceCountSlot is { } countSlot && countSlot.Offset >= 0 && countSlot.Offset + sizeof(uint) <= alignedLen
                    ? checked((uint)(countSlot.Offset >> 2))
                    : UnityCbCompactTask.NoInstanceCountField;
                uint countIsFloat = cb.InstanceCountSlot is { ParamType: 0 or 3 } ? 1u : 0u;

                EnsureArrayCapacity(ref _cpuUnityTasks, unityTaskCount + 1, 64);
                _cpuUnityTasks[unityTaskCount++] = new UnityCbCompactTask
                {
                    BatchIndirectArgUIntOffset = batchIndirectArgUIntOffset,
                    VisibleIndicesBase = visibleIndicesBase,
                    BatchTotalInstances = checked((uint)batchCount),
                    SliceBaseUInt = checked((uint)(byteOffset >> 2)),
                    SliceLengthUInts = checked((uint)(alignedLen >> 2)),
                    InstanceCountFieldUIntOffset = countFieldOffset,
                    InstanceCountIsFloat = countIsFloat,
                    FirstArrayTaskIndex = checked((uint)firstArrayIdx),
                    ArrayTaskCount = checked((uint)arrayCount)
                };

                EnsureArrayCapacity(ref _cpuUnityCbSlices, unitySliceCount + 1, 64);
                _cpuUnityCbSlices[unitySliceCount++] = new UnityCbSliceRecord(stageKind, cb.Slot, byteOffset, alignedLen);
            }
        }

        private void DrawOpaqueListGpuCulled(
            GpuTextureHandle colorTarget,
            List<Scene3DShaderDraw> list,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            CancellationToken token,
            GpuTextureHandle secondary = default,
            IReadOnlyList<GpuTextureHandle>? extra = null,
            bool depthOnly = false,
            bool isBuiltInDepthPrePass = false,
            bool useCurrentDepthHiZSinglePass = false,
            Range? range = null)
        {
            if (list.Count == 0)
            {
                return;
            }
            if (!EnsureCbRingBuffer())
            {
                if (isBuiltInDepthPrePass)
                {
                    DrawDepthPrePassForBuiltIn(list, frameCtx, token);
                }
                else if (depthOnly || secondary.IsValid || extra != null)
                {
                    DrawGeometryList(list, frameCtx, rendered, token, colorTarget, secondary, extra, depthOnly);
                }
                else
                {
                    DrawUnifiedList(colorTarget, list, frameCtx, rendered, unifiedTransparentPass: false, token, range);
                }
                return;
            }

            var span = CollectionsMarshal.AsSpan(list);
            if (range.HasValue)
                span = span[range.Value];
            int totalCount = span.Length;
            int cursor = 0;
            bool allowInstancing = UsesInstancedDrawing;
            var vkDevice = _device as VulkanPreviewDevice;
            bool useVulkanMdi = vkDevice != null && UsesVulkanMdi && !depthOnly && !isBuiltInDepthPrePass;
            bool useVulkanBindless = useVulkanMdi && UsesVulkanBindlessMdi;
            if (useVulkanBindless)
            {
                SeedVulkanBindlessDefaultTextures(vkDevice!);
            }
            int fbObjAlignedBytes = AlignCbRingSize(Unsafe.SizeOf<FallbackObjectCb>());
            int fbBatchAlignedBytes = AlignCbRingSize(FallbackIndirectBatchCb.SizeInBytes);
            bool hasBuiltInAddLights = frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 };

            while (cursor < totalCount)
            {
                token.ThrowIfCancellationRequested();

                int batchCount = 0;
                int instanceCount = 0;
                int visibleIndexSlots = 0;
                int fallbackInstanceCount = 0;
                int unityCbByteCursor = 0;
                int unityTaskCount = 0;
                int unityArrayTaskCount = 0;
                int unitySliceCount = 0;
                int ringNeededBytes = 0;
                int chunkMdiDrawCount = 0;
                int chunkMdiGroupCount = 0;
                int chunkMdiOutCmds = 0;

                // 1. Collect a chunk of batches fitting inside the CB ring buffer.
                while (cursor < totalCount && batchCount < GpuCullMaxChunkDraws)
                {
                    ref readonly var item = ref span[cursor];
                    if ((depthOnly || isBuiltInDepthPrePass) && item.IsFallbackPbr)
                    {
                        cursor++;
                        continue;
                    }

                    SceneMaterial? material = null;
                    if (!item.IsFallbackPbr)
                    {
                        material = GetMaterialByKey(item.MaterialKey);
                        if (depthOnly && !ShouldDrawHdrpDepthPrepassItem(in item, material, frameCtx))
                        {
                            cursor++;
                            continue;
                        }
                        if (isBuiltInDepthPrePass)
                        {
                            if (material.Passes.Length == 0 || !material.Passes[0].Operation.Pass.State.ZWrite)
                            {
                                cursor++;
                                continue;
                            }
                        }
                    }

                    ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                    bool isMirrored = IsMirroredTransform(item.WorldUnity);
                    int runCount = 1;
                    GpuCullBatchKind kind;
                    bool includeFrag = !isBuiltInDepthPrePass;
                    int itemRingBytes = 0;
                    var drawCtx = default(DrawContext);
                    if (!isBuiltInDepthPrePass)
                    {
                        ResolvePerDrawEnvironment(in item, frameCtx, ref drawCtx);
                    }
                    bool mdiBindlessGroup = false;
                    int mdiInstStart = instanceCount;
                    int mdiOutBase = chunkMdiOutCmds;
                    int mdiCounterSlot = chunkMdiGroupCount;

                    if (item.IsFallbackPbr)
                    {
                        bool formedVulkanMdi = false;
                        if (useVulkanMdi)
                        {
                            var firstFbMat = GetFallbackMaterialByKey(item.MaterialKey);
                            var firstLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                            var firstSampler = firstFbMat.MaterialSampler.IsValid ? firstFbMat.MaterialSampler : _fallbackLinearWrapSampler;
                            var firstSpecImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
                            int firstLmIdx = drawCtx.Lightmap?.Index ?? -1;
                            int maxMdi = (int)Math.Min(vkDevice!.Capabilities.MaxMultiDrawIndirectCount, 65536u);
                            int savedMdiDraws = chunkMdiDrawCount;

                            if (TryBuildFallbackMdiDrawData(vkDevice, in item, firstFbMat, frameCtx, in drawCtx, isMirrored, useVulkanBindless, out var firstMdiData))
                            {
                                EnsureArrayCapacity(ref _cpuFallbackMdiDraws, chunkMdiDrawCount + 1, 256);
                                EnsureArrayCapacity(ref _cpuGpuCullMdiTemplates, (instanceCount + 1) * 5, GpuCullInitialInstanceCapacity * 5);
                                _cpuFallbackMdiDraws[chunkMdiDrawCount] = firstMdiData;
                                int tw0 = instanceCount * 5;
                                _cpuGpuCullMdiTemplates[tw0] = checked((uint)mesh.Count);
                                _cpuGpuCullMdiTemplates[tw0 + 1] = 1u;
                                _cpuGpuCullMdiTemplates[tw0 + 2] = checked((uint)mesh.StartIndex);
                                _cpuGpuCullMdiTemplates[tw0 + 3] = 0u;
                                _cpuGpuCullMdiTemplates[tw0 + 4] = checked((uint)chunkMdiDrawCount);
                                chunkMdiDrawCount++;

                                while (cursor + runCount < totalCount && runCount < maxMdi)
                                {
                                    ref readonly var cand = ref span[cursor + runCount];
                                    if (!CanMergeFallbackMdiDraw(in item, firstFbMat, in mesh, firstLayout, firstSampler, firstSpecImg, in drawCtx, firstLmIdx, isMirrored,
                                        in cand, frameCtx, useVulkanBindless, out var candMat, out var candDrawCtx))
                                    {
                                        break;
                                    }
                                    if (!TryBuildFallbackMdiDrawData(vkDevice, in cand, candMat, frameCtx, in candDrawCtx, isMirrored, useVulkanBindless, out var candMdiData))
                                    {
                                        break;
                                    }
                                    ref readonly var candMesh = ref GetMeshByKey(cand.MeshKey);
                                    EnsureArrayCapacity(ref _cpuFallbackMdiDraws, chunkMdiDrawCount + 1, 256);
                                    EnsureArrayCapacity(ref _cpuGpuCullMdiTemplates, (instanceCount + runCount + 1) * 5, GpuCullInitialInstanceCapacity * 5);
                                    _cpuFallbackMdiDraws[chunkMdiDrawCount] = candMdiData;
                                    int tw = (instanceCount + runCount) * 5;
                                    _cpuGpuCullMdiTemplates[tw] = checked((uint)candMesh.Count);
                                    _cpuGpuCullMdiTemplates[tw + 1] = 1u;
                                    _cpuGpuCullMdiTemplates[tw + 2] = checked((uint)candMesh.StartIndex);
                                    _cpuGpuCullMdiTemplates[tw + 3] = 0u;
                                    _cpuGpuCullMdiTemplates[tw + 4] = checked((uint)chunkMdiDrawCount);
                                    chunkMdiDrawCount++;
                                    runCount++;
                                }

                                if (runCount >= 2)
                                {
                                    formedVulkanMdi = true;
                                    mdiBindlessGroup = useVulkanBindless;
                                }
                                else
                                {
                                    chunkMdiDrawCount = savedMdiDraws;
                                    runCount = 1;
                                }
                            }
                        }

                        if (formedVulkanMdi)
                        {
                            kind = GpuCullBatchKind.VulkanFallbackMdiGroup;
                            itemRingBytes = 0;
                        }
                        else
                        {
                            if (allowInstancing)
                            {
                                while (cursor + runCount < totalCount
                                    && runCount < 1024
                                    && CanBatchFallbackPbrItems(in item, in span[cursor + runCount], isMirrored))
                                {
                                    runCount++;
                                }
                            }
                            kind = runCount >= 2 ? GpuCullBatchKind.FallbackInstanced : GpuCullBatchKind.FallbackSingle;
                            itemRingBytes = kind == GpuCullBatchKind.FallbackInstanced
                                ? fbObjAlignedBytes + fbBatchAlignedBytes
                                : fbObjAlignedBytes;
                        }
                    }
                    else if (depthOnly)
                    {
                        var depthPass = material!.HdrpDepthPass!;
                        if (allowInstancing
                            && depthPass.InstancedPass is { MaxBatchInstances: >= 2 } instDepthPass
                            && CanCompactUnityInstancedPass(instDepthPass, includeFragment: true))
                        {
                            while (cursor + runCount < totalCount
                                && runCount < instDepthPass.MaxBatchInstances
                                && !span[cursor + runCount].IsFallbackPbr
                                && CanBatchRealDepthItems(in item, in span[cursor + runCount], isMirrored, instDepthPass)
                                && ShouldDrawHdrpDepthPrepassItem(in span[cursor + runCount], material, frameCtx))
                            {
                                runCount++;
                            }
                        }
                        kind = runCount >= 2 ? GpuCullBatchKind.RealInstanced : GpuCullBatchKind.RealSingle;
                        var targetPass = kind == GpuCullBatchKind.RealInstanced ? depthPass.InstancedPass! : depthPass;
                        var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, targetPass.Gpu.CanUseSplitDepth20);
                        (_, includeFrag) = GetHdrpDepthPipeline(targetPass, !isMirrored, layout);
                        itemRingBytes = kind == GpuCullBatchKind.RealInstanced
                            ? MeasureUniformOnlyInstancedPassCbRingBytes(targetPass, includeFrag)
                            : MeasurePassCbRingBytes(targetPass, includeFrag);
                    }
                    else if (isBuiltInDepthPrePass)
                    {
                        var basePass = material!.Passes[0];
                        if (allowInstancing
                            && basePass.InstancedPass is { MaxBatchInstances: >= 2 } instDepthPass
                            && CanCompactUnityInstancedPass(instDepthPass, includeFragment: false))
                        {
                            while (cursor + runCount < totalCount
                                && runCount < instDepthPass.MaxBatchInstances
                                && !span[cursor + runCount].IsFallbackPbr
                                && CanBatchRealDepthItems(in item, in span[cursor + runCount], isMirrored, instDepthPass))
                            {
                                runCount++;
                            }
                        }
                        kind = runCount >= 2 ? GpuCullBatchKind.RealInstanced : GpuCullBatchKind.RealSingle;
                        var targetPass = kind == GpuCullBatchKind.RealInstanced ? basePass.InstancedPass! : basePass;
                        includeFrag = false;
                        itemRingBytes = kind == GpuCullBatchKind.RealInstanced
                            ? MeasureUniformOnlyInstancedPassCbRingBytes(targetPass, includeFragment: false)
                            : MeasurePassCbRingBytes(targetPass, includeFragment: false);
                    }
                    else
                    {
                        bool disableInstancingForForwardAdd = !material!.IsLinear && material.ForwardAddPass != null && hasBuiltInAddLights;
                        if (allowInstancing
                            && !disableInstancingForForwardAdd
                            && TryGetBatchableInstancedColorInfo(material, out int maxBatch))
                        {
                            bool allCompactable = true;
                            for (int p = 0; p < material.Passes.Length; p++)
                            {
                                if (!CanCompactUnityInstancedPass(material.Passes[p].InstancedPass!, includeFragment: true))
                                {
                                    allCompactable = false;
                                    break;
                                }
                            }
                            if (allCompactable)
                            {
                                while (cursor + runCount < totalCount
                                    && runCount < maxBatch
                                    && CanBatchAllMaterialPasses(material, in item, in span[cursor + runCount], isMirrored, frameCtx))
                                {
                                    runCount++;
                                }
                            }
                        }
                        kind = runCount >= 2 ? GpuCullBatchKind.RealInstanced : GpuCullBatchKind.RealSingle;
                        for (int p = 0; p < material.Passes.Length; p++)
                        {
                            itemRingBytes += kind == GpuCullBatchKind.RealInstanced
                                ? MeasureUniformOnlyInstancedPassCbRingBytes(material.Passes[p].InstancedPass!, includeFragment: true)
                                : MeasurePassCbRingBytes(material.Passes[p], includeFragment: true);
                        }
                    }

                    if (batchCount > 0 && ringNeededBytes + itemRingBytes > _cbRingCapacity)
                    {
                        if (kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                        {
                            chunkMdiDrawCount -= runCount;
                        }
                        break;
                    }

                    var matrixCache = new DrawMatrixCache
                    {
                        World = item.WorldUnity,
                        IsMirrored = isMirrored
                    };

                    bool skipped = false;
                    FallbackObjectCb fbObjCb = default;
                    if (item.IsFallbackPbr)
                    {
                        if (kind != GpuCullBatchKind.VulkanFallbackMdiGroup)
                        {
                            var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                            fbObjCb = BuildFallbackObjectCb(in item, fbMat, frameCtx, in drawCtx, isMirrored);
                        }
                    }
                    else
                    {
                        EnsureMaterialFrameValues(material!, frameCtx);
                        int passCount = (depthOnly || isBuiltInDepthPrePass) ? 1 : material!.Passes.Length;
                        for (int p = 0; p < passCount; p++)
                        {
                            var baseCp = depthOnly ? material!.HdrpDepthPass! : material!.Passes[p];
                            var cp = kind == GpuCullBatchKind.RealInstanced ? baseCp.InstancedPass! : baseCp;
                            try
                            {
                                EnsurePassPerDrawBaseDataFresh(material!, cp, includeFrag,
                                    frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx);
                            }
                            catch (Exception ex) when (!depthOnly && !isBuiltInDepthPrePass && !material!.IsHdrpMeshDecal &&
                                ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                            {
                                skipped = true;
                                if (_warnedPassErrors.Add((item.MaterialKey, cp.Operation.Pass.PassName)))
                                {
                                    Logger.Warning($"Scene shader pass '{cp.Operation.Pass.PassName}' was skipped: {ex.Message}");
                                }
                            }
                        }
                    }

                    int visBase = visibleIndexSlots;
                    int firstUnitySlice = unitySliceCount;
                    int batchIndex = batchCount;
                    uint argUIntOffset = checked((uint)(batchIndex * 5));

                    if (!skipped)
                    {
                        if (kind == GpuCullBatchKind.FallbackInstanced)
                        {
                            EnsureArrayCapacity(ref _cpuFallbackInstances, fallbackInstanceCount + runCount, GpuCullInitialBatchCapacity);
                            bool hasLm = drawCtx.Lightmap != null;
                            var identitySt = new NumericsVector4(1f, 1f, 0f, 0f);
                            for (int b = 0; b < runCount; b++)
                            {
                                ref readonly var d = ref span[cursor + b];
                                if (!NumericsMatrix4x4.Invert(d.WorldUnity, out var invWorld))
                                {
                                    invWorld = NumericsMatrix4x4.Identity;
                                }
                                var st = d.LightmapScaleOffset;
                                _cpuFallbackInstances[fallbackInstanceCount + b] = new FallbackInstanceData
                                {
                                    ObjectToWorld = d.WorldUnity,
                                    WorldToObject = invWorld,
                                    LightmapST = hasLm && !(st.X == 0f && st.Y == 0f) ? st : identitySt
                                };
                            }
                        }
                        else if (kind == GpuCullBatchKind.RealInstanced)
                        {
                            int passCount = (depthOnly || isBuiltInDepthPrePass) ? 1 : material!.Passes.Length;
                            for (int p = 0; p < passCount; p++)
                            {
                                var baseCp = depthOnly ? material!.HdrpDepthPass! : material!.Passes[p];
                                var instCp = baseCp.InstancedPass!;
                                PackUnityCompactedPassBuffers(
                                    instCp,
                                    includeFrag,
                                    span,
                                    cursor,
                                    runCount,
                                    isMirrored,
                                    frameCtx.View,
                                    frameCtx.RenderProjection,
                                    frameCtx,
                                    ref drawCtx,
                                    material!.IsLinear,
                                    argUIntOffset,
                                    checked((uint)visBase),
                                    ref unityCbByteCursor,
                                    ref unityTaskCount,
                                    ref unityArrayTaskCount,
                                    ref unitySliceCount);
                            }
                        }

                        // Populate GPU culling batch descriptor + per-instance bounds.
                        EnsureArrayCapacity(ref _cpuCullBatches, batchCount + 1, GpuCullInitialBatchCapacity);
                        uint batchFlags = kind switch
                        {
                            GpuCullBatchKind.FallbackInstanced => GpuCullBatchDesc.FlagFallbackInstanced,
                            GpuCullBatchKind.RealInstanced => GpuCullBatchDesc.FlagUnityCbCompacted,
                            _ => 0u
                        };
                        _cpuCullBatches[batchIndex] = new GpuCullBatchDesc
                        {
                            IndirectArgUIntOffset = argUIntOffset,
                            OutputPayloadBase = checked((uint)visBase),
                            MaxBatchInstances = checked((uint)runCount),
                            Flags = batchFlags
                        };

                        EnsureArrayCapacity(ref _cpuCullInstances, instanceCount + runCount, GpuCullInitialInstanceCapacity);
                        for (int b = 0; b < runCount; b++)
                        {
                            ref readonly var d = ref span[cursor + b];
                            ComputeConservativeDrawAabb(in d, out var minW, out var maxW);
                            uint instFlags = ResolveGpuCullInstanceFlags(in d, material, depthOnly || isBuiltInDepthPrePass);
                            _cpuCullInstances[instanceCount + b] = new GpuCullInstanceInput
                            {
                                AabbMin = minW,
                                BatchIndex = checked((uint)batchIndex),
                                AabbMax = maxW,
                                LocalIndex = checked((uint)b),
                                GlobalPayloadIndex = kind == GpuCullBatchKind.FallbackInstanced
                                    ? checked((uint)(fallbackInstanceCount + b))
                                    : checked((uint)b),
                                Flags = instFlags
                            };
                        }

                        instanceCount += runCount;
                        if (kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                        {
                            chunkMdiGroupCount++;
                            chunkMdiOutCmds += runCount;
                        }
                        else if (kind == GpuCullBatchKind.FallbackInstanced)
                        {
                            fallbackInstanceCount += runCount;
                            visibleIndexSlots += runCount;
                        }
                        else if (kind == GpuCullBatchKind.RealInstanced)
                        {
                            visibleIndexSlots += runCount;
                        }
                        ringNeededBytes += itemRingBytes;
                    }
                    else
                    {
                        EnsureArrayCapacity(ref _cpuCullBatches, batchCount + 1, GpuCullInitialBatchCapacity);
                        _cpuCullBatches[batchIndex] = default;
                    }

                    EnsureArrayCapacity(ref _cpuBatchRecords, batchCount + 1, GpuCullInitialBatchCapacity);
                    _cpuBatchRecords[batchIndex] = new GpuCullBatchRecord
                    {
                        FirstItemIndex = cursor,
                        BatchCount = runCount,
                        IndirectArgSlot = batchIndex,
                        VisibleIndicesBase = visBase,
                        FirstRingSlice = 0,
                        FirstUnityCbSlice = firstUnitySlice,
                        UnityCbSliceCount = unitySliceCount - firstUnitySlice,
                        MdiInstanceStart = mdiInstStart,
                        MdiOutCmdBase = mdiOutBase,
                        MdiGroupCounterSlot = mdiCounterSlot,
                        Kind = kind,
                        IsMirrored = isMirrored,
                        IncludeFragment = includeFrag,
                        Skipped = skipped,
                        MdiBindless = mdiBindlessGroup,
                        DrawCtx = drawCtx,
                        MatrixCache = matrixCache,
                        FallbackObjCb = fbObjCb
                    };
                    batchCount++;
                    cursor += runCount;
                }

                if (batchCount == 0 || instanceCount == 0)
                {
                    continue;
                }

                // 2. Pack uniform / single-draw per-draw CB slices into the CB ring buffer in ONE Map/Unmap.
                _chunkSliceCount = 0;
                if (ringNeededBytes > 0)
                {
                    nint mappedBase = BeginCbRingChunkMap(ringNeededBytes, out int startOffset);
                    int writeOffset = startOffset;
                    try
                    {
                        for (int b = 0; b < batchCount; b++)
                        {
                            ref var rec = ref _cpuBatchRecords[b];
                            rec.FirstRingSlice = _chunkSliceCount;
                            if (rec.Skipped || rec.Kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                            {
                                continue;
                            }
                            if (rec.Kind == GpuCullBatchKind.FallbackSingle)
                            {
                                AppendChunkSlice(PackStructToRing(mappedBase, ref writeOffset, in rec.FallbackObjCb));
                            }
                            else if (rec.Kind == GpuCullBatchKind.FallbackInstanced)
                            {
                                AppendChunkSlice(PackStructToRing(mappedBase, ref writeOffset, in rec.FallbackObjCb));
                                var batchCb = new FallbackIndirectBatchCb
                                {
                                    BaseVisibleOffset = checked((uint)rec.VisibleIndicesBase)
                                };
                                AppendChunkSlice(PackStructToRing(mappedBase, ref writeOffset, in batchCb));
                            }
                            else if (rec.Kind == GpuCullBatchKind.RealSingle)
                            {
                                ref readonly var item = ref span[rec.FirstItemIndex];
                                var mat = GetMaterialByKey(item.MaterialKey);
                                int passCount = (depthOnly || isBuiltInDepthPrePass) ? 1 : mat.Passes.Length;
                                int seenShared = 0;
                                for (int p = 0; p < passCount; p++)
                                {
                                    var cp = depthOnly ? mat.HdrpDepthPass! : mat.Passes[p];
                                    PackPassPerDrawToRing(mappedBase, ref writeOffset, cp, rec.IncludeFragment,
                                        ref rec.MatrixCache, frameCtx.View, frameCtx.RenderProjection,
                                        frameCtx, ref rec.DrawCtx, mat.IsLinear, ref seenShared);
                                }
                            }
                            else // RealInstanced
                            {
                                ref readonly var item = ref span[rec.FirstItemIndex];
                                var mat = GetMaterialByKey(item.MaterialKey);
                                int passCount = (depthOnly || isBuiltInDepthPrePass) ? 1 : mat.Passes.Length;
                                for (int p = 0; p < passCount; p++)
                                {
                                    var baseCp = depthOnly ? mat.HdrpDepthPass! : mat.Passes[p];
                                    var instCp = baseCp.InstancedPass!;
                                    if (instCp.Vertex.PerDrawBuffers.Length > 0)
                                    {
                                        PackUniformOnlyInstancedStageToRing(mappedBase, ref writeOffset, instCp.Vertex,
                                            ref rec.MatrixCache, frameCtx.View, frameCtx.RenderProjection,
                                            frameCtx, ref rec.DrawCtx, mat.IsLinear);
                                    }
                                    if (rec.IncludeFragment && instCp.Fragment.PerDrawBuffers.Length > 0)
                                    {
                                        PackUniformOnlyInstancedStageToRing(mappedBase, ref writeOffset, instCp.Fragment,
                                            ref rec.MatrixCache, frameCtx.View, frameCtx.RenderProjection,
                                            frameCtx, ref rec.DrawCtx, mat.IsLinear);
                                    }
                                    if (instCp.Geometry is { PerDrawBuffers.Length: > 0 } gs)
                                    {
                                        PackUniformOnlyInstancedStageToRing(mappedBase, ref writeOffset, gs,
                                            ref rec.MatrixCache, frameCtx.View, frameCtx.RenderProjection,
                                            frameCtx, ref rec.DrawCtx, mat.IsLinear);
                                    }
                                }
                            }
                        }
                    }
                    finally
                    {
                        _device.UnmapDynamicBuffer(_cbRingBuffer);
                        _cbRingOffset = writeOffset;
                    }
                }

                // 3. Ensure GPU culling buffers and upload chunk descriptors + initial indirect arguments.
                EnsureGpuCullBufferCapacities(
                    instanceCount,
                    batchCount,
                    visibleIndexSlots,
                    fallbackInstanceCount,
                    unityCbByteCursor,
                    unityTaskCount,
                    unityArrayTaskCount);

                _device.UpdateBuffer(_cullInstancesBuffer, MemoryMarshal.AsBytes(_cpuCullInstances.AsSpan(0, instanceCount)));
                _device.UpdateBuffer(_cullBatchesBuffer, MemoryMarshal.AsBytes(_cpuCullBatches.AsSpan(0, batchCount)));
                if (fallbackInstanceCount > 0)
                {
                    _device.UpdateBuffer(_cullFallbackInstancesBuffer, MemoryMarshal.AsBytes(_cpuFallbackInstances.AsSpan(0, fallbackInstanceCount)));
                }
                if (unityTaskCount > 0 && unityCbByteCursor > 0)
                {
                    _device.UpdateBuffer(_cullUnitySrcCbBuffer, _cpuUnitySrcCbBytes.AsSpan(0, unityCbByteCursor));
                    _device.UpdateBuffer(_cullUnityTasksBuffer, MemoryMarshal.AsBytes(_cpuUnityTasks.AsSpan(0, unityTaskCount)));
                    if (unityArrayTaskCount > 0)
                    {
                        _device.UpdateBuffer(_cullUnityArrayTasksBuffer, MemoryMarshal.AsBytes(_cpuUnityArrayTasks.AsSpan(0, unityArrayTaskCount)));
                    }
                }

                // Initialize both InitialPass [0..batchCount-1] and RescuePass [batchCount..2*batchCount-1] indirect args.
                int totalArgUInts = checked(batchCount * 2 * 5);
                EnsureArrayCapacity(ref _cpuIndirectInitArgs, totalArgUInts, GpuCullInitialBatchCapacity * 10);
                int rescueBaseUInt = batchCount * 5;
                for (int b = 0; b < batchCount; b++)
                {
                    ref readonly var rec = ref _cpuBatchRecords[b];
                    uint idxCount = rec.Skipped ? 0u : checked((uint)GetMeshByKey(span[rec.FirstItemIndex].MeshKey).Count);
                    int o0 = b * 5;
                    _cpuIndirectInitArgs[o0] = idxCount;
                    _cpuIndirectInitArgs[o0 + 1] = 0u;
                    _cpuIndirectInitArgs[o0 + 2] = 0u;
                    _cpuIndirectInitArgs[o0 + 3] = 0u;
                    _cpuIndirectInitArgs[o0 + 4] = 0u;

                    int o1 = rescueBaseUInt + o0;
                    _cpuIndirectInitArgs[o1] = idxCount;
                    _cpuIndirectInitArgs[o1 + 1] = 0u;
                    _cpuIndirectInitArgs[o1 + 2] = 0u;
                    _cpuIndirectInitArgs[o1 + 3] = 0u;
                    _cpuIndirectInitArgs[o1 + 4] = 0u;
                }
                _device.UpdateIndirectArgumentsBuffer(_cullIndirectArgsBuffer, _cpuIndirectInitArgs.AsSpan(0, totalArgUInts));

                if (chunkMdiGroupCount > 0)
                {
                    EnsureVulkanGpuCullMdiResources(instanceCount, chunkMdiOutCmds, chunkMdiGroupCount);
                    int drawArenaBase = UploadVulkanMdiDrawDataArena(_cpuFallbackMdiDraws.AsSpan(0, chunkMdiDrawCount));
                    if (drawArenaBase != 0)
                    {
                        for (int b = 0; b < batchCount; b++)
                        {
                            ref readonly var rec = ref _cpuBatchRecords[b];
                            if (!rec.Skipped && rec.Kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                            {
                                for (int i = 0; i < rec.BatchCount; i++)
                                {
                                    _cpuGpuCullMdiTemplates[(rec.MdiInstanceStart + i) * 5 + 4] += checked((uint)drawArenaBase);
                                }
                            }
                        }
                    }
                    EnsureArrayCapacity(ref _cpuGpuCullMdiTemplates, instanceCount * 5, GpuCullInitialInstanceCapacity * 5);
                    _device.UpdateBuffer(_vkGpuCullMdiTemplateBuffer, MemoryMarshal.AsBytes(_cpuGpuCullMdiTemplates.AsSpan(0, instanceCount * 5)));
                    _device.ClearComputeOutput(_vkGpuCullMdiCountsBuffer);
                }

                // 4. Initial Pass: Frustum + Previous-Frame Hi-Z (or Current-Frame Hi-Z single pass, or Frustum-only on frame 0).
                bool pass0UseHiZ = useCurrentDepthHiZSinglePass || _frameUsePrevHiZ;
                var pass0HiZTex = useCurrentDepthHiZSinglePass ? _currHiZTexture : _prevHiZTexture;
                var pass0HiZVp = useCurrentDepthHiZSinglePass ? frameCtx.ViewProj : _prevHiZViewProj;
                int pass1UnityCbByteBase = _cullUnityCbPoolByteCapacity;

                DispatchGpuCullAndCompact(
                    frameCtx,
                    instanceCount,
                    batchCount,
                    passMode: 0,
                    useHiZ: pass0UseHiZ,
                    pass0HiZTex,
                    in pass0HiZVp,
                    indirectArgBaseUInt: 0u,
                    unityTaskCount,
                    unityCbByteCursor,
                    unityCbDstByteOffset: 0);

                if (chunkMdiGroupCount > 0)
                {
                    DispatchVulkanMdiCompaction(
                        vkDevice!,
                        batchCount,
                        chunkMdiGroupCount,
                        expectedVisState: 1u,
                        outCmdBaseOffset: 0,
                        counterBaseWord: 0,
                        totalOutCmdsPerPass: chunkMdiOutCmds);
                }

                EmitGpuCulledIndirectDraws(
                    colorTarget,
                    span,
                    batchCount,
                    indirectArgByteBase: 0,
                    unityCbByteBase: 0,
                    mdiOutCmdPassBase: 0,
                    mdiCounterPassBase: 0,
                    frameCtx,
                    rendered,
                    markRendered: !depthOnly && !isBuiltInDepthPrePass,
                    secondary,
                    extra,
                    depthOnly,
                    isBuiltInDepthPrePass,
                    token);
                _frameDirtyDepthSinceHiZ = true;

                // 5. Disocclusion Rescue Pass: Build current-frame Hi-Z from InitialPass depth and re-test ONLY occluded instances.
                if (!useCurrentDepthHiZSinglePass && _frameUsePrevHiZ)
                {
                    bool currReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
                    BuildHiZPyramid(_depthTexture, _currHiZTexture, frameCtx.Width, frameCtx.Height, currReversedZ);

                    DispatchGpuCullAndCompact(
                        frameCtx,
                        instanceCount,
                        batchCount,
                        passMode: 1,
                        useHiZ: true,
                        _currHiZTexture,
                        in frameCtx.ViewProj,
                        indirectArgBaseUInt: checked((uint)rescueBaseUInt),
                        unityTaskCount,
                        unityCbByteCursor,
                        unityCbDstByteOffset: pass1UnityCbByteBase);
                    LastGpuPhase2RescueDispatched = true;

                    if (chunkMdiGroupCount > 0)
                    {
                        DispatchVulkanMdiCompaction(
                            vkDevice!,
                            batchCount,
                            chunkMdiGroupCount,
                            expectedVisState: 3u,
                            outCmdBaseOffset: chunkMdiOutCmds,
                            counterBaseWord: chunkMdiGroupCount,
                            totalOutCmdsPerPass: chunkMdiOutCmds);
                    }

                    EmitGpuCulledIndirectDraws(
                        colorTarget,
                        span,
                        batchCount,
                        indirectArgByteBase: checked(rescueBaseUInt * sizeof(uint)),
                        unityCbByteBase: pass1UnityCbByteBase,
                        mdiOutCmdPassBase: chunkMdiOutCmds,
                        mdiCounterPassBase: chunkMdiGroupCount,
                        frameCtx,
                        rendered,
                        markRendered: false,
                        secondary,
                        extra,
                        depthOnly,
                        isBuiltInDepthPrePass,
                        token);
                    _frameDirtyDepthSinceHiZ = true;
                }
            }
        }

        private void EmitGpuCulledIndirectDraws(
            GpuTextureHandle colorTarget,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int batchCount,
            int indirectArgByteBase,
            int unityCbByteBase,
            int mdiOutCmdPassBase,
            int mdiCounterPassBase,
            SceneFrameContext frameCtx,
            BitsetReadOnlySet rendered,
            bool markRendered,
            GpuTextureHandle secondary,
            IReadOnlyList<GpuTextureHandle>? extra,
            bool depthOnly,
            bool isBuiltInDepthPrePass,
            CancellationToken token)
        {
            var bindState = default(PassBindState);
            bindState.LastLightmapIndex = int.MinValue;
            bindState.LastFallbackMaterialKey = int.MinValue;
            bool fallbackIndirectSrvsBound = false;
            var vkDevice = _device as VulkanPreviewDevice;
            bool vkBindlessBound = false;
            bool useIndirectCount = UsesVulkanIndirectCount;

            for (int b = 0; b < batchCount; b++)
            {
                token.ThrowIfCancellationRequested();
                ref var rec = ref _cpuBatchRecords[b];
                if (rec.Skipped)
                {
                    continue;
                }

                ref readonly var item = ref items[rec.FirstItemIndex];
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                int argByteOffset = indirectArgByteBase + rec.IndirectArgSlot * 20;
                int ringCursor = rec.FirstRingSlice;

                if (rec.Kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                {
                    var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                    DrawFallbackPbrVulkanMdiGroup(
                        vkDevice!,
                        colorTarget,
                        in item,
                        fbMat,
                        in mesh,
                        frameCtx,
                        in rec.DrawCtx,
                        rec.IsMirrored,
                        rec.MdiBindless,
                        _vkGpuCullMdiOutBuffer,
                        mdiOutCmdPassBase + rec.MdiOutCmdBase,
                        rec.BatchCount,
                        rec.BatchCount,
                        useIndirectCount ? _vkGpuCullMdiCountsBuffer : default,
                        mdiCounterPassBase + rec.MdiGroupCounterSlot,
                        ref bindState,
                        ref vkBindlessBound);
                    LastIndirectDrawCount++;
                    if (markRendered)
                    {
                        for (int i = 0; i < rec.BatchCount; i++)
                        {
                            rendered.Add(items[rec.FirstItemIndex + i].ItemIndex);
                        }
                    }
                    continue;
                }

                if (rec.Kind is GpuCullBatchKind.FallbackSingle or GpuCullBatchKind.FallbackInstanced)
                {
                    var fbMat = GetFallbackMaterialByKey(item.MaterialKey);
                    var objSlice = _chunkSlices[ringCursor];
                    if (rec.Kind == GpuCullBatchKind.FallbackInstanced)
                    {
                        var batchSlice = _chunkSlices[ringCursor + 1];
                        DrawFallbackPbrInstancedIndirectBatch(
                            colorTarget,
                            in item,
                            fbMat,
                            in mesh,
                            frameCtx,
                            in rec.DrawCtx,
                            ref bindState,
                            objSlice,
                            batchSlice,
                            _cullFallbackInstancesBuffer,
                            _cullVisibleIndicesBuffer,
                            _cullIndirectArgsBuffer,
                            argByteOffset,
                            ref fallbackIndirectSrvsBound);
                    }
                    else
                    {
                        DrawFallbackPbrObjectIndirect(
                            colorTarget,
                            in item,
                            fbMat,
                            in mesh,
                            frameCtx,
                            in rec.DrawCtx,
                            ref bindState,
                            objSlice,
                            _cullIndirectArgsBuffer,
                            argByteOffset);
                    }

                    LastIndirectDrawCount++;
                    if (markRendered)
                    {
                        for (int i = 0; i < rec.BatchCount; i++)
                        {
                            rendered.Add(items[rec.FirstItemIndex + i].ItemIndex);
                        }
                    }
                    continue;
                }

                if (bindState.IsFallbackBound)
                {
                    bindState.IsFallbackBound = false;
                    bindState.InvalidateConstantBuffers();
                }
                fallbackIndirectSrvsBound = false;

                var material = GetMaterialByKey(item.MaterialKey);
                long drawSeq = ++_drawSeq;
                int passCount = (depthOnly || isBuiltInDepthPrePass) ? 1 : material.Passes.Length;

                if (rec.Kind == GpuCullBatchKind.RealInstanced)
                {
                    int unitySliceCursor = rec.FirstUnityCbSlice;
                    bool drawn = false;
                    for (int p = 0; p < passCount; p++)
                    {
                        var baseCp = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                        var instPass = baseCp.InstancedPass!;
                        try
                        {
                            DrawInstancedRealIndirectBatch(
                                colorTarget,
                                material,
                                instPass,
                                in mesh,
                                rec.IsMirrored,
                                ref rec.MatrixCache,
                                ref bindState,
                                frameCtx,
                                ref rec.DrawCtx,
                                secondary,
                                extra,
                                drawSeq,
                                depthOnly,
                                isBuiltInDepthPrePass,
                                ref ringCursor,
                                ref unitySliceCursor,
                                unityCbByteBase,
                                _cullIndirectArgsBuffer,
                                argByteOffset);
                            LastIndirectDrawCount++;
                            drawn = true;
                        }
                        catch (Exception ex) when (!depthOnly && !isBuiltInDepthPrePass && !material.IsHdrpMeshDecal &&
                            ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                        {
                            bindState = default;
                            bindState.LastLightmapIndex = int.MinValue;
                            bindState.LastFallbackMaterialKey = int.MinValue;
                            if (_warnedPassErrors.Add((item.MaterialKey, instPass.Operation.Pass.PassName)))
                            {
                                Logger.Warning($"Scene shader pass '{instPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                            }
                        }
                    }
                    if (drawn && markRendered)
                    {
                        for (int i = 0; i < rec.BatchCount; i++)
                        {
                            rendered.Add(items[rec.FirstItemIndex + i].ItemIndex);
                        }
                    }
                    continue;
                }

                // RealSingle
                bool singleDrawn = false;
                for (int p = 0; p < passCount; p++)
                {
                    var compiledPass = depthOnly ? material.HdrpDepthPass! : material.Passes[p];
                    try
                    {
                        DrawRealSingleIndirectObject(
                            colorTarget,
                            material,
                            compiledPass,
                            in mesh,
                            ref rec.MatrixCache,
                            ref bindState,
                            frameCtx,
                            ref rec.DrawCtx,
                            secondary,
                            extra,
                            drawSeq,
                            depthOnly,
                            isBuiltInDepthPrePass,
                            ref ringCursor,
                            _cullIndirectArgsBuffer,
                            argByteOffset);
                        LastIndirectDrawCount++;
                        singleDrawn = true;
                    }
                    catch (Exception ex) when (!depthOnly && !isBuiltInDepthPrePass && !material.IsHdrpMeshDecal &&
                        ex is InvalidDataException or NotSupportedException or InvalidOperationException)
                    {
                        bindState = default;
                        bindState.LastLightmapIndex = int.MinValue;
                        bindState.LastFallbackMaterialKey = int.MinValue;
                        if (_warnedPassErrors.Add((item.MaterialKey, compiledPass.Operation.Pass.PassName)))
                        {
                            Logger.Warning($"Scene shader pass '{compiledPass.Operation.Pass.PassName}' was skipped: {ex.Message}");
                        }
                    }
                }

                if (singleDrawn && !depthOnly && !isBuiltInDepthPrePass && !material.IsLinear
                    && material.ForwardAddPass is { } forwardAddPass
                    && frameCtx.SceneLighting?.AdditionalLights is { Count: > 0 } addLights)
                {
                    DrawBuiltInForwardAddPasses(
                        colorTarget,
                        material,
                        forwardAddPass,
                        in item,
                        in mesh,
                        ref rec.MatrixCache,
                        ref bindState,
                        frameCtx,
                        addLights,
                        rebindPerDrawCbSlot: false,
                        _cullIndirectArgsBuffer,
                        argByteOffset);
                }

                if (singleDrawn && markRendered)
                {
                    rendered.Add(item.ItemIndex);
                }
            }
        }

        private void DrawRealSingleIndirectObject(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass compiledPass,
            in SceneMesh mesh,
            ref DrawMatrixCache matrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext drawCtx,
            GpuTextureHandle secondaryColorTarget,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets,
            long drawSeq,
            bool depthOnly,
            bool isBuiltInDepthPrePass,
            ref int ringSliceCursor,
            GpuIndirectBufferHandle indirectArgs,
            int argByteOffset)
        {
            var pass = compiledPass.Operation.Pass;
            bool frontCounterClockwise = !matrixCache.IsMirrored;
            bool isDepthPass = depthOnly || isBuiltInDepthPrePass;
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: isDepthPass, compiledPass.Gpu.CanUseSplitDepth20);
            GpuGraphicsPipelineHandle pipeline;
            bool bindFragment;
            if (isBuiltInDepthPrePass)
            {
                pipeline = GetDepthOnlyPipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = false;
            }
            else if (depthOnly)
            {
                (pipeline, bindFragment) = GetHdrpDepthPipeline(compiledPass, frontCounterClockwise, layout);
            }
            else if (_hdrpSinglePassGBufferActive
                && material.CanUseSinglePassHdrpGBuffer
                && pass.State.ZTest == ShaderPreviewDepth.Equal)
            {
                pipeline = GetSinglePassHdrpGBufferPipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = GetOpaquePipeline(pass, compiledPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: isDepthPass ? default : colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: isDepthPass ? default : secondaryColorTarget,
                    AdditionalColorTargets: isDepthPass ? null : additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            var topology = compiledPass.HasTessellation ? PreviewPrimitiveTopology.TrianglePatchList : PreviewPrimitiveTopology.TriangleList;
            BindMeshGeometry(in mesh, layout, topology, ref bindState);

            int effectiveLmIdx = drawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, compiledPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);
                BindCompiledStageResources(material, compiledPass, compiledPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    compiledPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                if (bindFragment)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                }
                if (compiledPass.Geometry != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                }
                if (compiledPass.Hull != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Hull, ShaderPreviewProgramKind.Hull,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                }
                if (compiledPass.Domain != null)
                {
                    BindCompiledStageResources(material, compiledPass, compiledPass.Domain, ShaderPreviewProgramKind.Domain,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in drawCtx, ref bindState, true);
                }
                bindState.LastMaterialPass = compiledPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
            }
            else if (compiledPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx || bindState.LastSpecCubeImage != drawCtx.SpecCube.Image))
            {
                RebindDynamicPerDrawTextures(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in drawCtx);
                if (bindFragment)
                {
                    RebindDynamicPerDrawTextures(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in drawCtx);
                }
                if (compiledPass.Geometry != null) RebindDynamicPerDrawTextures(compiledPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in drawCtx);
                if (compiledPass.Hull != null) RebindDynamicPerDrawTextures(compiledPass.Hull, ShaderPreviewProgramKind.Hull, frameCtx, in drawCtx);
                if (compiledPass.Domain != null) RebindDynamicPerDrawTextures(compiledPass.Domain, ShaderPreviewProgramKind.Domain, frameCtx, in drawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = drawCtx.SpecCube.Image;
            }

            bool rebindSlot = _device.BackendKind == ShaderPreviewBackendKind.OpenGL;
            if (compiledPass.Vertex.PerDrawBuffers.Length > 0)
            {
                BindStagePerDrawBuffersFromRing(compiledPass.Vertex, ShaderPreviewProgramKind.Vertex, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }
            if (bindFragment && compiledPass.Fragment.PerDrawBuffers.Length > 0)
            {
                BindStagePerDrawBuffersFromRing(compiledPass.Fragment, ShaderPreviewProgramKind.Pixel, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }
            if (compiledPass.Geometry is { PerDrawBuffers.Length: > 0 } rgs)
            {
                BindStagePerDrawBuffersFromRing(rgs, ShaderPreviewProgramKind.Geometry, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }
            if (compiledPass.Hull is { PerDrawBuffers.Length: > 0 } rhs)
            {
                BindStagePerDrawBuffersFromRing(rhs, ShaderPreviewProgramKind.Hull, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }
            if (compiledPass.Domain is { PerDrawBuffers.Length: > 0 } rds)
            {
                BindStagePerDrawBuffersFromRing(rds, ShaderPreviewProgramKind.Domain, ref ringSliceCursor,
                    ref matrixCache, frameCtx.View, frameCtx.RenderProjection, rebindSlot: rebindSlot, frameCtx, ref drawCtx, material.IsLinear, ref bindState, trackBindState: true, drawSeq);
            }

            _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
            LastFrameDrawCallCount++;
        }

        private void DrawInstancedRealIndirectBatch(
            GpuTextureHandle colorTarget,
            SceneMaterial material,
            CompiledPass instPass,
            in SceneMesh mesh,
            bool isMirrored,
            ref DrawMatrixCache firstMatrixCache,
            ref PassBindState bindState,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            GpuTextureHandle secondaryColorTarget,
            IReadOnlyList<GpuTextureHandle>? additionalColorTargets,
            long drawSeq,
            bool depthOnly,
            bool isBuiltInDepthPrePass,
            ref int ringSliceCursor,
            ref int unitySliceCursor,
            int unityCbByteBase,
            GpuIndirectBufferHandle indirectArgs,
            int argByteOffset)
        {
            var pass = instPass.Operation.Pass;
            bool frontCounterClockwise = !isMirrored;
            bool isDepthPass = depthOnly || isBuiltInDepthPrePass;
            var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: isDepthPass, instPass.Gpu.CanUseSplitDepth20);
            GpuGraphicsPipelineHandle pipeline;
            bool bindFragment;
            if (isBuiltInDepthPrePass)
            {
                pipeline = GetDepthOnlyPipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = false;
            }
            else if (depthOnly)
            {
                (pipeline, bindFragment) = GetHdrpDepthPipeline(instPass, frontCounterClockwise, layout);
            }
            else if (_hdrpSinglePassGBufferActive
                && material.CanUseSinglePassHdrpGBuffer
                && pass.State.ZTest == ShaderPreviewDepth.Equal)
            {
                pipeline = GetSinglePassHdrpGBufferPipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            else
            {
                pipeline = GetOpaquePipeline(pass, instPass.Gpu, frontCounterClockwise, layout);
                bindFragment = true;
            }
            byte stencilRef = pass.State.Stencil?.Reference ?? 0;

            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline || bindState.LastStencilRef != stencilRef)
            {
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: isDepthPass ? default : colorTarget,
                    DepthTarget: _depthTexture,
                    Pipeline: pipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: stencilRef,
                    SecondaryColorTarget: isDepthPass ? default : secondaryColorTarget,
                    AdditionalColorTargets: isDepthPass ? null : additionalColorTargets));
                bindState.HasPipeline = true;
                bindState.LastPipeline = pipeline;
                bindState.LastStencilRef = stencilRef;
            }

            BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);

            int effectiveLmIdx = firstDrawCtx.Lightmap?.Index ?? -1;
            if (!ReferenceEquals(bindState.LastMaterialPass, instPass))
            {
                EnsureMaterialFrameValues(material, frameCtx);
                BindCompiledStageResources(material, instPass, instPass.Vertex, ShaderPreviewProgramKind.Vertex,
                    instPass.Gpu.UnusedVertexParameter, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                    frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, true);
                if (bindFragment)
                {
                    BindCompiledStageResources(material, instPass, instPass.Fragment, ShaderPreviewProgramKind.Pixel,
                        unusedVertexParameter: null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, true);
                }
                if (instPass.Geometry != null)
                {
                    BindCompiledStageResources(material, instPass, instPass.Geometry, ShaderPreviewProgramKind.Geometry,
                        null, frameCtx.View, frameCtx.RenderProjection, frameCtx.Eye,
                        frameCtx.Width, frameCtx.Height, frameCtx.Time, frameCtx.DeltaTime, frameCtx.FrameId, frameCtx, in firstDrawCtx, ref bindState, true);
                }
                bindState.LastMaterialPass = instPass;
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
            }
            else if (instPass.UsesDynamicPerDrawTextures
                && (bindState.LastLightmapIndex != effectiveLmIdx || bindState.LastSpecCubeImage != firstDrawCtx.SpecCube.Image))
            {
                RebindDynamicPerDrawTextures(instPass.Vertex, ShaderPreviewProgramKind.Vertex, frameCtx, in firstDrawCtx);
                if (bindFragment)
                {
                    RebindDynamicPerDrawTextures(instPass.Fragment, ShaderPreviewProgramKind.Pixel, frameCtx, in firstDrawCtx);
                }
                if (instPass.Geometry != null) RebindDynamicPerDrawTextures(instPass.Geometry, ShaderPreviewProgramKind.Geometry, frameCtx, in firstDrawCtx);
                bindState.LastLightmapIndex = effectiveLmIdx;
                bindState.LastSpecCubeImage = firstDrawCtx.SpecCube.Image;
            }

            BindInstancedIndirectStageBuffers(instPass.Vertex, ShaderPreviewProgramKind.Vertex,
                ref ringSliceCursor, ref unitySliceCursor, unityCbByteBase, ref firstMatrixCache,
                frameCtx.View, frameCtx.RenderProjection, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, drawSeq);
            if (bindFragment)
            {
                BindInstancedIndirectStageBuffers(instPass.Fragment, ShaderPreviewProgramKind.Pixel,
                    ref ringSliceCursor, ref unitySliceCursor, unityCbByteBase, ref firstMatrixCache,
                    frameCtx.View, frameCtx.RenderProjection, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, drawSeq);
            }
            if (instPass.Geometry != null)
            {
                BindInstancedIndirectStageBuffers(instPass.Geometry, ShaderPreviewProgramKind.Geometry,
                    ref ringSliceCursor, ref unitySliceCursor, unityCbByteBase, ref firstMatrixCache,
                    frameCtx.View, frameCtx.RenderProjection, frameCtx, ref firstDrawCtx, material.IsLinear, ref bindState, drawSeq);
            }

            _device.DrawIndexedInstancedIndirect(indirectArgs, argByteOffset);
            LastFrameDrawCallCount++;
            LastFrameInstancedDrawCallCount++;
        }

        private void BindInstancedIndirectStageBuffers(
            CompiledStage stage,
            ShaderPreviewProgramKind kind,
            ref int ringSliceCursor,
            ref int unitySliceCursor,
            int unityCbByteBase,
            ref DrawMatrixCache firstCache,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 projection,
            SceneFrameContext frameCtx,
            ref DrawContext firstDrawCtx,
            bool isLinear,
            ref PassBindState bindState,
            long drawSeq)
        {
            var perDraw = stage.PerDrawBuffers;
            for (int i = 0; i < perDraw.Length; i++)
            {
                var cb = perDraw[i];
                if (cb.HasInstancedDynamicArrays || cb.InstanceCountSlot.HasValue)
                {
                    var slice = _cpuUnityCbSlices[unitySliceCursor++];
                    _device.SetConstantBufferRange(kind, cb.Slot, _cullUnityDefaultCbPool, unityCbByteBase + slice.ByteOffset, slice.ByteSize);
                    InvalidateBindStateCbSlot(kind, cb.Slot, ref bindState);
                }
                else if (CanUseCbRingForBuffer(cb))
                {
                    var slice = _chunkSlices[ringSliceCursor++];
                    _device.SetConstantBufferRange(kind, cb.Slot, _cbRingBuffer, slice.ByteOffset, slice.ByteSize);
                    InvalidateBindStateCbSlot(kind, cb.Slot, ref bindState);
                }
                else
                {
                    UpdateSinglePerDrawBufferCore(cb, kind, ref firstCache, view, projection, rebindSlot: _device.BackendKind == ShaderPreviewBackendKind.OpenGL,
                        frameCtx, ref firstDrawCtx, isLinear, ref bindState, trackBindState: true, drawSeq);
                }
            }
        }

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private static void InvalidateBindStateCbSlot(ShaderPreviewProgramKind kind, int slot, ref PassBindState bindState)
        {
            if (kind == ShaderPreviewProgramKind.Vertex && (uint)slot < 16u)
            {
                bindState.LastVsCbIds[slot] = -1;
            }
            else if (kind == ShaderPreviewProgramKind.Pixel && (uint)slot < 16u)
            {
                bindState.LastPsCbIds[slot] = -1;
            }
        }

        private void ResetGpuCullingSceneBuffers()
        {
            InvalidateGpuOcclusionHistory();
            _frameUsePrevHiZ = false;
            _frameDirtyDepthSinceHiZ = false;

            ReleaseBuffer(_cullInstancesBuffer);
            ReleaseBuffer(_cullBatchesBuffer);
            if (_cullIndirectArgsBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_cullIndirectArgsBuffer);
            }
            if (_cullVisibilityStateBuffer.IsValid)
            {
                _device.DestroyComputeBuffer(_cullVisibilityStateBuffer);
            }
            if (_cullVisibleIndicesBuffer.IsValid)
            {
                _device.DestroyComputeBuffer(_cullVisibleIndicesBuffer);
            }
            ReleaseBuffer(_cullFallbackInstancesBuffer);
            ReleaseBuffer(_cullUnitySrcCbBuffer);
            if (_cullUnityCompactedCbUav.IsValid)
            {
                _device.DestroyComputeBuffer(_cullUnityCompactedCbUav);
            }
            ReleaseBuffer(_cullUnityDefaultCbPool);
            ReleaseBuffer(_cullUnityTasksBuffer);
            ReleaseBuffer(_cullUnityArrayTasksBuffer);
            ReleaseBuffer(_vkGpuCullMdiTemplateBuffer);
            if (_vkGpuCullMdiOutBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_vkGpuCullMdiOutBuffer);
            }
            if (_vkGpuCullMdiCountsBuffer.IsValid)
            {
                _device.DestroyComputeBuffer(_vkGpuCullMdiCountsBuffer);
            }

            _vkGpuCullMdiTemplateBuffer = default;
            _vkGpuCullMdiTemplateCapacity = 0;
            _vkGpuCullMdiOutBuffer = default;
            _vkGpuCullMdiOutCapacity = 0;
            _vkGpuCullMdiCountsBuffer = default;
            _vkGpuCullMdiCountsCapacity = 0;
            _cpuGpuCullMdiTemplates = Array.Empty<uint>();

            _cullInstancesBuffer = default;
            _cullInstancesCapacity = 0;
            _cullBatchesBuffer = default;
            _cullBatchesCapacity = 0;
            _cullIndirectArgsBuffer = default;
            _cullIndirectBatchCapacity = 0;
            _cullVisibilityStateBuffer = default;
            _cullVisibilityCapacity = 0;
            _cullVisibleIndicesBuffer = default;
            _cullVisibleIndicesCapacity = 0;
            _cullFallbackInstancesBuffer = default;
            _cullFallbackInstancesCapacity = 0;
            _cullUnitySrcCbBuffer = default;
            _cullUnityCompactedCbUav = default;
            _cullUnityDefaultCbPool = default;
            _cullUnityCbPoolByteCapacity = 0;
            _cullUnityTasksBuffer = default;
            _cullUnityTasksCapacity = 0;
            _cullUnityArrayTasksBuffer = default;
            _cullUnityArrayTasksCapacity = 0;

            _cpuCullInstances = Array.Empty<GpuCullInstanceInput>();
            _cpuCullBatches = Array.Empty<GpuCullBatchDesc>();
            _cpuIndirectInitArgs = Array.Empty<uint>();
            _cpuFallbackInstances = Array.Empty<FallbackInstanceData>();
            _cpuUnitySrcCbBytes = Array.Empty<byte>();
            _cpuUnityTasks = Array.Empty<UnityCbCompactTask>();
            _cpuUnityArrayTasks = Array.Empty<UnityCbArrayTask>();
            _cpuBatchRecords = Array.Empty<GpuCullBatchRecord>();
            _cpuUnityCbSlices = Array.Empty<UnityCbSliceRecord>();

            ResetVulkanMdiSceneBuffers();
        }

        private void DisposeGpuCullingResources()
        {
            ReleaseBuffer(_hiZBuildCb);
            ReleaseBuffer(_gpuCullCb);
            ReleaseBuffer(_unityCbCompactCb);
            ReleaseTexture(_prevHiZTexture);
            ReleaseTexture(_currHiZTexture);
            ReleaseBuffer(_cullInstancesBuffer);
            ReleaseBuffer(_cullBatchesBuffer);
            if (_cullIndirectArgsBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_cullIndirectArgsBuffer);
            }
            if (_cullVisibilityStateBuffer.IsValid)
            {
                _device.DestroyComputeBuffer(_cullVisibilityStateBuffer);
            }
            if (_cullVisibleIndicesBuffer.IsValid)
            {
                _device.DestroyComputeBuffer(_cullVisibleIndicesBuffer);
            }
            ReleaseBuffer(_cullFallbackInstancesBuffer);
            ReleaseBuffer(_cullUnitySrcCbBuffer);
            if (_cullUnityCompactedCbUav.IsValid)
            {
                _device.DestroyComputeBuffer(_cullUnityCompactedCbUav);
            }
            ReleaseBuffer(_cullUnityDefaultCbPool);
            ReleaseBuffer(_cullUnityTasksBuffer);
            ReleaseBuffer(_cullUnityArrayTasksBuffer);
            ReleaseBuffer(_vkGpuCullMdiTemplateBuffer);
            if (_vkGpuCullMdiOutBuffer.IsValid)
            {
                _device.DestroyIndirectArgumentsBuffer(_vkGpuCullMdiOutBuffer);
            }
            if (_vkGpuCullMdiCountsBuffer.IsValid)
            {
                _device.DestroyComputeBuffer(_vkGpuCullMdiCountsBuffer);
            }
            DisposeVulkanMdiResources();

            _hiZBuildPipeline = default;
            _frustumHiZCullPipeline = default;
            _compactUnityCbPipeline = default;
            _vkCompactMdiPipeline = default;
            _vkGpuCullMdiTemplateBuffer = default;
            _vkGpuCullMdiTemplateCapacity = 0;
            _vkGpuCullMdiOutBuffer = default;
            _vkGpuCullMdiOutCapacity = 0;
            _vkGpuCullMdiCountsBuffer = default;
            _vkGpuCullMdiCountsCapacity = 0;
            _cpuGpuCullMdiTemplates = Array.Empty<uint>();
            _hiZBuildCb = default;
            _gpuCullCb = default;
            _unityCbCompactCb = default;
            _gpuCullPipelinesInitialized = false;
            _prevHiZTexture = default;
            _currHiZTexture = default;
            _hiZFullWidth = 0;
            _hiZFullHeight = 0;
            _hiZMip0Width = 0;
            _hiZMip0Height = 0;
            _hiZMipCount = 0;
            _prevHiZValid = false;
            _prevHiZRenderSeq = -1;
            _frameUsePrevHiZ = false;
            _frameDirtyDepthSinceHiZ = false;

            _cullInstancesBuffer = default;
            _cullInstancesCapacity = 0;
            _cullBatchesBuffer = default;
            _cullBatchesCapacity = 0;
            _cullIndirectArgsBuffer = default;
            _cullIndirectBatchCapacity = 0;
            _cullVisibilityStateBuffer = default;
            _cullVisibilityCapacity = 0;
            _cullVisibleIndicesBuffer = default;
            _cullVisibleIndicesCapacity = 0;
            _cullFallbackInstancesBuffer = default;
            _cullFallbackInstancesCapacity = 0;
            _cullUnitySrcCbBuffer = default;
            _cullUnityCompactedCbUav = default;
            _cullUnityDefaultCbPool = default;
            _cullUnityCbPoolByteCapacity = 0;
            _cullUnityTasksBuffer = default;
            _cullUnityTasksCapacity = 0;
            _cullUnityArrayTasksBuffer = default;
            _cullUnityArrayTasksCapacity = 0;

            _cpuCullInstances = Array.Empty<GpuCullInstanceInput>();
            _cpuCullBatches = Array.Empty<GpuCullBatchDesc>();
            _cpuIndirectInitArgs = Array.Empty<uint>();
            _cpuFallbackInstances = Array.Empty<FallbackInstanceData>();
            _cpuUnitySrcCbBytes = Array.Empty<byte>();
            _cpuUnityTasks = Array.Empty<UnityCbCompactTask>();
            _cpuUnityArrayTasks = Array.Empty<UnityCbArrayTask>();
            _cpuBatchRecords = Array.Empty<GpuCullBatchRecord>();
            _cpuUnityCbSlices = Array.Empty<UnityCbSliceRecord>();
        }
    }
}
