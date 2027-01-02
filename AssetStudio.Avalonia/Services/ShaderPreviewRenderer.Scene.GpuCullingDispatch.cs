#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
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
        private bool _vkCompactMdiUsesPushConstants;
        private GpuComputePipelineHandle _hiZBuildMsaaPipeline;
        private int _lastFrameGpuCullMdiPass0GroupCount;

        private void EnsureVulkanGpuCullMdiResources(int totalInstances, int totalMdiOutCmds, int mdiGroupCount)
        {
            bool usePushConstants = _device.Capabilities.SupportsPushConstants;
            if (!_vkCompactMdiPipeline.IsValid || _vkCompactMdiUsesPushConstants != usePushConstants)
            {
                if (_vkCompactMdiPipeline.IsValid)
                {
                    _device.DestroyComputePipeline(_vkCompactMdiPipeline);
                    _vkCompactMdiPipeline = default;
                }
                _vkCompactMdiUsesPushConstants = usePushConstants;
                if (_device is D3D12PreviewDevice d3d12)
                {
                    byte[] compactDxil = D3D12GpuDrivenShaders.CompileCompactVisibleIndirectDrawsCs(
                        d3d12.ShaderModel,
                        useWaveOps: d3d12.Hardware.WaveOps == true,
                        CancellationToken.None);
                    var csStage = new ShaderPreviewStage(compactDxil, [], []) { EntryPoint = "CSCompactVisibleIndirectDraws" };
                    var csKernel = new ShaderPreviewComputeKernel(
                        "CSCompactVisibleIndirectDraws",
                        "CSCompactVisibleIndirectDraws",
                        csStage,
                        64, 1, 1,
                        [])
                    {
                        IrFormat = ShaderIrFormat.Dxil
                    };
                    _vkCompactMdiPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                        Kernel: csKernel,
                        NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.Dxil, compactDxil, "CSCompactVisibleIndirectDraws") { IsEngineInternal = true }));
                }
                else
                {
                    byte[] compactSpirV = usePushConstants
                        ? VulkanBuiltinSpirVKernels.BuildCompactVisibleIndirectDrawsPushConstantSpirV()
                        : VulkanDxbcToSpirVTranslator.BuildCompactVisibleIndirectDrawsSpirV();
                    _vkCompactMdiPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                        Kernel: SceneRendererBuiltinShaders.CreateComputeKernel("CSCompactVisibleIndirectDraws", [], 64, 1, 1),
                        NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.SpirV, compactSpirV, "main") { IsEngineInternal = true }));
                }
            }
            int cmdStrideUInts = FallbackMdiCmdUIntStride;
            if (totalInstances > _vkGpuCullMdiTemplateCapacity)
            {
                int newCap = GrowCapacity(_vkGpuCullMdiTemplateCapacity, totalInstances, GpuCullInitialInstanceCapacity);
                ReleaseBuffer(_vkGpuCullMdiTemplateBuffer);
                _vkGpuCullMdiTemplateBuffer = default;
                _vkGpuCullMdiTemplateCapacity = 0;
                _vkGpuCullMdiTemplateBuffer = CreateZeroedCullStructuredBuffer(
                    checked(newCap * cmdStrideUInts * sizeof(uint)),
                    sizeof(uint));
                _vkGpuCullMdiTemplateCapacity = newCap;
            }
            // Double capacity for two-pass GPU culling (initial pass and rescue pass without overwriting in-flight commands).
            int neededOutCmds = Math.Max(1, totalMdiOutCmds);
            if (neededOutCmds > _vkGpuCullMdiOutCapacity)
            {
                int newCap = GrowCapacity(_vkGpuCullMdiOutCapacity, neededOutCmds, GpuCullInitialInstanceCapacity);
                if (_vkGpuCullMdiOutBuffer.IsValid)
                {
                    _device.DestroyIndirectArgumentsBuffer(_vkGpuCullMdiOutBuffer);
                }
                _vkGpuCullMdiOutBuffer = default;
                _vkGpuCullMdiOutCapacity = 0;
                _vkGpuCullMdiOutBuffer = _device is D3D12PreviewDevice d3d12Out
                    ? d3d12Out.CreateIndirectArgumentsBufferWithStride(checked(newCap * 2), D3D12GpuDrivenShaders.FallbackMdiCommandByteStride)
                    : _device.CreateIndirectArgumentsBuffer(checked(newCap * 2));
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
                _vkGpuCullMdiCountsBuffer = default;
                _vkGpuCullMdiCountsCapacity = 0;
                _vkGpuCullMdiCountsBuffer = _device.CreateComputeBuffer(checked(newCap * 2), sizeof(uint));
                _vkGpuCullMdiCountsCapacity = newCap;
            }
        }

        private CbRingSlice PackVulkanMdiCompactCbsToRing(
            nint mappedBase,
            ref int writeOffset,
            int batchCount,
            uint expectedVisState,
            int outCmdBaseOffset,
            int counterBaseWord,
            bool compactWithCount)
        {
            int startOffset = writeOffset;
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
                PackStructToRing(mappedBase, ref writeOffset, in cb);
            }
            return new CbRingSlice(startOffset, writeOffset - startOffset);
        }

        private CbRingSlice PackHiZBuildCbsToRing(
            nint mappedBase,
            ref int writeOffset,
            int fullWidth,
            int fullHeight,
            bool reversedZ)
        {
            int startOffset = writeOffset;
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
                PackStructToRing(mappedBase, ref writeOffset, in cb);
            }
            return new CbRingSlice(startOffset, writeOffset - startOffset);
        }

        private GpuCullConstants BuildGpuCullConstants(
            SceneFrameContext frameCtx,
            int instanceCount,
            int passMode,
            bool useHiZ,
            in NumericsMatrix4x4 hiZViewProj,
            uint indirectArgBaseUInt)
        {
            bool reversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            Span<NumericsVector4> planes = stackalloc NumericsVector4[6];
            SceneVisibility.ExtractFrustumPlanes6(in frameCtx.ViewProj, reversedZ, planes);

            return new GpuCullConstants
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
        }

        private void DispatchVulkanMdiCompaction(
            int batchCount,
            int mdiGroupCount,
            uint expectedVisState,
            int outCmdBaseOffset,
            int counterBaseWord,
            int totalOutCmdsPerPass,
            CbRingSlice prepackedCbSlice = default,
            GpuBufferHandle templateBufferOverride = default)
        {
            if (mdiGroupCount <= 0)
            {
                return;
            }

            long compactStart = Stopwatch.GetTimestamp();
            bool compactWithCount = UsesIndirectCount;
            bool usePushConstants = _vkCompactMdiUsesPushConstants;
            bool isD3D12 = _device is D3D12PreviewDevice;
            int cbAligned = usePushConstants ? 0 : AlignCbRingSize(Unsafe.SizeOf<CompactMdiConstants>());
            int startOffset = 0;

            if (!usePushConstants)
            {
                if (prepackedCbSlice.ByteSize > 0)
                {
                    startOffset = prepackedCbSlice.ByteOffset;
                }
                else
                {
                    int totalCbBytes = checked(mdiGroupCount * cbAligned);
                    nint mappedBase = BeginCbRingChunkMap(totalCbBytes, out startOffset);
                    int writeOffset = startOffset;
                    try
                    {
                        PackVulkanMdiCompactCbsToRing(
                            mappedBase,
                            ref writeOffset,
                            batchCount,
                            expectedVisState,
                            outCmdBaseOffset,
                            counterBaseWord,
                            compactWithCount);
                    }
                    finally
                    {
                        EndCbRingChunkMap(startOffset, writeOffset);
                    }
                }
            }

            int srv0Slot = isD3D12 ? 0 : (usePushConstants ? 0 : 1);
            int srv1Slot = srv0Slot + 1;
            int uav0Slot = isD3D12 ? 0 : (srv0Slot + 2);
            int uav1Slot = uav0Slot + 1;
            var templateBuffer = templateBufferOverride.IsValid ? templateBufferOverride : _vkGpuCullMdiTemplateBuffer;
            _device.BindComputePipeline(_vkCompactMdiPipeline);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, srv0Slot, templateBuffer);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, srv1Slot, _cullVisibilityStateBuffer);
            _device.SetComputeOutputIndirect(uav0Slot, _vkGpuCullMdiOutBuffer);
            _device.SetComputeOutput(uav1Slot, _vkGpuCullMdiCountsBuffer);

            int dispatchIdx = 0;
            for (int b = 0; b < batchCount; b++)
            {
                ref readonly var rec = ref _cpuBatchRecords[b];
                if (rec.Skipped || rec.Kind != GpuCullBatchKind.VulkanFallbackMdiGroup)
                {
                    continue;
                }
                if (usePushConstants)
                {
                    var pc = new CompactMdiConstants
                    {
                        StartDraw = checked((uint)rec.MdiInstanceStart),
                        DrawCount = checked((uint)rec.BatchCount),
                        ExpectedVisState = expectedVisState,
                        OutBaseCmdOffset = checked((uint)(outCmdBaseOffset + rec.MdiOutCmdBase)),
                        CounterWordOffset = checked((uint)(counterBaseWord + rec.MdiGroupCounterSlot)),
                        CompactMode = compactWithCount ? 1u : 0u
                    };
                    _device.SetPushConstants(MemoryMarshal.AsBytes(MemoryMarshal.CreateReadOnlySpan(ref pc, 1)));
                }
                else
                {
                    _device.SetConstantBufferRange(
                        ShaderPreviewProgramKind.Compute,
                        0,
                        _cbRingBuffer,
                        startOffset + dispatchIdx * cbAligned,
                        cbAligned);
                }
                _device.Dispatch((uint)((rec.BatchCount + 63) >> 6), 1u, 1u);
                dispatchIdx++;
            }
            // Unbind prior compute outputs before switching back to graphics indirect draws.
            _device.SetComputeOutput(uav0Slot, default(GpuComputeBufferHandle));
            _device.SetComputeOutput(uav1Slot, default(GpuComputeBufferHandle));
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, srv0Slot, default(GpuBufferHandle));
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, srv1Slot, default(GpuBufferHandle));
            if (_device is D3D12PreviewDevice d3d12Device)
            {
                d3d12Device.MarkIndirectArgumentsWrittenBytes(
                    _vkGpuCullMdiOutBuffer,
                    checked((outCmdBaseOffset + totalOutCmdsPerPass) * D3D12GpuDrivenShaders.FallbackMdiCommandByteStride));
            }
            else
            {
                _device.MarkIndirectArgumentsWritten(_vkGpuCullMdiOutBuffer, checked(outCmdBaseOffset + totalOutCmdsPerPass));
            }
            if (counterBaseWord == 0)
            {
                _lastFrameGpuCullMdiPass0GroupCount = mdiGroupCount;
            }
            RecordGpuCompactionTelemetry(dispatchIdx, Stopwatch.GetElapsedTime(compactStart).TotalMilliseconds);
        }

        internal uint ReadLastGpuCullMdiPass0VisibleCountForTest()
        {
            if (!_vkGpuCullMdiCountsBuffer.IsValid
                || _lastFrameGpuCullMdiPass0GroupCount <= 0
                || _device is not IPreviewComputeReadback readback)
            {
                return 0u;
            }
            using (_device.EnterContextScope())
            {
                var counts = MemoryMarshal.Cast<byte, uint>(readback.ReadComputeBuffer(_vkGpuCullMdiCountsBuffer).AsSpan());
                int groupCount = Math.Min(_lastFrameGpuCullMdiPass0GroupCount, counts.Length);
                uint total = 0u;
                for (int i = 0; i < groupCount; i++)
                {
                    total += counts[i];
                }
                return total;
            }
        }

        private void EnsureD3D12HiZMsaaPipeline()
        {
            if (_hiZBuildMsaaPipeline.IsValid || _device is not D3D12PreviewDevice d3d12)
            {
                return;
            }
            byte[] msaaDxil = D3D12GpuDrivenShaders.CompileBuildHiZMsaaCs(d3d12.ShaderModel, CancellationToken.None);
            var stage = new ShaderPreviewStage(msaaDxil, [], []) { EntryPoint = "CSBuildHiZMsaa" };
            var kernel = new ShaderPreviewComputeKernel("CSBuildHiZMsaa", "CSBuildHiZMsaa", stage, 8, 8, 1, [])
            {
                IrFormat = ShaderIrFormat.Dxil
            };
            _hiZBuildMsaaPipeline = _device.CreateComputePipeline(new PreviewComputePipelineDesc(
                Kernel: kernel,
                NativeCompute: new PreviewNativeShaderStage(PreviewShaderIrFormat.Dxil, msaaDxil, "CSBuildHiZMsaa") { IsEngineInternal = true }));
        }

        private void BuildHiZPyramid(
            GpuTextureHandle depthSource,
            GpuTextureHandle dstHiZ,
            int fullWidth,
            int fullHeight,
            bool reversedZ,
            CbRingSlice prepackedCbSlice = default)
            => BuildHiZPyramidCore(depthSource, dstHiZ, fullWidth, fullHeight, reversedZ, prepackedCbSlice, multisampledDepth: false);

        private void BuildHiZPyramidCore(
            GpuTextureHandle depthSource,
            GpuTextureHandle dstHiZ,
            int fullWidth,
            int fullHeight,
            bool reversedZ,
            CbRingSlice prepackedCbSlice,
            bool multisampledDepth)
        {
            if (_frameHiZSnapshotTaken && dstHiZ == _currHiZTexture)
            {
                throw new InvalidOperationException("Cannot overwrite captured static Hi-Z snapshot during the same frame.");
            }
            long hizStart = Stopwatch.GetTimestamp();
            _device.ClearBindings();
            bool useMsaaMip0 = multisampledDepth && _device is D3D12PreviewDevice;
            if (useMsaaMip0)
            {
                EnsureD3D12HiZMsaaPipeline();
            }
            _device.BindComputePipeline(useMsaaMip0 ? _hiZBuildMsaaPipeline : _hiZBuildPipeline);

            bool hasPrepacked = prepackedCbSlice.ByteSize > 0;
            bool useCbRing = hasPrepacked || (_device.Capabilities.SupportsConstantBufferRange && _hiZMipCount > 0 && EnsureCbRingBuffer());
            int ringStartOffset = 0;
            int cbAligned = 0;
            if (useCbRing)
            {
                cbAligned = AlignCbRingSize(Unsafe.SizeOf<HiZBuildCb>());
                if (hasPrepacked)
                {
                    ringStartOffset = prepackedCbSlice.ByteOffset;
                }
                else
                {
                    int totalBytes = checked(_hiZMipCount * cbAligned);
                    nint mapped = BeginCbRingChunkMap(totalBytes, out ringStartOffset);
                    int writeOffset = ringStartOffset;
                    try
                    {
                        PackHiZBuildCbsToRing(mapped, ref writeOffset, fullWidth, fullHeight, reversedZ);
                    }
                    finally
                    {
                        EndCbRingChunkMap(ringStartOffset, writeOffset);
                    }
                }
            }

            for (int mip = 0; mip < _hiZMipCount; mip++)
            {
                if (useMsaaMip0 && mip == 1)
                {
                    _device.BindComputePipeline(_hiZBuildPipeline);
                }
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
            RecordHiZBuildTelemetry(Stopwatch.GetElapsedTime(hizStart).TotalMilliseconds);
        }

        private void DispatchGpuCullAndCompact(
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
            int unityCbDstByteOffset,
            CbRingSlice prepackedCullSlice = default,
            CbRingSlice prepackedCompactSlice = default,
            GpuBufferHandle instancesBufferOverride = default,
            GpuBufferHandle batchesBufferOverride = default)
        {
            long cullStart = Stopwatch.GetTimestamp();
            bool hasUnityCompact = unityTaskCount > 0 && totalUnityCbBytes > 0;
            bool hasPrepacked = prepackedCullSlice.ByteSize > 0 && (!hasUnityCompact || prepackedCompactSlice.ByteSize > 0);
            bool useCbRing = hasPrepacked || (_device.Capabilities.SupportsConstantBufferRange && EnsureCbRingBuffer());
            CbRingSlice cullSlice = prepackedCullSlice;
            CbRingSlice compactSlice = prepackedCompactSlice;
            GpuCullConstants cullCb = default;
            UnityCbCompactConstants compactCb = default;

            if (!hasPrepacked)
            {
                cullCb = BuildGpuCullConstants(frameCtx, instanceCount, passMode, useHiZ, in hiZViewProj, indirectArgBaseUInt);
                compactCb = new UnityCbCompactConstants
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
                        EndCbRingChunkMap(startOffset, writeOffset);
                    }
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
            var activeInstancesBuf = instancesBufferOverride.IsValid ? instancesBufferOverride : _cullInstancesBuffer;
            var activeBatchesBuf = batchesBufferOverride.IsValid ? batchesBufferOverride : _cullBatchesBuffer;
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, activeInstancesBuf);
            _device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, activeBatchesBuf);
            _device.SetTexture(ShaderPreviewProgramKind.Compute, 2, hiZTexture);
            _device.SetComputeOutputIndirect(0, _cullIndirectArgsBuffer);
            _device.SetComputeOutput(1, _cullVisibilityStateBuffer);
            _device.SetComputeOutput(2, _cullVisibleIndicesBuffer);
            bool initialPass = !hasUnityCompact && passMode == 0;
            DispatchCullComputeGroups((uint)((instanceCount + 63) >> 6), 1u, 1u,
                allowAsyncCompute: initialPass && !useHiZ,
                readsPreviousDepth: initialPass && useHiZ && hiZTexture == _prevHiZTexture);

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
            RecordGpuCullTelemetry(Stopwatch.GetElapsedTime(cullStart).TotalMilliseconds);
        }

        private uint ResolveGpuCullInstanceFlags(in Scene3DShaderDraw draw, SceneMaterial? material, in SceneMesh mesh, bool depthOnly)
        {
            if (draw.HeightFog != null || mesh.IsMutableVertexStreams)
            {
                return GpuCullInstanceInput.FlagForceVisible;
            }
            if (draw.IsFallbackPbr || material == null)
            {
                return 0u;
            }
            if (material.Scene.IsAnimated || material.Scene.Geometry == ShaderPreviewGeometry.Particles)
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

        private void DispatchCullComputeGroups(uint groupsX, uint groupsY, uint groupsZ,
            bool allowAsyncCompute, bool readsPreviousDepth)
        {
            // Compact and indirect consumers acquire the produced buffers when
            // they first use them. Do not drain the compute queue on the host.
            if ((allowAsyncCompute || readsPreviousDepth) &&
                _device is Vulkan.VulkanPreviewDevice { AsyncCullingEnabled: true } vk)
            {
                vk.DispatchAsyncCulling(groupsX, groupsY, groupsZ);
                return;
            }
            // Keep tightly coupled single-frame culling on DIRECT when serial execution avoids cross-queue fence overhead,
            // while supporting dedicated async compute queue routing when explicitly opted in via D3D12OptimizationPolicy.
            if (allowAsyncCompute && _device is D3D12PreviewDevice { AsyncComputeEnabled: true, AsyncComputeCullingEnabled: true, IsSoftware: false } d3d12)
            {
                d3d12.DispatchAsync(groupsX, groupsY, groupsZ);
                d3d12.WaitForCompute();
                return;
            }
            _device.Dispatch(groupsX, groupsY, groupsZ);
        }

        private void ComputeConservativeDrawAabb(in Scene3DShaderDraw draw, out NumericsVector3 minW, out NumericsVector3 maxW)
        {
            ComputeDrawWorldAabb(in draw, out minW, out maxW);
            var pad = new NumericsVector3(1e-4f);
            minW -= pad;
            maxW += pad;
        }
    }
}
