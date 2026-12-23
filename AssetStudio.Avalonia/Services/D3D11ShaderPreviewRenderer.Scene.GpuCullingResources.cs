#nullable enable
using System;
using System.Buffers;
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
        private int _cullInstancesPeak;
        private int _cullInstancesUndersized;
        private int _cullVisibilityPeak;
        private int _cullVisibilityUndersized;
        private int _cullBatchesPeak;
        private int _cullBatchesUndersized;
        private int _cullIndirectPeak;
        private int _cullIndirectUndersized;
        private int _cullVisibleIndicesPeak;
        private int _cullVisibleIndicesUndersized;
        private int _cullFallbackInstancesPeak;
        private int _cullFallbackInstancesUndersized;
        private int _cullUnityCbPoolPeakBytes;
        private int _cullUnityCbPoolUndersized;
        private int _cullUnityTasksPeak;
        private int _cullUnityTasksUndersized;
        private int _cullUnityArrayTasksPeak;
        private int _cullUnityArrayTasksUndersized;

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
                _device.TagBufferCategory(_hiZBuildCb, GpuMemoryCategory.ConstantBuffers);
                _device.TagBufferCategory(_gpuCullCb, GpuMemoryCategory.ConstantBuffers);
                _device.TagBufferCategory(_unityCbCompactCb, GpuMemoryCategory.ConstantBuffers);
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
            _hiZFullWidth = 0;
            _hiZFullHeight = 0;
            _hiZMip0Width = 0;
            _hiZMip0Height = 0;
            _hiZMipCount = 0;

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
            _device.TagTextureCategory(_prevHiZTexture, GpuMemoryCategory.TemporalHistoryBuffers);
            _device.TagTextureCategory(_currHiZTexture, GpuMemoryCategory.TemporalHistoryBuffers);
            _hiZFullWidth = width;
            _hiZFullHeight = height;
            _hiZMip0Width = mip0W;
            _hiZMip0Height = mip0H;
            _hiZMipCount = mipCount;
            InvalidateGpuOcclusionHistory();
        }

        private GpuBufferHandle CreateZeroedCullStructuredBuffer(int byteLength, int stride)
        {
            byte[] rented = BigArrayPool<byte>.Shared.Rent(byteLength);
            try
            {
                rented.AsSpan(0, byteLength).Clear();
                var handle = _device.CreateBuffer(
                    rented.AsSpan(0, byteLength),
                    PreviewBufferKind.StructuredShaderResource,
                    mutable: true,
                    structureStride: stride);
                _device.TagBufferCategory(handle, GpuMemoryCategory.ComputeResources);
                return handle;
            }
            finally
            {
                BigArrayPool<byte>.Shared.Return(rented);
            }
        }

        private static bool EvaluateCullBufferShrink(
            int requested,
            int currentCapacity,
            int minCapacity,
            ref int peakRecent,
            ref int undersizedFrames,
            out int shrunkCapacity,
            bool forceIfQuarter = false)
        {
            if (currentCapacity <= minCapacity)
            {
                peakRecent = requested;
                undersizedFrames = 0;
                shrunkCapacity = currentCapacity;
                return false;
            }

            if (requested <= currentCapacity / 4)
            {
                peakRecent = undersizedFrames == 0 ? requested : Math.Max(peakRecent, requested);
                undersizedFrames++;
                if (forceIfQuarter || GpuBufferGrowthPolicy.ShouldShrinkOversized(currentCapacity, peakRecent, undersizedFrames))
                {
                    long shrunk = GpuBufferGrowthPolicy.ComputeShrunkCapacity(currentCapacity, Math.Max(peakRecent, 1), minAlignment: 1);
                    shrunkCapacity = (int)Math.Clamp(shrunk, Math.Max(minCapacity, requested), currentCapacity);
                    return shrunkCapacity < currentCapacity;
                }
            }
            else
            {
                undersizedFrames = 0;
                peakRecent = requested;
            }

            shrunkCapacity = currentCapacity;
            return false;
        }

        private void EnsureGpuCullBufferCapacities(
            int instanceCount,
            int batchCount,
            int visibleIndexSlots,
            int fallbackInstanceCount,
            int unityCbBytes,
            int unityTaskCount,
            int unityArrayTaskCount,
            bool forceShrinkIfOversized = false)
        {
            if (instanceCount > _cullInstancesCapacity)
            {
                int newCap = GrowCapacity(_cullInstancesCapacity, instanceCount, GpuCullInitialInstanceCapacity);
                ReleaseBuffer(_cullInstancesBuffer);
                _cullInstancesBuffer = default;
                _cullInstancesCapacity = 0;
                _cullInstancesBuffer = CreateZeroedCullStructuredBuffer(
                    checked(newCap * GpuCullInstanceInput.SizeInBytes),
                    GpuCullInstanceInput.SizeInBytes);
                _cullInstancesCapacity = newCap;
                _cullInstancesPeak = instanceCount;
                _cullInstancesUndersized = 0;
            }
            else if (EvaluateCullBufferShrink(instanceCount, _cullInstancesCapacity, GpuCullInitialInstanceCapacity, ref _cullInstancesPeak, ref _cullInstancesUndersized, out int shrunkInst, forceShrinkIfOversized))
            {
                ReleaseBuffer(_cullInstancesBuffer);
                _cullInstancesBuffer = default;
                _cullInstancesCapacity = 0;
                _cullInstancesBuffer = CreateZeroedCullStructuredBuffer(
                    checked(shrunkInst * GpuCullInstanceInput.SizeInBytes),
                    GpuCullInstanceInput.SizeInBytes);
                _cullInstancesCapacity = shrunkInst;
                _cullInstancesPeak = instanceCount;
                _cullInstancesUndersized = 0;
            }

            if (instanceCount > _cullVisibilityCapacity)
            {
                int newCap = GrowCapacity(_cullVisibilityCapacity, instanceCount, GpuCullInitialInstanceCapacity);
                if (_cullVisibilityStateBuffer.IsValid)
                {
                    _device.DestroyComputeBuffer(_cullVisibilityStateBuffer);
                }
                _cullVisibilityStateBuffer = default;
                _cullVisibilityCapacity = 0;
                _cullVisibilityStateBuffer = _device.CreateComputeBuffer(newCap, sizeof(uint));
                _cullVisibilityCapacity = newCap;
                _cullVisibilityPeak = instanceCount;
                _cullVisibilityUndersized = 0;
            }
            else if (EvaluateCullBufferShrink(instanceCount, _cullVisibilityCapacity, GpuCullInitialInstanceCapacity, ref _cullVisibilityPeak, ref _cullVisibilityUndersized, out int shrunkVis, forceShrinkIfOversized))
            {
                if (_cullVisibilityStateBuffer.IsValid)
                {
                    _device.DestroyComputeBuffer(_cullVisibilityStateBuffer);
                }
                _cullVisibilityStateBuffer = default;
                _cullVisibilityCapacity = 0;
                _cullVisibilityStateBuffer = _device.CreateComputeBuffer(shrunkVis, sizeof(uint));
                _cullVisibilityCapacity = shrunkVis;
                _cullVisibilityPeak = instanceCount;
                _cullVisibilityUndersized = 0;
            }

            if (batchCount > _cullBatchesCapacity)
            {
                int newCap = GrowCapacity(_cullBatchesCapacity, batchCount, GpuCullInitialBatchCapacity);
                ReleaseBuffer(_cullBatchesBuffer);
                _cullBatchesBuffer = default;
                _cullBatchesCapacity = 0;
                _cullBatchesBuffer = CreateZeroedCullStructuredBuffer(
                    checked(newCap * GpuCullBatchDesc.SizeInBytes),
                    GpuCullBatchDesc.SizeInBytes);
                _cullBatchesCapacity = newCap;
                _cullBatchesPeak = batchCount;
                _cullBatchesUndersized = 0;
            }
            else if (EvaluateCullBufferShrink(batchCount, _cullBatchesCapacity, GpuCullInitialBatchCapacity, ref _cullBatchesPeak, ref _cullBatchesUndersized, out int shrunkBatches, forceShrinkIfOversized))
            {
                ReleaseBuffer(_cullBatchesBuffer);
                _cullBatchesBuffer = default;
                _cullBatchesCapacity = 0;
                _cullBatchesBuffer = CreateZeroedCullStructuredBuffer(
                    checked(shrunkBatches * GpuCullBatchDesc.SizeInBytes),
                    GpuCullBatchDesc.SizeInBytes);
                _cullBatchesCapacity = shrunkBatches;
                _cullBatchesPeak = batchCount;
                _cullBatchesUndersized = 0;
            }

            // Double capacity for two-pass indirect args (first half = initial pass, second half = rescue pass).
            if (batchCount > _cullIndirectBatchCapacity)
            {
                int newCap = GrowCapacity(_cullIndirectBatchCapacity, batchCount, GpuCullInitialBatchCapacity);
                if (_cullIndirectArgsBuffer.IsValid)
                {
                    _device.DestroyIndirectArgumentsBuffer(_cullIndirectArgsBuffer);
                }
                _cullIndirectArgsBuffer = default;
                _cullIndirectBatchCapacity = 0;
                _cullIndirectArgsBuffer = _device.CreateIndirectArgumentsBuffer(checked(newCap * 2));
                _cullIndirectBatchCapacity = newCap;
                _cullIndirectPeak = batchCount;
                _cullIndirectUndersized = 0;
            }
            else if (EvaluateCullBufferShrink(batchCount, _cullIndirectBatchCapacity, GpuCullInitialBatchCapacity, ref _cullIndirectPeak, ref _cullIndirectUndersized, out int shrunkIndirect, forceShrinkIfOversized))
            {
                if (_cullIndirectArgsBuffer.IsValid)
                {
                    _device.DestroyIndirectArgumentsBuffer(_cullIndirectArgsBuffer);
                }
                _cullIndirectArgsBuffer = default;
                _cullIndirectBatchCapacity = 0;
                _cullIndirectArgsBuffer = _device.CreateIndirectArgumentsBuffer(checked(shrunkIndirect * 2));
                _cullIndirectBatchCapacity = shrunkIndirect;
                _cullIndirectPeak = batchCount;
                _cullIndirectUndersized = 0;
            }

            int neededVisibleSlots = Math.Max(1, visibleIndexSlots);
            if (neededVisibleSlots > _cullVisibleIndicesCapacity)
            {
                int newCap = GrowCapacity(_cullVisibleIndicesCapacity, neededVisibleSlots, GpuCullInitialInstanceCapacity);
                if (_cullVisibleIndicesBuffer.IsValid)
                {
                    _device.DestroyComputeBuffer(_cullVisibleIndicesBuffer);
                }
                _cullVisibleIndicesBuffer = default;
                _cullVisibleIndicesCapacity = 0;
                _cullVisibleIndicesBuffer = _device.CreateComputeBuffer(newCap, sizeof(uint));
                _cullVisibleIndicesCapacity = newCap;
                _cullVisibleIndicesPeak = neededVisibleSlots;
                _cullVisibleIndicesUndersized = 0;
            }
            else if (EvaluateCullBufferShrink(neededVisibleSlots, _cullVisibleIndicesCapacity, GpuCullInitialInstanceCapacity, ref _cullVisibleIndicesPeak, ref _cullVisibleIndicesUndersized, out int shrunkVisIdx, forceShrinkIfOversized))
            {
                if (_cullVisibleIndicesBuffer.IsValid)
                {
                    _device.DestroyComputeBuffer(_cullVisibleIndicesBuffer);
                }
                _cullVisibleIndicesBuffer = default;
                _cullVisibleIndicesCapacity = 0;
                _cullVisibleIndicesBuffer = _device.CreateComputeBuffer(shrunkVisIdx, sizeof(uint));
                _cullVisibleIndicesCapacity = shrunkVisIdx;
                _cullVisibleIndicesPeak = neededVisibleSlots;
                _cullVisibleIndicesUndersized = 0;
            }

            if (fallbackInstanceCount > _cullFallbackInstancesCapacity)
            {
                int newCap = GrowCapacity(_cullFallbackInstancesCapacity, fallbackInstanceCount, GpuCullInitialBatchCapacity);
                ReleaseBuffer(_cullFallbackInstancesBuffer);
                _cullFallbackInstancesBuffer = default;
                _cullFallbackInstancesCapacity = 0;
                _cullFallbackInstancesBuffer = CreateZeroedCullStructuredBuffer(
                    checked(newCap * FallbackInstanceData.SizeInBytes),
                    FallbackInstanceData.SizeInBytes);
                _cullFallbackInstancesCapacity = newCap;
                _cullFallbackInstancesPeak = fallbackInstanceCount;
                _cullFallbackInstancesUndersized = 0;
            }
            else if (EvaluateCullBufferShrink(fallbackInstanceCount, _cullFallbackInstancesCapacity, GpuCullInitialBatchCapacity, ref _cullFallbackInstancesPeak, ref _cullFallbackInstancesUndersized, out int shrunkFb, forceShrinkIfOversized))
            {
                ReleaseBuffer(_cullFallbackInstancesBuffer);
                _cullFallbackInstancesBuffer = default;
                _cullFallbackInstancesCapacity = 0;
                _cullFallbackInstancesBuffer = CreateZeroedCullStructuredBuffer(
                    checked(shrunkFb * FallbackInstanceData.SizeInBytes),
                    FallbackInstanceData.SizeInBytes);
                _cullFallbackInstancesCapacity = shrunkFb;
                _cullFallbackInstancesPeak = fallbackInstanceCount;
                _cullFallbackInstancesUndersized = 0;
            }

            if (unityCbBytes > _cullUnityCbPoolByteCapacity)
            {
                int alignedNeed = Math.Max(GpuCullInitialUnityCbPoolBytes, (unityCbBytes + 255) & ~255);
                int newCap = checked((int)GpuBufferGrowthPolicy.ComputeBucketedCapacity(alignedNeed, _cullUnityCbPoolByteCapacity, 256L));
                AllocateUnityCbCompactionPool(newCap);
                _cullUnityCbPoolPeakBytes = unityCbBytes;
                _cullUnityCbPoolUndersized = 0;
            }
            else if (EvaluateCullBufferShrink(unityCbBytes, _cullUnityCbPoolByteCapacity, GpuCullInitialUnityCbPoolBytes, ref _cullUnityCbPoolPeakBytes, ref _cullUnityCbPoolUndersized, out int shrunkCbPool, forceShrinkIfOversized))
            {
                int alignedShrunk = Math.Max(GpuCullInitialUnityCbPoolBytes, (shrunkCbPool + 255) & ~255);
                if (alignedShrunk < _cullUnityCbPoolByteCapacity)
                {
                    AllocateUnityCbCompactionPool(alignedShrunk);
                    _cullUnityCbPoolPeakBytes = unityCbBytes;
                    _cullUnityCbPoolUndersized = 0;
                }
            }

            if (unityTaskCount > _cullUnityTasksCapacity)
            {
                int newCap = GrowCapacity(_cullUnityTasksCapacity, unityTaskCount, 64);
                ReleaseBuffer(_cullUnityTasksBuffer);
                _cullUnityTasksBuffer = default;
                _cullUnityTasksCapacity = 0;
                _cullUnityTasksBuffer = CreateZeroedCullStructuredBuffer(
                    checked(newCap * UnityCbCompactTask.SizeInBytes),
                    UnityCbCompactTask.SizeInBytes);
                _cullUnityTasksCapacity = newCap;
                _cullUnityTasksPeak = unityTaskCount;
                _cullUnityTasksUndersized = 0;
            }
            else if (EvaluateCullBufferShrink(unityTaskCount, _cullUnityTasksCapacity, 64, ref _cullUnityTasksPeak, ref _cullUnityTasksUndersized, out int shrunkTasks, forceShrinkIfOversized))
            {
                ReleaseBuffer(_cullUnityTasksBuffer);
                _cullUnityTasksBuffer = default;
                _cullUnityTasksCapacity = 0;
                _cullUnityTasksBuffer = CreateZeroedCullStructuredBuffer(
                    checked(shrunkTasks * UnityCbCompactTask.SizeInBytes),
                    UnityCbCompactTask.SizeInBytes);
                _cullUnityTasksCapacity = shrunkTasks;
                _cullUnityTasksPeak = unityTaskCount;
                _cullUnityTasksUndersized = 0;
            }

            if (unityArrayTaskCount > _cullUnityArrayTasksCapacity)
            {
                int newCap = GrowCapacity(_cullUnityArrayTasksCapacity, unityArrayTaskCount, 64);
                ReleaseBuffer(_cullUnityArrayTasksBuffer);
                _cullUnityArrayTasksBuffer = default;
                _cullUnityArrayTasksCapacity = 0;
                _cullUnityArrayTasksBuffer = CreateZeroedCullStructuredBuffer(
                    checked(newCap * UnityCbArrayTask.SizeInBytes),
                    UnityCbArrayTask.SizeInBytes);
                _cullUnityArrayTasksCapacity = newCap;
                _cullUnityArrayTasksPeak = unityArrayTaskCount;
                _cullUnityArrayTasksUndersized = 0;
            }
            else if (EvaluateCullBufferShrink(unityArrayTaskCount, _cullUnityArrayTasksCapacity, 64, ref _cullUnityArrayTasksPeak, ref _cullUnityArrayTasksUndersized, out int shrunkArrayTasks, forceShrinkIfOversized))
            {
                ReleaseBuffer(_cullUnityArrayTasksBuffer);
                _cullUnityArrayTasksBuffer = default;
                _cullUnityArrayTasksCapacity = 0;
                _cullUnityArrayTasksBuffer = CreateZeroedCullStructuredBuffer(
                    checked(shrunkArrayTasks * UnityCbArrayTask.SizeInBytes),
                    UnityCbArrayTask.SizeInBytes);
                _cullUnityArrayTasksCapacity = shrunkArrayTasks;
                _cullUnityArrayTasksPeak = unityArrayTaskCount;
                _cullUnityArrayTasksUndersized = 0;
            }
        }

        private void AllocateUnityCbCompactionPool(int capacityBytes)
        {
            ReleaseBuffer(_cullUnitySrcCbBuffer);
            _cullUnitySrcCbBuffer = default;
            if (_cullUnityCompactedCbUav.IsValid)
            {
                _device.DestroyComputeBuffer(_cullUnityCompactedCbUav);
            }
            _cullUnityCompactedCbUav = default;
            ReleaseBuffer(_cullUnityDefaultCbPool);
            _cullUnityDefaultCbPool = default;
            _cullUnityCbPoolByteCapacity = 0;

            // Double-buffer _cullUnityDefaultCbPool (and UAV scratch) across the initial and rescue passes
            // so compaction does not overwrite in-flight vertex shader CB reads.
            int doubledPoolBytes = checked(capacityBytes * 2);
            _cullUnitySrcCbBuffer = CreateZeroedCullStructuredBuffer(capacityBytes, sizeof(uint));
            _cullUnityCompactedCbUav = _device.CreateComputeBuffer(doubledPoolBytes / sizeof(uint), sizeof(uint));
            _cullUnityDefaultCbPool = _device.CreateGpuWritableConstantBuffer(doubledPoolBytes);
            _device.TagBufferCategory(_cullUnityDefaultCbPool, GpuMemoryCategory.ConstantBuffers);
            _cullUnityCbPoolByteCapacity = capacityBytes;
        }

        private long EstimateGpuCullBufferBytes()
        {
            long total = 0L;
            total += (long)_cullInstancesCapacity * GpuCullInstanceInput.SizeInBytes;
            total += (long)_cullVisibilityCapacity * sizeof(uint);
            total += (long)_cullBatchesCapacity * GpuCullBatchDesc.SizeInBytes;
            total += (long)_cullIndirectBatchCapacity * 2L * 20L;
            total += (long)_cullVisibleIndicesCapacity * sizeof(uint);
            total += (long)_cullFallbackInstancesCapacity * FallbackInstanceData.SizeInBytes;
            total += (long)_cullUnityCbPoolByteCapacity * 5L;
            total += (long)_cullUnityTasksCapacity * UnityCbCompactTask.SizeInBytes;
            total += (long)_cullUnityArrayTasksCapacity * UnityCbArrayTask.SizeInBytes;
            total += (long)_vkGpuCullMdiTemplateCapacity * 5L * sizeof(uint);
            total += (long)_vkGpuCullMdiOutCapacity * 2L * 20L;
            total += (long)_vkGpuCullMdiCountsCapacity * 2L * sizeof(uint);
            if (_hiZMip0Width > 0 && _hiZMip0Height > 0 && _hiZMipCount > 0)
            {
                long hizBytes = PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(
                    _hiZMip0Width,
                    _hiZMip0Height,
                    PreviewTextureFormat.R32Float,
                    PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess,
                    MipLevels: _hiZMipCount));
                if (_prevHiZTexture.IsValid)
                {
                    total += hizBytes;
                }
                if (_currHiZTexture.IsValid)
                {
                    total += hizBytes;
                }
            }
            return total;
        }

        private GpuMemoryTrimResult TrimGpuCullBuffers(GpuMemoryTrimLevel level)
        {
            long beforeBytes = EstimateGpuCullBufferBytes();
            if (level >= GpuMemoryTrimLevel.Aggressive)
            {
                if (beforeBytes <= 0L && !_prevHiZTexture.IsValid && !_currHiZTexture.IsValid)
                {
                    return default;
                }
                ResetGpuCullingSceneBuffers();
                return new GpuMemoryTrimResult(beforeBytes, ReleasedResources: beforeBytes > 0L ? 1 : 0, ReclaimedSlabs: 0, DrainedRetiredResources: 0, TrimmedDriverMemory: false);
            }

            if (level == GpuMemoryTrimLevel.Moderate && beforeBytes > 0L)
            {
                EnsureGpuCullBufferCapacities(
                    Math.Max(0, _cullInstancesPeak),
                    Math.Max(0, _cullBatchesPeak),
                    Math.Max(1, _cullVisibleIndicesPeak),
                    Math.Max(0, _cullFallbackInstancesPeak),
                    Math.Max(0, _cullUnityCbPoolPeakBytes),
                    Math.Max(0, _cullUnityTasksPeak),
                    Math.Max(0, _cullUnityArrayTasksPeak),
                    forceShrinkIfOversized: true);
                long afterBytes = EstimateGpuCullBufferBytes();
                long reclaimed = Math.Max(0L, beforeBytes - afterBytes);
                return new GpuMemoryTrimResult(reclaimed, ReleasedResources: reclaimed > 0L ? 1 : 0, ReclaimedSlabs: 0, DrainedRetiredResources: 0, TrimmedDriverMemory: false);
            }

            return default;
        }

        private void ResetCullHysteresisCounters()
        {
            _cullInstancesPeak = 0;
            _cullInstancesUndersized = 0;
            _cullVisibilityPeak = 0;
            _cullVisibilityUndersized = 0;
            _cullBatchesPeak = 0;
            _cullBatchesUndersized = 0;
            _cullIndirectPeak = 0;
            _cullIndirectUndersized = 0;
            _cullVisibleIndicesPeak = 0;
            _cullVisibleIndicesUndersized = 0;
            _cullFallbackInstancesPeak = 0;
            _cullFallbackInstancesUndersized = 0;
            _cullUnityCbPoolPeakBytes = 0;
            _cullUnityCbPoolUndersized = 0;
            _cullUnityTasksPeak = 0;
            _cullUnityTasksUndersized = 0;
            _cullUnityArrayTasksPeak = 0;
            _cullUnityArrayTasksUndersized = 0;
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

        private void ResetGpuCullingSceneBuffers()
        {
            InvalidateGpuOcclusionHistory();
            _frameUsePrevHiZ = false;
            _frameDirtyDepthSinceHiZ = false;

            ReleaseTexture(_prevHiZTexture);
            ReleaseTexture(_currHiZTexture);
            _prevHiZTexture = default;
            _currHiZTexture = default;
            _hiZFullWidth = 0;
            _hiZFullHeight = 0;
            _hiZMip0Width = 0;
            _hiZMip0Height = 0;
            _hiZMipCount = 0;
            _hiZFullWidth = 0;
            _hiZFullHeight = 0;
            _hiZMip0Width = 0;
            _hiZMip0Height = 0;
            _hiZMipCount = 0;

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
            ResetCullHysteresisCounters();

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

            ReleaseComputePipeline(_hiZBuildPipeline);
            ReleaseComputePipeline(_frustumHiZCullPipeline);
            ReleaseComputePipeline(_compactUnityCbPipeline);
            ReleaseComputePipeline(_vkCompactMdiPipeline);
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
            ResetCullHysteresisCounters();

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
