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
