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

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private const int GpuCullInitialBatchCapacity = 256;
        private const int GpuCullInitialInstanceCapacity = 1024;
        private const int GpuCullInitialUnityCbPoolBytes = 256 * 1024;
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
            public bool MdiExtended;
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
        private GpuTextureHandle _scratchHiZTexture;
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
        private long _prevHiZUnifiedCacheVersion = -1;
        private long _prevHiZTransformUpdateSeq = -1;
        private bool _prevHiZHasAnimatedOpaque;
        private float _prevHiZTime;
        private int _prevHiZWidth;
        private int _prevHiZHeight;
        private int _prevHiZViewportX;
        private int _prevHiZViewportY;
        private int _prevHiZViewportW;
        private int _prevHiZViewportH;
        private (ulong H1, ulong H2, int PassCount, int TotalDraws) _prevHiZFrameProducerSig;
        private (ulong H1, ulong H2, int PassCount, int TotalDraws) _currHiZFrameProducerSig;
        private bool _prevHiZFrameProducerSigSet;
        private bool _frameProducerSigSet;
        private bool _frameExactPrevHiZMatch;
        private bool _frameHiZSnapshotTaken;
        private bool _currHiZHasAnimatedUnseparatedOpaque;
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
            && _device.BackendKind is ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Direct3D12 or ShaderPreviewBackendKind.Vulkan;

        internal void InvalidateGpuOcclusionHistory()
        {
            _prevHiZValid = false;
            _prevHiZRenderSeq = -1;
            _prevHiZUnifiedCacheVersion = -1;
            _prevHiZTransformUpdateSeq = -1;
            _prevHiZHasAnimatedOpaque = false;
            _prevHiZFrameProducerSig = default;
            _currHiZFrameProducerSig = default;
            _prevHiZFrameProducerSigSet = false;
            _frameProducerSigSet = false;
            _frameExactPrevHiZMatch = false;
            _frameHiZSnapshotTaken = false;
            _currHiZHasAnimatedUnseparatedOpaque = false;
        }

        private void BeginGpuOcclusionFrame(SceneFrameContext frameCtx)
        {
            EnsureGpuCullingResources(frameCtx.Width, frameCtx.Height);
            _frameDirtyDepthSinceHiZ = false;
            _frameHiZSnapshotTaken = false;
            _frameProducerSigSet = false;
            _frameExactPrevHiZMatch = false;
            _currHiZFrameProducerSig = default;
            _currHiZHasAnimatedUnseparatedOpaque = _unifiedCacheHasAnimatedOpaque;

            bool currReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            bool currOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            var rawForward = new NumericsVector3(-frameCtx.View.M13, -frameCtx.View.M23, -frameCtx.View.M33);
            var currForward = rawForward.LengthSquared() > 1e-8f
                ? NumericsVector3.Normalize(rawForward)
                : -NumericsVector3.UnitZ;

            if (_prevHiZValid)
            {
                bool consecutive = _prevHiZRenderSeq == _renderCallSeq - 1;
                float tolM11 = currOrtho
                    ? MathF.Max(1e-4f, MathF.Abs(_prevHiZProjection.M11) * 0.35f)
                    : MathF.Max(0.15f, MathF.Abs(_prevHiZProjection.M11) * 0.35f);
                float tolM22 = currOrtho
                    ? MathF.Max(1e-4f, MathF.Abs(_prevHiZProjection.M22) * 0.35f)
                    : MathF.Max(0.15f, MathF.Abs(_prevHiZProjection.M22) * 0.35f);
                bool projCompatible = _prevHiZReversedZ == currReversedZ
                    && _prevHiZOrtho == currOrtho
                    && MathF.Abs(_prevHiZProjection.M11 - frameCtx.RenderProjection.M11) <= tolM11
                    && MathF.Abs(_prevHiZProjection.M22 - frameCtx.RenderProjection.M22) <= tolM22;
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

        private void SetFrameHiZProducerSignature(
            SceneFrameContext frameCtx,
            (ulong H1, ulong H2, int PassCount, int TotalDraws) producerSig,
            int vpX,
            int vpY,
            int vpW,
            int vpH,
            bool hasAnimatedUnseparatedOpaque)
        {
            _currHiZFrameProducerSig = producerSig;
            _currHiZHasAnimatedUnseparatedOpaque = hasAnimatedUnseparatedOpaque;
            _frameProducerSigSet = true;

            bool currReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            bool currOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            bool timeMatches = !(hasAnimatedUnseparatedOpaque || _prevHiZHasAnimatedOpaque)
                || _prevHiZTime == frameCtx.Time;
            _frameExactPrevHiZMatch = _frameUsePrevHiZ
                && _prevHiZFrameProducerSigSet
                && _prevHiZReversedZ == currReversedZ
                && _prevHiZOrtho == currOrtho
                && _prevHiZViewProj == frameCtx.ViewProj
                && _prevHiZProjection == frameCtx.RenderProjection
                && _prevHiZEye == frameCtx.Eye
                && _prevHiZWidth == frameCtx.Width
                && _prevHiZHeight == frameCtx.Height
                && _prevHiZViewportX == vpX
                && _prevHiZViewportY == vpY
                && _prevHiZViewportW == vpW
                && _prevHiZViewportH == vpH
                && _prevHiZUnifiedCacheVersion == _unifiedCacheVersion
                && _prevHiZTransformUpdateSeq == _unifiedTransformUpdateSeq
                && _prevHiZFrameProducerSig == producerSig
                && timeMatches;
        }

        private void CaptureStaticOnlyHiZSnapshot(SceneFrameContext frameCtx)
        {
            if (_frameHiZSnapshotTaken)
            {
                return;
            }
            bool currReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            BuildHiZPyramid(_depthTexture, _currHiZTexture, frameCtx.Width, frameCtx.Height, currReversedZ);
            _frameHiZSnapshotTaken = true;
        }

        private static (ulong H1, ulong H2, int PassCount, int TotalDraws) CombineProducerPassSignature(
            (ulong H1, ulong H2, int PassCount, int TotalDraws) acc,
            (ulong H1, ulong H2, int Count) passSig)
        {
            const ulong fnvPrime = 1099511628211UL;
            ulong h1 = acc.PassCount == 0 ? 14695981039346656037UL : acc.H1;
            ulong h2 = acc.PassCount == 0 ? 0x517CC1B727220A95UL : acc.H2;

            static void Mix(ref ulong a, ref ulong b, ulong v)
            {
                a = (a ^ v) * fnvPrime;
                b ^= v + 0x9E3779B97F4A7C15UL + (b << 6) + (b >> 2);
                b *= 0xBF58476D1CE4E5B9UL;
                b ^= b >> 31;
            }

            Mix(ref h1, ref h2, (uint)acc.PassCount);
            Mix(ref h1, ref h2, (uint)passSig.Count);
            Mix(ref h1, ref h2, passSig.H1);
            Mix(ref h1, ref h2, passSig.H2);
            return (h1, h2, acc.PassCount + 1, acc.TotalDraws + passSig.Count);
        }

        private void EndGpuOcclusionOpaquePasses(SceneFrameContext frameCtx)
        {
            bool currReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            if (!_frameHiZSnapshotTaken && (_frameDirtyDepthSinceHiZ || !LastGpuHiZBuildActive))
            {
                BuildHiZPyramid(_depthTexture, _currHiZTexture, frameCtx.Width, frameCtx.Height, currReversedZ);
            }

            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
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
            _prevHiZUnifiedCacheVersion = _unifiedCacheVersion;
            _prevHiZTransformUpdateSeq = _unifiedTransformUpdateSeq;
            _prevHiZHasAnimatedOpaque = _currHiZHasAnimatedUnseparatedOpaque;
            _prevHiZTime = frameCtx.Time;
            _prevHiZWidth = frameCtx.Width;
            _prevHiZHeight = frameCtx.Height;
            _prevHiZViewportX = vpX;
            _prevHiZViewportY = vpY;
            _prevHiZViewportW = vpW;
            _prevHiZViewportH = vpH;
            _prevHiZFrameProducerSig = _frameProducerSigSet ? _currHiZFrameProducerSig : default;
            _prevHiZFrameProducerSigSet = _frameProducerSigSet;
            _prevHiZRenderSeq = _renderCallSeq;
            _prevHiZValid = true;
            _frameHiZSnapshotTaken = false;
            _frameProducerSigSet = false;
            _frameExactPrevHiZMatch = false;
        }

        private static (ulong H1, ulong H2, int Count) ComputeOpaqueDrawsSignature(ReadOnlySpan<Scene3DShaderDraw> span)
        {
            const ulong fnvOffset = 14695981039346656037UL;
            const ulong fnvPrime = 1099511628211UL;
            ulong h1 = fnvOffset;
            ulong h2 = 0x9E3779B97F4A7C15UL ^ (ulong)span.Length;

            static void MixU64(ref ulong a, ref ulong b, ulong value)
            {
                a = (a ^ value) * fnvPrime;
                b ^= value + 0x9E3779B97F4A7C15UL + (b << 6) + (b >> 2);
                b *= 0xBF58476D1CE4E5B9UL;
                b ^= b >> 31;
            }

            static ulong Pack2U32(uint lo, uint hi) => lo | ((ulong)hi << 32);

            for (int i = 0; i < span.Length; i++)
            {
                ref readonly var d = ref span[i];
                MixU64(ref h1, ref h2, Pack2U32((uint)d.ItemIndex, (uint)d.MaterialKey));
                uint flags = (d.IsFallbackPbr ? 1u : 0u)
                    | (d.ShadowPassOnly ? 2u : 0u)
                    | (d.StaticShadowCaster ? 4u : 0u)
                    | ((uint)d.CastShadows << 8)
                    | ((uint)d.ReceiveShadows << 16);
                MixU64(ref h1, ref h2, Pack2U32((uint)d.MeshKey, flags));
                MixU64(ref h1, ref h2, Pack2U32((uint)d.Layer, d.RenderingLayerMask));

                var m = d.WorldUnity;
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(m.M11), BitConverter.SingleToUInt32Bits(m.M12)));
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(m.M13), BitConverter.SingleToUInt32Bits(m.M14)));
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(m.M21), BitConverter.SingleToUInt32Bits(m.M22)));
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(m.M23), BitConverter.SingleToUInt32Bits(m.M24)));
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(m.M31), BitConverter.SingleToUInt32Bits(m.M32)));
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(m.M33), BitConverter.SingleToUInt32Bits(m.M34)));
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(m.M41), BitConverter.SingleToUInt32Bits(m.M42)));
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(m.M43), BitConverter.SingleToUInt32Bits(m.M44)));

                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(d.WorldCenterUnity.X), BitConverter.SingleToUInt32Bits(d.WorldCenterUnity.Y)));
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(d.WorldCenterUnity.Z), BitConverter.SingleToUInt32Bits(d.WorldBoundsExtentUnity.X)));
                MixU64(ref h1, ref h2, Pack2U32(BitConverter.SingleToUInt32Bits(d.WorldBoundsExtentUnity.Y), BitConverter.SingleToUInt32Bits(d.WorldBoundsExtentUnity.Z)));
            }

            return (h1, h2, span.Length);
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

            int rangeStart = 0;
            var span = CollectionsMarshal.AsSpan(list);
            if (range.HasValue)
            {
                int rangeLength;
                (rangeStart, rangeLength) = range.Value.GetOffsetAndLength(list.Count);
                span = span.Slice(rangeStart, rangeLength);
            }
            int totalCount = span.Length;
            int cursor = 0;
            bool allowInstancing = UsesInstancedDrawing;
            bool hasFallbackDraws = !_unifiedCacheValid || _unifiedCacheAnyFallbackDraw;
            bool useVulkanMdi = hasFallbackDraws && UsesFallbackMdi && !depthOnly && !isBuiltInDepthPrePass;
            bool useVulkanBindless = useVulkanMdi && UsesBindlessMdi;
            bool useD3D12FallbackMdi = useVulkanMdi && UsesD3D12RootConstantMdi;
            int mdiCmdUIntStride = FallbackMdiCmdUIntStride;
            int staticCullListKind = 0;
            if (!depthOnly && !isBuiltInDepthPrePass && rangeStart == 0)
            {
                if (ReferenceEquals(list, _opaqueLinearScratch)) staticCullListKind = 1;
                else if (ReferenceEquals(list, _opaqueLinearRegularScratch)) staticCullListKind = 2;
                else if (ReferenceEquals(list, _opaqueLinearStaticRegularScratch)) staticCullListKind = 3;
            }
            bool hasHdrpDynamicProbes = frameCtx.HasHdrpLitDraws && _reflectionProbes.Count > 0;
            bool useStaticCullMdiCache = useVulkanMdi && staticCullListKind != 0 && !hasHdrpDynamicProbes;
            bool bindlessSeeded = false;
            int fbObjAlignedBytes = AlignCbRingSize(Unsafe.SizeOf<FallbackObjectCb>());
            int fbBatchAlignedBytes = AlignCbRingSize(FallbackIndirectBatchCb.SizeInBytes);
            bool hasBuiltInAddLights = frameCtx.ActiveAdditionalLights.Count > 0;
            bool exactPrevHiZMatch = !depthOnly && !isBuiltInDepthPrePass && _frameProducerSigSet && _frameExactPrevHiZMatch;
            bool hasPass1Rescue = !useCurrentDepthHiZSinglePass && _frameUsePrevHiZ && !exactPrevHiZMatch;
            bool useComputeCbRing = _device.Capabilities.SupportsConstantBufferRange;
            bool useMdiPushConstants = _device.Capabilities.SupportsPushConstants;
            int dispatchPassCount = hasPass1Rescue ? 2 : 1;
            int cullCbAligned = useComputeCbRing ? AlignCbRingSize(Unsafe.SizeOf<GpuCullConstants>()) : 0;
            int compactCbAligned = useComputeCbRing ? AlignCbRingSize(Unsafe.SizeOf<UnityCbCompactConstants>()) : 0;
            int mdiCbAligned = useComputeCbRing && !useMdiPushConstants ? AlignCbRingSize(Unsafe.SizeOf<CompactMdiConstants>()) : 0;
            int hiZCbAligned = useComputeCbRing ? AlignCbRingSize(Unsafe.SizeOf<HiZBuildCb>()) : 0;
            int baseComputeBytes = useComputeCbRing
                ? checked(dispatchPassCount * cullCbAligned + (hasPass1Rescue && _hiZMipCount > 0 ? _hiZMipCount * hiZCbAligned : 0))
                : 0;
            int chunkIndex = 0;
            StaticVulkanMdiCacheKey staticCullKey = default;
            bool staticCullMdiHit = false;
            int nextStaticCullRun = 0;
            if (useStaticCullMdiCache && totalCount > 0)
            {
                staticCullKey = BuildStaticVulkanMdiCacheKey(frameCtx, totalCount, useVulkanBindless, allowInstancing, staticCullListKind);
                if (_vkStaticCullMdiValid && _vkStaticCullMdiKey == staticCullKey)
                {
                    staticCullMdiHit = TrySyncPersistentMdiSceneBuffers(span, frameCtx, isCullCache: true);
                }
            }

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
                int chunkMdiExtDrawCount = 0;
                int chunkMdiGroupCount = 0;
                int chunkMdiOutCmds = 0;
                int cachedComputeRingBytes = useComputeCbRing
                    ? checked(baseComputeBytes + _persistentCullMdiGroupCount * dispatchPassCount * mdiCbAligned)
                    : 0;
                bool useStaticCullFastPath = staticCullMdiHit
                    && _vkStaticCullInstancesValid
                    && _vkStaticCullInstancesBuffer.IsValid
                    && _vkStaticCullBatchesBuffer.IsValid
                    && chunkIndex == 0
                    && cursor == 0
                    && _persistentCullInstanceCount == totalCount
                    && _persistentCullBatchCount == _vkStaticCullBatchRecords.Count
                    && _persistentCullBatchCount > 0
                    && (long)_persistentCullRingNeededBytes + cachedComputeRingBytes <= _cbRingCapacity;

                if (useStaticCullFastPath)
                {
                    batchCount = _persistentCullBatchCount;
                    instanceCount = _persistentCullInstanceCount;
                    chunkMdiGroupCount = _persistentCullMdiGroupCount;
                    chunkMdiOutCmds = _persistentCullMdiOutCmds;
                    ringNeededBytes = _persistentCullRingNeededBytes;
                    EnsureArrayCapacity(ref _cpuBatchRecords, batchCount, GpuCullInitialBatchCapacity);
                    for (int b = 0; b < batchCount; b++)
                    {
                        var cachedRec = _vkStaticCullBatchRecords[b];
                        if (cachedRec.Kind == GpuCullBatchKind.VulkanFallbackMdiGroup && cachedRec.MdiBindless && !bindlessSeeded)
                        {
                            SeedVulkanBindlessDefaultTextures();
                            bindlessSeeded = true;
                        }
                        _cpuBatchRecords[b] = cachedRec;
                    }
                    nextStaticCullRun = _vkStaticCullMdiRuns.Count;
                    cursor = totalCount;
                }
                else
                // Collect all batches fitting inside the CB ring buffer without a fixed per-chunk draw ceiling.
                while (cursor < totalCount)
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
                            if (material.Passes.Length == 0
                                || !material.Passes[0].Operation.Pass.State.ZWrite
                                || material.IsDepthPrepassAlphaTested)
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
                    bool mdiExtendedGroup = false;
                    bool usedStaticCullRun = false;
                    int mdiInstStart = instanceCount;
                    int mdiOutBase = chunkMdiOutCmds;
                    int mdiCounterSlot = chunkMdiGroupCount;

                    if (item.IsFallbackPbr)
                    {
                        if (useVulkanBindless && !bindlessSeeded)
                        {
                            SeedVulkanBindlessDefaultTextures();
                            bindlessSeeded = true;
                        }
                        bool formedVulkanMdi = false;
                        if (staticCullMdiHit
                            && nextStaticCullRun < _vkStaticCullMdiRuns.Count
                            && _vkStaticCullMdiRuns[nextStaticCullRun].FirstItemIndex == cursor)
                        {
                            var cachedRun = _vkStaticCullMdiRuns[nextStaticCullRun++];
                            runCount = cachedRun.BatchCount;
                            formedVulkanMdi = true;
                            usedStaticCullRun = true;
                            mdiBindlessGroup = cachedRun.IsBindless;
                            mdiExtendedGroup = cachedRun.IsExtended;
                            isMirrored = cachedRun.IsMirrored;
                            drawCtx = cachedRun.DrawCtx;
                        }
                        else if (useVulkanMdi)
                        {
                            var firstFbMat = GetFallbackMaterialByKey(item.MaterialKey);
                            if (CanUseFallbackMdiForMaterial(frameCtx, firstFbMat))
                            {
                            var firstLayout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                            var firstSpecImg = drawCtx.SpecCube.Image.IsValid ? drawCtx.SpecCube.Image : frameCtx.DefaultSpecCube.Image;
                            int firstLmIdx = drawCtx.Lightmap?.Index ?? -1;
                            uint deviceMaxMdi = _device.Capabilities.MaxMultiDrawIndirectCount;
                            int maxMdi = deviceMaxMdi > 0u ? (int)Math.Min(deviceMaxMdi, (uint)int.MaxValue) : totalCount;
                            bool firstIsExtended = RequiresExtendedFallbackBinding(firstFbMat);
                            int savedMdiDraws = firstIsExtended ? chunkMdiExtDrawCount : chunkMdiDrawCount;

                            bool builtFirst;
                            if (firstIsExtended)
                            {
                                builtFirst = TryBuildFallbackMdiExtendedDrawData(in item, firstFbMat, frameCtx, in drawCtx, isMirrored, useVulkanBindless, out var firstExtData);
                                if (builtFirst)
                                {
                                    EnsureArrayCapacity(ref _cpuFallbackMdiExtendedDraws, chunkMdiExtDrawCount + 1, 128);
                                    _cpuFallbackMdiExtendedDraws[chunkMdiExtDrawCount] = firstExtData;
                                }
                            }
                            else
                            {
                                builtFirst = TryBuildFallbackMdiDrawData(in item, firstFbMat, frameCtx, in drawCtx, isMirrored, useVulkanBindless, out var firstMdiData);
                                if (builtFirst)
                                {
                                    EnsureArrayCapacity(ref _cpuFallbackMdiDraws, chunkMdiDrawCount + 1, 256);
                                    _cpuFallbackMdiDraws[chunkMdiDrawCount] = firstMdiData;
                                }
                            }
                            if (builtFirst)
                            {
                                EnsureArrayCapacity(ref _cpuGpuCullMdiTemplates, (instanceCount + 1) * mdiCmdUIntStride, GpuCullInitialInstanceCapacity * mdiCmdUIntStride);
                                int tw0 = instanceCount * mdiCmdUIntStride;
                                uint firstDrawSlot = checked((uint)(firstIsExtended ? chunkMdiExtDrawCount : chunkMdiDrawCount));
                                if (useD3D12FallbackMdi)
                                {
                                    _cpuGpuCullMdiTemplates[tw0] = firstDrawSlot;
                                    _cpuGpuCullMdiTemplates[tw0 + 1] = checked((uint)mesh.Count);
                                    _cpuGpuCullMdiTemplates[tw0 + 2] = 1u;
                                    _cpuGpuCullMdiTemplates[tw0 + 3] = checked((uint)mesh.StartIndex);
                                    _cpuGpuCullMdiTemplates[tw0 + 4] = 0u;
                                    _cpuGpuCullMdiTemplates[tw0 + 5] = 0u;
                                }
                                else
                                {
                                    _cpuGpuCullMdiTemplates[tw0] = checked((uint)mesh.Count);
                                    _cpuGpuCullMdiTemplates[tw0 + 1] = 1u;
                                    _cpuGpuCullMdiTemplates[tw0 + 2] = checked((uint)mesh.StartIndex);
                                    _cpuGpuCullMdiTemplates[tw0 + 3] = 0u;
                                    _cpuGpuCullMdiTemplates[tw0 + 4] = firstDrawSlot;
                                }
                                if (firstIsExtended) chunkMdiExtDrawCount++;
                                else chunkMdiDrawCount++;

                                while (cursor + runCount < totalCount && runCount < maxMdi)
                                {
                                    ref readonly var cand = ref span[cursor + runCount];
                                    if (!CanMergeFallbackMdiDraw(in item, firstFbMat, firstIsExtended, in mesh, firstLayout, firstSpecImg, in drawCtx, firstLmIdx, isMirrored,
                                        in cand, frameCtx, useVulkanBindless, out var candMat, out var candDrawCtx))
                                    {
                                        break;
                                    }
                                    int currentDrawSlot;
                                    if (firstIsExtended)
                                    {
                                        if (!TryBuildFallbackMdiExtendedDrawData(in cand, candMat, frameCtx, in candDrawCtx, isMirrored, useVulkanBindless, out var candExtData))
                                        {
                                            break;
                                        }
                                        EnsureArrayCapacity(ref _cpuFallbackMdiExtendedDraws, chunkMdiExtDrawCount + 1, 128);
                                        _cpuFallbackMdiExtendedDraws[chunkMdiExtDrawCount] = candExtData;
                                        currentDrawSlot = chunkMdiExtDrawCount;
                                    }
                                    else
                                    {
                                        if (!TryBuildFallbackMdiDrawData(in cand, candMat, frameCtx, in candDrawCtx, isMirrored, useVulkanBindless, out var candMdiData))
                                        {
                                            break;
                                        }
                                        EnsureArrayCapacity(ref _cpuFallbackMdiDraws, chunkMdiDrawCount + 1, 256);
                                        _cpuFallbackMdiDraws[chunkMdiDrawCount] = candMdiData;
                                        currentDrawSlot = chunkMdiDrawCount;
                                    }
                                    ref readonly var candMesh = ref GetMeshByKey(cand.MeshKey);
                                    EnsureArrayCapacity(ref _cpuGpuCullMdiTemplates, (instanceCount + runCount + 1) * mdiCmdUIntStride, GpuCullInitialInstanceCapacity * mdiCmdUIntStride);
                                    int tw = (instanceCount + runCount) * mdiCmdUIntStride;
                                    if (useD3D12FallbackMdi)
                                    {
                                        _cpuGpuCullMdiTemplates[tw] = checked((uint)currentDrawSlot);
                                        _cpuGpuCullMdiTemplates[tw + 1] = checked((uint)candMesh.Count);
                                        _cpuGpuCullMdiTemplates[tw + 2] = 1u;
                                        _cpuGpuCullMdiTemplates[tw + 3] = checked((uint)candMesh.StartIndex);
                                        _cpuGpuCullMdiTemplates[tw + 4] = 0u;
                                        _cpuGpuCullMdiTemplates[tw + 5] = 0u;
                                    }
                                    else
                                    {
                                        _cpuGpuCullMdiTemplates[tw] = checked((uint)candMesh.Count);
                                        _cpuGpuCullMdiTemplates[tw + 1] = 1u;
                                        _cpuGpuCullMdiTemplates[tw + 2] = checked((uint)candMesh.StartIndex);
                                        _cpuGpuCullMdiTemplates[tw + 3] = 0u;
                                        _cpuGpuCullMdiTemplates[tw + 4] = checked((uint)currentDrawSlot);
                                    }
                                    if (firstIsExtended) chunkMdiExtDrawCount++;
                                    else chunkMdiDrawCount++;
                                    runCount++;
                                }

                                if (runCount >= 2)
                                {
                                    formedVulkanMdi = true;
                                    mdiBindlessGroup = useVulkanBindless;
                                    mdiExtendedGroup = firstIsExtended;
                                }
                                else
                                {
                                    if (firstIsExtended) chunkMdiExtDrawCount = savedMdiDraws;
                                    else chunkMdiDrawCount = savedMdiDraws;
                                    runCount = 1;
                                }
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

                    int curComputeBytes = 0;
                    int candComputeBytes = 0;
                    if (useComputeCbRing)
                    {
                        bool curHasUnityCompact = unityTaskCount > 0 && unityCbByteCursor > 0;
                        curComputeBytes = checked(baseComputeBytes
                            + (curHasUnityCompact ? dispatchPassCount * compactCbAligned : 0)
                            + chunkMdiGroupCount * dispatchPassCount * mdiCbAligned);
                        if (!curHasUnityCompact && kind == GpuCullBatchKind.RealInstanced)
                        {
                            candComputeBytes = checked(candComputeBytes + dispatchPassCount * compactCbAligned);
                        }
                        if (kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                        {
                            candComputeBytes = checked(candComputeBytes + dispatchPassCount * mdiCbAligned);
                        }
                    }

                    if (batchCount > 0
                        && (long)ringNeededBytes + itemRingBytes + curComputeBytes + candComputeBytes > _cbRingCapacity)
                    {
                        if (kind == GpuCullBatchKind.VulkanFallbackMdiGroup)
                        {
                            if (usedStaticCullRun)
                            {
                                nextStaticCullRun--;
                            }
                            else if (mdiExtendedGroup)
                            {
                                chunkMdiExtDrawCount -= runCount;
                            }
                            else
                            {
                                chunkMdiDrawCount -= runCount;
                            }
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
                            PackFallbackInstancesSimd(
                                span.Slice(cursor, runCount),
                                drawCtx.Lightmap != null,
                                _cpuFallbackInstances.AsSpan(fallbackInstanceCount, runCount));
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
                            ref readonly var dMesh = ref GetMeshByKey(d.MeshKey);
                            uint instFlags = ResolveGpuCullInstanceFlags(in d, material, in dMesh, depthOnly || isBuiltInDepthPrePass);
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
                        MdiExtended = mdiExtendedGroup,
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

                int rescueBaseUInt = batchCount * 5;
                bool pass0UseHiZ = useCurrentDepthHiZSinglePass || _frameUsePrevHiZ;
                var pass0HiZTex = useCurrentDepthHiZSinglePass ? _currHiZTexture : _prevHiZTexture;
                var pass0HiZVp = useCurrentDepthHiZSinglePass ? frameCtx.ViewProj : _prevHiZViewProj;
                bool currReversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
                bool hasUnityCompact = unityTaskCount > 0 && unityCbByteCursor > 0;
                int pass0MdiBytes = chunkMdiGroupCount > 0 ? checked(chunkMdiGroupCount * mdiCbAligned) : 0;
                int pass1HiZBytes = hasPass1Rescue && _hiZMipCount > 0 ? checked(_hiZMipCount * hiZCbAligned) : 0;
                int pass0CullBytes = cullCbAligned + (hasUnityCompact ? compactCbAligned : 0);
                int computeRingBytes = useComputeCbRing
                    ? checked(dispatchPassCount * (pass0CullBytes + pass0MdiBytes) + pass1HiZBytes)
                    : 0;
                int totalRingBytes = checked(ringNeededBytes + computeRingBytes);

                CbRingSlice pass0CullSlice = default;
                CbRingSlice pass0CompactSlice = default;
                CbRingSlice pass0MdiSlice = default;
                CbRingSlice pass1HiZSlice = default;
                CbRingSlice pass1CullSlice = default;
                CbRingSlice pass1CompactSlice = default;
                CbRingSlice pass1MdiSlice = default;

                // Pack all per-draw CB slices and compute CB slices for this chunk in ONE Map/Unmap
                // so later compute dispatches can never discard live draw slices in the ring buffer.
                _chunkSliceCount = 0;
                if (totalRingBytes > 0)
                {
                    nint mappedBase = BeginCbRingChunkMap(totalRingBytes, out int startOffset);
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

                        if (useComputeCbRing)
                        {
                            var pass0CullCb = BuildGpuCullConstants(frameCtx, instanceCount, passMode: 0, pass0UseHiZ, in pass0HiZVp, indirectArgBaseUInt: 0u);
                            pass0CullSlice = PackStructToRing(mappedBase, ref writeOffset, in pass0CullCb);
                            if (hasUnityCompact)
                            {
                                var pass0CompactCb = new UnityCbCompactConstants
                                {
                                    TaskCount = checked((uint)unityTaskCount),
                                    IndirectArgBaseUInt = 0u
                                };
                                pass0CompactSlice = PackStructToRing(mappedBase, ref writeOffset, in pass0CompactCb);
                            }
                            if (chunkMdiGroupCount > 0 && !useMdiPushConstants)
                            {
                                pass0MdiSlice = PackVulkanMdiCompactCbsToRing(
                                    mappedBase,
                                    ref writeOffset,
                                    batchCount,
                                    expectedVisState: 1u,
                                    outCmdBaseOffset: 0,
                                    counterBaseWord: 0,
                                    compactWithCount: UsesIndirectCount);
                            }
                            if (hasPass1Rescue)
                            {
                                if (_hiZMipCount > 0)
                                {
                                    pass1HiZSlice = PackHiZBuildCbsToRing(
                                        mappedBase,
                                        ref writeOffset,
                                        frameCtx.Width,
                                        frameCtx.Height,
                                        currReversedZ);
                                }
                                var pass1CullCb = BuildGpuCullConstants(
                                    frameCtx,
                                    instanceCount,
                                    passMode: 1,
                                    useHiZ: true,
                                    in frameCtx.ViewProj,
                                    checked((uint)rescueBaseUInt));
                                pass1CullSlice = PackStructToRing(mappedBase, ref writeOffset, in pass1CullCb);
                                if (hasUnityCompact)
                                {
                                    var pass1CompactCb = new UnityCbCompactConstants
                                    {
                                        TaskCount = checked((uint)unityTaskCount),
                                        IndirectArgBaseUInt = checked((uint)rescueBaseUInt)
                                    };
                                    pass1CompactSlice = PackStructToRing(mappedBase, ref writeOffset, in pass1CompactCb);
                                }
                                if (chunkMdiGroupCount > 0 && !useMdiPushConstants)
                                {
                                    pass1MdiSlice = PackVulkanMdiCompactCbsToRing(
                                        mappedBase,
                                        ref writeOffset,
                                        batchCount,
                                        expectedVisState: 3u,
                                        outCmdBaseOffset: chunkMdiOutCmds,
                                        counterBaseWord: chunkMdiGroupCount,
                                        compactWithCount: UsesIndirectCount);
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

                // Ensure GPU culling buffers (distinct slice set per chunk so multi-chunk scenes never overwrite in-flight buffers).
                bool swappedChunkBuffers = chunkIndex > 0;
                if (swappedChunkBuffers)
                {
                    SwapIntoGpuCullChunkSet(chunkIndex - 1);
                }
                try
                {
                EnsureGpuCullBufferCapacities(
                    instanceCount,
                    batchCount,
                    visibleIndexSlots,
                    fallbackInstanceCount,
                    unityCbByteCursor,
                    unityTaskCount,
                    unityArrayTaskCount);

                if (!useStaticCullFastPath)
                {
                    _device.UpdateBuffer(_cullInstancesBuffer, MemoryMarshal.AsBytes(_cpuCullInstances.AsSpan(0, instanceCount)));
                    _device.UpdateBuffer(_cullBatchesBuffer, MemoryMarshal.AsBytes(_cpuCullBatches.AsSpan(0, batchCount)));
                }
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

                // Initialize indirect args (and rescue slots only when the rescue pass will execute).
                int totalArgUInts = hasPass1Rescue ? checked(batchCount * 2 * 5) : checked(batchCount * 5);
                EnsureArrayCapacity(ref _cpuIndirectInitArgs, totalArgUInts, GpuCullInitialBatchCapacity * 10);
                for (int b = 0; b < batchCount; b++)
                {
                    ref readonly var rec = ref _cpuBatchRecords[b];
                    uint idxCount = 0u;
                    uint startIdx = 0u;
                    if (!rec.Skipped)
                    {
                        ref readonly var initMesh = ref GetMeshByKey(span[rec.FirstItemIndex].MeshKey);
                        idxCount = checked((uint)initMesh.Count);
                        startIdx = checked((uint)ResolveDrawStartIndex(in initMesh));
                    }
                    int o0 = b * 5;
                    _cpuIndirectInitArgs[o0] = idxCount;
                    _cpuIndirectInitArgs[o0 + 1] = 0u;
                    _cpuIndirectInitArgs[o0 + 2] = startIdx;
                    _cpuIndirectInitArgs[o0 + 3] = 0u;
                    _cpuIndirectInitArgs[o0 + 4] = 0u;

                    if (hasPass1Rescue)
                    {
                        int o1 = rescueBaseUInt + o0;
                        _cpuIndirectInitArgs[o1] = idxCount;
                        _cpuIndirectInitArgs[o1 + 1] = 0u;
                        _cpuIndirectInitArgs[o1 + 2] = startIdx;
                        _cpuIndirectInitArgs[o1 + 3] = 0u;
                        _cpuIndirectInitArgs[o1 + 4] = 0u;
                    }
                }
                _device.UpdateIndirectArgumentsBuffer(_cullIndirectArgsBuffer, _cpuIndirectInitArgs.AsSpan(0, totalArgUInts));

                bool useStaticCullMdiBuffers = false;
                if (chunkMdiGroupCount > 0)
                {
                    EnsureVulkanGpuCullMdiResources(instanceCount, chunkMdiOutCmds, chunkMdiGroupCount);
                    if (staticCullMdiHit)
                    {
                        useStaticCullMdiBuffers = true;
                    }
                    else if (useStaticCullMdiCache && chunkIndex == 0 && cursor == totalCount && (chunkMdiDrawCount > 0 || chunkMdiExtDrawCount > 0))
                    {
                        CommitStaticVulkanCullMdiSnapshot(
                            in staticCullKey,
                            span,
                            chunkMdiDrawCount,
                            chunkMdiExtDrawCount,
                            instanceCount,
                            batchCount,
                            ringNeededBytes);
                        useStaticCullMdiBuffers = _vkStaticCullMdiValid;
                    }

                    if (!useStaticCullMdiBuffers)
                    {
                        int drawSlotWordOffset = useD3D12FallbackMdi ? 0 : 4;
                        if (chunkMdiDrawCount > 0)
                        {
                            int drawArenaBase = UploadVulkanMdiDrawDataArena(_cpuFallbackMdiDraws.AsSpan(0, chunkMdiDrawCount));
                            if (drawArenaBase != 0)
                            {
                                for (int b = 0; b < batchCount; b++)
                                {
                                    ref readonly var rec = ref _cpuBatchRecords[b];
                                    if (!rec.Skipped && rec.Kind == GpuCullBatchKind.VulkanFallbackMdiGroup && !rec.MdiExtended)
                                    {
                                        for (int i = 0; i < rec.BatchCount; i++)
                                        {
                                            _cpuGpuCullMdiTemplates[(rec.MdiInstanceStart + i) * mdiCmdUIntStride + drawSlotWordOffset] += checked((uint)drawArenaBase);
                                        }
                                    }
                                }
                            }
                        }
                        if (chunkMdiExtDrawCount > 0)
                        {
                            int extDrawArenaBase = UploadVulkanMdiExtendedDrawDataArena(_cpuFallbackMdiExtendedDraws.AsSpan(0, chunkMdiExtDrawCount));
                            if (extDrawArenaBase != 0)
                            {
                                for (int b = 0; b < batchCount; b++)
                                {
                                    ref readonly var rec = ref _cpuBatchRecords[b];
                                    if (!rec.Skipped && rec.Kind == GpuCullBatchKind.VulkanFallbackMdiGroup && rec.MdiExtended)
                                    {
                                        for (int i = 0; i < rec.BatchCount; i++)
                                        {
                                            _cpuGpuCullMdiTemplates[(rec.MdiInstanceStart + i) * mdiCmdUIntStride + drawSlotWordOffset] += checked((uint)extDrawArenaBase);
                                        }
                                    }
                                }
                            }
                        }
                        EnsureArrayCapacity(ref _cpuGpuCullMdiTemplates, instanceCount * mdiCmdUIntStride, GpuCullInitialInstanceCapacity * mdiCmdUIntStride);
                        _device.UpdateBuffer(_vkGpuCullMdiTemplateBuffer, MemoryMarshal.AsBytes(_cpuGpuCullMdiTemplates.AsSpan(0, instanceCount * mdiCmdUIntStride)));
                    }
                    _device.ClearComputeOutput(_vkGpuCullMdiCountsBuffer);
                }

                // Initial pass: frustum plus previous-frame Hi-Z (or current-frame Hi-Z single pass, or frustum-only on frame 0).
                int pass1UnityCbByteBase = _cullUnityCbPoolByteCapacity;
                var activeMdiTemplateBuffer = useStaticCullMdiBuffers ? _vkStaticCullTemplateBuffer : default;
                var activeMdiStdBuffer = useStaticCullMdiBuffers ? _vkStaticCullStdBuffer : default;
                var activeMdiExtBuffer = useStaticCullMdiBuffers ? _vkStaticCullExtBuffer : default;
                var activeCullInstancesBuffer = useStaticCullFastPath ? _vkStaticCullInstancesBuffer : default;
                var activeCullBatchesBuffer = useStaticCullFastPath ? _vkStaticCullBatchesBuffer : default;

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
                    unityCbDstByteOffset: 0,
                    pass0CullSlice,
                    pass0CompactSlice,
                    activeCullInstancesBuffer,
                    activeCullBatchesBuffer);

                if (chunkMdiGroupCount > 0)
                {
                    DispatchVulkanMdiCompaction(
                        batchCount,
                        chunkMdiGroupCount,
                        expectedVisState: 1u,
                        outCmdBaseOffset: 0,
                        counterBaseWord: 0,
                        totalOutCmdsPerPass: chunkMdiOutCmds,
                        pass0MdiSlice,
                        activeMdiTemplateBuffer);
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
                    token,
                    activeMdiStdBuffer,
                    activeMdiExtBuffer);
                _frameDirtyDepthSinceHiZ = true;

                // Disocclusion rescue pass: build current-frame Hi-Z from initial pass depth and re-test occluded instances.
                if (hasPass1Rescue)
                {
                    var rescueHiZTex = _frameHiZSnapshotTaken
                        ? EnsureScratchHiZTexture(frameCtx.Width, frameCtx.Height)
                        : _currHiZTexture;
                    BuildHiZPyramid(_depthTexture, rescueHiZTex, frameCtx.Width, frameCtx.Height, currReversedZ, pass1HiZSlice);

                    DispatchGpuCullAndCompact(
                        frameCtx,
                        instanceCount,
                        batchCount,
                        passMode: 1,
                        useHiZ: true,
                        rescueHiZTex,
                        in frameCtx.ViewProj,
                        indirectArgBaseUInt: checked((uint)rescueBaseUInt),
                        unityTaskCount,
                        unityCbByteCursor,
                        unityCbDstByteOffset: pass1UnityCbByteBase,
                        pass1CullSlice,
                        pass1CompactSlice,
                        activeCullInstancesBuffer,
                        activeCullBatchesBuffer);
                    LastGpuPhase2RescueDispatched = true;

                    if (chunkMdiGroupCount > 0)
                    {
                        DispatchVulkanMdiCompaction(
                            batchCount,
                            chunkMdiGroupCount,
                            expectedVisState: 3u,
                            outCmdBaseOffset: chunkMdiOutCmds,
                            counterBaseWord: chunkMdiGroupCount,
                            totalOutCmdsPerPass: chunkMdiOutCmds,
                            pass1MdiSlice,
                            activeMdiTemplateBuffer);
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
                        token,
                        activeMdiStdBuffer,
                        activeMdiExtBuffer);
                    _frameDirtyDepthSinceHiZ = true;
                }
                }
                finally
                {
                    if (swappedChunkBuffers)
                    {
                        RestorePrimaryGpuCullChunkSet(chunkIndex - 1);
                    }
                }
                chunkIndex++;
            }
        }
    }
}
