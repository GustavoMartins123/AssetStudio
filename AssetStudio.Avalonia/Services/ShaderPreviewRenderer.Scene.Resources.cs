#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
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
        private GpuResidencyManager? _residencyManager;
        private bool _oomEvictionRegistered;
        private bool _inOomEviction;
        private int _activeFrameDepth;
        private long _residencyFrameCounter;

        private sealed class FrameResidencyScope : IDisposable
        {
            private SceneRenderer? _owner;

            public FrameResidencyScope(SceneRenderer owner)
            {
                _owner = owner;
                if (Interlocked.Increment(ref owner._activeFrameDepth) == 1)
                {
                    owner.OnOuterFrameStarted();
                }
            }

            public void Dispose()
            {
                var owner = Interlocked.Exchange(ref _owner, null);
                if (owner != null && Interlocked.Decrement(ref owner._activeFrameDepth) == 0)
                {
                    owner.OnOuterFrameCompleted();
                }
            }
        }

        internal IDisposable BeginFrameResidencyScope() => new FrameResidencyScope(this);

        internal GpuResidencyManager ResidencyManager => EnsureResidencyManager();

        private GpuResidencyManager EnsureResidencyManager()
        {
            if (_residencyManager == null)
            {
                _residencyManager = new GpuResidencyManager();
            }

            if (!_oomEvictionRegistered && !_disposed)
            {
                _oomEvictionRegistered = true;
                _device.RegisterOomEvictionCallback(OnDeviceOomEviction);
            }

            return _residencyManager;
        }

        internal void AdvanceResidencyFrame()
        {
            _residencyFrameCounter++;
        }

        internal IDisposable? RegisterWithTelemetryHub(GpuMemoryTelemetryHub? hub, string deviceId) =>
            hub?.RegisterDevice(deviceId, _device);

        internal GpuMemoryCategoryBreakdown CaptureDetailedMemoryMetrics()
        {
            var breakdown = PreviewMemoryMetrics.CaptureDetailed(_device);
            return breakdown with { ManagedBufferBytes = breakdown.ManagedBufferBytes + _readback.ManagedBytes };
        }

        internal GpuMemoryCategoryBreakdown CaptureRenderGraphCategoryBreakdown() =>
            _sceneRenderGraph?.CaptureCategoryBreakdown() ?? default;

        private long OnDeviceOomEviction(long neededBytes)
        {
            if (_disposed || _inOomEviction)
            {
                return 0L;
            }

            _inOomEviction = true;
            try
            {
                long target = neededBytes > 0L ? neededBytes : long.MaxValue;
                var result = EvictInactiveResourcesProgressively(target, GpuMemoryTrimLevel.EmergencyOom);
                return result.ReclaimedBytes;
            }
            finally
            {
                _inOomEviction = false;
            }
        }

        private static long SaturatingAddLong(long current, long delta) =>
            delta <= 0L ? current : (current > long.MaxValue - delta ? long.MaxValue : current + delta);

        private static int SaturatingAddInt(int current, int delta) =>
            delta <= 0 ? current : (current > int.MaxValue - delta ? int.MaxValue : current + delta);

        internal (int EvictedMeshes, int EvictedTextures, long ReclaimedBytes) EvictDistantResources(
            IReadOnlySet<int> keepMeshKeys,
            IReadOnlySet<int> keepTextureKeys,
            long targetBytesToFree = 0,
            List<int>? evictedMeshKeysOut = null,
            List<int>? evictedMaterialKeysOut = null)
        {
            ArgumentNullException.ThrowIfNull(keepMeshKeys);
            ArgumentNullException.ThrowIfNull(keepTextureKeys);

            if (_disposed || _inOomEviction)
            {
                return (0, 0, 0L);
            }

            long reclaimedBytes = 0L;
            int evictedMeshes = 0;
            int evictedTextures = 0;
            using (_device.EnterContextScope())
            {
                FlushDeferredTextureAndBindlessCleanup();
                EvictDistantMeshes(keepMeshKeys, targetBytesToFree, ref reclaimedBytes, out evictedMeshes, evictedMeshKeysOut);
                EvictDistantTextures(keepMeshKeys, keepTextureKeys, targetBytesToFree, ref reclaimedBytes, out evictedTextures, evictedMaterialKeysOut);
            }

            if (evictedMeshes > 0 || evictedTextures > 0)
            {
                _shadowResourceRevision++;
                InvalidateGpuOcclusionHistory();
                InvalidateUnifiedDrawListCache();
            }

            return (evictedMeshes, evictedTextures, reclaimedBytes);
        }

        internal GpuEvictionResult EvictInactiveResourcesProgressively(
            long targetBytes,
            GpuMemoryTrimLevel level = GpuMemoryTrimLevel.Moderate)
        {
            if (_disposed || targetBytes <= 0L)
            {
                var current = EnsureResidencyManager();
                return new GpuEvictionResult(
                    ReclaimedBytes: 0L,
                    EvictedCount: 0,
                    SkippedProtectedCount: 0,
                    RemainingResidentCount: current.ResidentCount,
                    RemainingResidentBytes: current.ResidentBytes);
            }

            long reclaimedBytes = 0L;
            int evictedCount = 0;
            int skippedProtectedCount = 0;
            var manager = EnsureResidencyManager();
            bool midFrame = _inOomEviction
                || Volatile.Read(ref _activeFrameDepth) > 0
                || (_sceneRenderGraph?.IsInFrame ?? false);

            using (_device.EnterContextScope())
            {
                if (_sceneRenderGraph != null)
                {
                    var rgTrim = _sceneRenderGraph.TrimMemory(level);
                    reclaimedBytes = SaturatingAddLong(reclaimedBytes, rgTrim.ReclaimedBytes);
                    evictedCount = SaturatingAddInt(evictedCount, rgTrim.ReleasedResources);
                }

                long remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                if (remaining > 0L)
                {
                    SyncActiveTexturePins(manager);
                    List<string>? currentFrameUploadPins = _inOomEviction
                        ? PinCurrentFrameUploadedTextures(manager)
                        : null;
                    if (_inOomEviction)
                    {
                        currentFrameUploadPins ??= new List<string>(8);
                        PinCurrentFrameUploadedMeshes(manager, currentFrameUploadPins);
                    }
                    try
                    {
                        var residencyResult = manager.EvictProgressively(remaining, level);
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, residencyResult.ReclaimedBytes);
                        evictedCount = SaturatingAddInt(evictedCount, residencyResult.EvictedCount);
                        skippedProtectedCount = SaturatingAddInt(skippedProtectedCount, residencyResult.SkippedProtectedCount);
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }
                    finally
                    {
                        if (currentFrameUploadPins != null)
                        {
                            ReleaseTemporaryPins(manager, currentFrameUploadPins);
                        }
                    }
                }

                if (!midFrame && remaining > 0L && level >= GpuMemoryTrimLevel.Moderate)
                {
                    if (_probeAtlas != null && _probeAtlas.Texture.Image.IsValid)
                    {
                        long atlasBytes = _probeAtlas.EstimatedBytes;
                        InvalidateProbeAtlas();
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, atlasBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }

                    if (remaining > 0L && (_litSsrTargets != null || _ssrDepthLevels != null))
                    {
                        long ssrBytes = EstimateLitSsrTargetBytes();
                        ReleaseLitSsrTargets();
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, ssrBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }

                    if (remaining > 0L && _subsurfaceTargets != null)
                    {
                        long sssBytes = (long)_subsurfaceWidth * _subsurfaceHeight * 12L;
                        ReleaseSubsurfaceTargets();
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, sssBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }

                    if (remaining > 0L && _highlightMask.IsValid)
                    {
                        long hlBytes = (long)_highlightWidth * _highlightHeight * 4L;
                        ReleaseHighlightPlusResources();
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, hlBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }

                    if (remaining > 0L && (_planarReflColor.IsValid || _planarReflDepth.IsValid || _planarGbuffer0.IsValid || _planarGammaTarget.IsValid))
                    {
                        long planarBytes = EstimatePlanarReflectionTargetBytes();
                        ReleasePlanarReflectionTargets();
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, planarBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }
                }

                if (!midFrame && remaining > 0L && level >= GpuMemoryTrimLevel.Aggressive)
                {
                    if (_volumetricFogFroxel3D.IsValid)
                    {
                        long froxelBytes = (long)VolumetricFogGridW * VolumetricFogGridH * VolumetricFogGridD * 8L;
                        int densityCount = (_fogDensityA.IsValid ? 1 : 0) + (_fogDensityB.IsValid ? 1 : 0);
                        ReleaseFogDensityTargets();
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, froxelBytes * densityCount);
                        evictedCount += densityCount;
                        ReleaseTexture(_volumetricFogFroxel3D);
                        _volumetricFogFroxel3D = default;
                        _volumetricFroxelHistoryValid = false;
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, froxelBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }

                    if (remaining > 0L && _bloomMipCount > 0)
                    {
                        long bloomBytes = EstimateBloomPyramidBytes();
                        ReleaseHdrpBloomPyramid();
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, bloomBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }

                    if (remaining > 0L && (_hdrpAo.Output.IsValid || _urpAo.Output.IsValid))
                    {
                        long aoBytes = _hdrpAo.LogicalBytes + _urpAo.LogicalBytes;
                        ReleaseAmbientOcclusionTargets();
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, aoBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }

                    if (remaining > 0L && _screenSpaceShadowTarget.IsValid)
                    {
                        long sssBytes = (long)_screenSpaceShadowWidth * _screenSpaceShadowHeight;
                        ReleaseTexture(_screenSpaceShadowTarget);
                        _screenSpaceShadowTarget = default;
                        _screenSpaceShadowWidth = 0;
                        _screenSpaceShadowHeight = 0;
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, sssBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }

                    if (remaining > 0L && (_hdrpColorPyramid.IsValid || _hdrpColorPyramidArray.IsValid
                        || _hdrpDepthPyramid.IsValid || _hdrpDepthPyramidArray.IsValid
                        || _hdrpNormalBuffer.IsValid || _hdrpNormalBufferArray.IsValid
                        || _hdrpMotionVectorsTexture.IsValid || _hdrpMotionVectorsArray.IsValid))
                    {
                        long auxBytes = EstimateHdrpAuxiliaryTargetBytes();
                        ReleaseHdrpAuxiliaryRenderTargets();
                        reclaimedBytes = SaturatingAddLong(reclaimedBytes, auxBytes);
                        evictedCount++;
                        remaining = Math.Max(0L, targetBytes - reclaimedBytes);
                    }
                }

                if (!midFrame && (remaining > 0L || level >= GpuMemoryTrimLevel.Aggressive))
                {
                    var cullTrim = TrimGpuCullBuffers(level);
                    reclaimedBytes = SaturatingAddLong(reclaimedBytes, cullTrim.ReclaimedBytes);
                    evictedCount = SaturatingAddInt(evictedCount, cullTrim.ReleasedResources);

                    var sbTrim = TrimDynamicStructuredBuffers(level);
                    reclaimedBytes = SaturatingAddLong(reclaimedBytes, sbTrim.ReclaimedBytes);
                    evictedCount = SaturatingAddInt(evictedCount, sbTrim.ReleasedResources);

                    var ringTrim = TrimCbRingBuffer(level);
                    reclaimedBytes = SaturatingAddLong(reclaimedBytes, ringTrim.ReclaimedBytes);
                    evictedCount = SaturatingAddInt(evictedCount, ringTrim.ReleasedResources);
                }

                var deviceTrim = _device.TrimUnusedMemory(level);
                reclaimedBytes = SaturatingAddLong(reclaimedBytes, deviceTrim.ReclaimedBytes);
                evictedCount = SaturatingAddInt(
                    evictedCount,
                    SaturatingAddInt(deviceTrim.ReleasedResources, deviceTrim.DrainedRetiredResources));
            }

            return new GpuEvictionResult(
                ReclaimedBytes: reclaimedBytes,
                EvictedCount: evictedCount,
                SkippedProtectedCount: skippedProtectedCount,
                RemainingResidentCount: manager.ResidentCount,
                RemainingResidentBytes: manager.ResidentBytes);
        }

        private long EstimateLitSsrTargetBytes()
        {
            long total = 0L;
            if (_litSsrTargets != null)
            {
                for (int i = 0; i < _litSsrTargets.Length && i + 1 < LitSsrFormats.Length; i++)
                {
                    if (_litSsrTargets[i].IsValid)
                    {
                        total += PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(
                            Math.Max(1, _ssrWidth),
                            Math.Max(1, _ssrHeight),
                            LitSsrFormats[i + 1],
                            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                    }
                }
            }
            if (_ssrDepthLevels != null)
            {
                int w = Math.Max(1, _ssrWidth);
                int h = Math.Max(1, _ssrHeight);
                for (int i = 0; i < _ssrDepthLevels.Length; i++)
                {
                    w = (w + 1) / 2;
                    h = (h + 1) / 2;
                    if (_ssrDepthLevels[i].IsValid)
                    {
                        total += (long)w * h * 4L;
                    }
                }
            }
            return total;
        }

        private long EstimatePlanarReflectionTargetBytes()
        {
            if (_planarReflSize <= 0)
            {
                return 0L;
            }
            long total = 0L;
            if (_planarReflColor.IsValid)
            {
                total += PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(
                    _planarReflSize,
                    _planarReflSize,
                    PreviewTextureFormat.Rgba16Float,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    GenerateMips: _planarHasMips));
            }
            if (_planarReflDepth.IsValid)
            {
                total += PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(
                    _planarReflSize,
                    _planarReflSize,
                    PreviewTextureFormat.Depth32Float,
                    PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource,
                    IncludeStencil: _planarReflHasStencil));
            }
            if (_planarGbuffer0.IsValid && _planarGbufferSize > 0)
            {
                var usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource;
                for (int i = 0; i < SceneGBufferFormats.Length; i++)
                {
                    total += PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(_planarGbufferSize, _planarGbufferSize, SceneGBufferFormats[i], usage));
                }
                if (_planarHdrpLightLayer.IsValid)
                {
                    total += PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(_planarGbufferSize, _planarGbufferSize, PreviewTextureFormat.Rgba8Unorm, usage));
                }
            }
            if (_planarGammaTarget.IsValid && _planarGammaSize > 0)
            {
                total += PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(
                    _planarGammaSize, _planarGammaSize, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            }
            return total;
        }

        private long EstimateBloomPyramidBytes()
        {
            long total = 0L;
            for (int i = 0; i < _bloomMipCount; i++)
            {
                long mipBytes = (long)_hdrpBloomWidths[i] * _hdrpBloomHeights[i] * 8L;
                if (_hdrpBloomDown[i].IsValid)
                {
                    total += mipBytes;
                }
                if (i < _bloomMipCount - 1 && _hdrpBloomUp[i].IsValid)
                {
                    total += mipBytes;
                }
            }
            return total;
        }

        internal OpenGlContextCapabilities? OpenGlCapabilities => (_device as OpenGlPreviewDevice)?.ContextCapabilities;
        internal string? Direct3D12Diagnostics => (_device as D3D12PreviewDevice)?.Diagnostics;

        public long DeviceAdapterLuid => _device switch
        {
            D3D11PreviewDevice d3d11 => d3d11.AdapterLuid,
            D3D12PreviewDevice d3d12 => d3d12.AdapterLuid,
            OpenGlPreviewDevice gl => gl.ContextCapabilities.AdapterLuid,
            VulkanPreviewDevice { ZeroCopyCapabilities.DeviceLuidValid: true } vk => vk.ZeroCopyCapabilities.DeviceLuid,
            _ => 0L
        };

        internal SceneFrameReadback FrameReadback => _readback;

        internal System.Threading.Tasks.Task<SceneFrameReadback.Image> CaptureNextPresentation() =>
            _readback.RequestCapture();

        public int MaterialCount => _materialCount;

        public int MeshCount => _meshCount;

        public int CachedTextureCount => _sharedTextures.Count + (_terrainLayers?.Values.Count(static layer => layer.Layer == 0) ?? 0);

        public int CachedPipelineCount => _pipelines.Count;

        internal int SharedPerFrameBufferCount => _sharedPerFrameBuffers.Count;

        internal int SharedPerDrawBaseCount => _sharedPerDrawBuffers.Values.Sum(static list => list.Count);

        internal int SharedShadowLayerGroupCount => _sharedShadowLayerGroups.Count;

        internal int SharedFrameValuesCacheCount => _sharedFrameValues.Count;

        internal int TotalOwnedMaterialConstantBufferCount
        {
            get
            {
                int total = 0;
                for (int s = 0; s < _materialSlotHighWater; s++)
                {
                    if (_denseMaterials[s] is { } mat)
                    {
                        total += mat.OwnedConstantBuffers.Count;
                    }
                }
                return total;
            }
        }

        private void ReleaseBuffer(GpuBufferHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroyBuffer(handle);
            }
        }

        private void ReleaseTexture(GpuTextureHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroyTexture(handle);
            }
        }

        private void ReleaseSampler(GpuSamplerHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroySampler(handle);
            }
        }

        private void ReleaseGraphicsPipeline(GpuGraphicsPipelineHandle handle)
        {
            if (handle.IsValid)
            {
                _pipelineRoutes.Remove(handle);
                _device.DestroyGraphicsPipeline(handle);
            }
        }

        private void ReleaseComputePipeline(GpuComputePipelineHandle handle)
        {
            if (handle.IsValid)
            {
                _device.DestroyComputePipeline(handle);
            }
        }

        /// <summary>
        /// Releases 100% of scene-scoped GPU and CPU-mirror resources (meshes, materials, textures,
        /// terrain layers, lightmaps, reflection probes, skybox, decal projectors, scene-compiled
        /// pipelines, per-scene buffers, walk avatar geometry, shadow caches, and occlusion history)
        /// while keeping the underlying graphics device, pipeline cache, builtin pipelines, viewport
        /// targets, constant-buffer ring, and shared present slots warm for instant scene switching.
        /// </summary>
        internal void ResetScene()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _residentTextureStubs.Clear();
            InvalidateUnifiedDrawListCache();

            using (_device.EnterContextScope())
            {
                if (_device is D3D11PreviewDevice d3d11)
                {
                    d3d11.ResetDeviceBindingsFull();
                }
                else
                {
                    _device.ClearBindings();
                }

                for (int s = 0; s < _meshSlotHighWater; s++)
                {
                    if (_denseMeshOccupied[s])
                    {
                        ReleaseSceneMesh(in _denseMeshes[s]);
                    }
                }
                Array.Clear(_denseMeshes, 0, _meshSlotHighWater);
                Array.Clear(_denseMeshOccupied, 0, _meshSlotHighWater);
                Array.Fill(_meshDirectSlots, -1);
                _meshOverflowSlots.Clear();
                _freeMeshSlots.Clear();
                _meshSlotHighWater = 0;
                _meshCount = 0;
                ResetMeshResidencyState();

                for (int s = 0; s < _materialSlotHighWater; s++)
                {
                    if (_denseMaterials[s] is { } material)
                    {
                        foreach (var cb in material.OwnedConstantBuffers)
                        {
                            ReleaseBuffer(cb);
                        }
                    }
                }
                Array.Clear(_denseMaterials, 0, _materialSlotHighWater);
                Array.Fill(_materialDirectSlots, -1);
                _materialOverflowSlots.Clear();
                _freeMaterialSlots.Clear();
                _materialSlotHighWater = 0;
                _materialCount = 0;
                _stencilMaterialCount = 0;
                _linearMaterials = false;

                List<PipelineCacheKey>? scenePipelineKeys = null;
                foreach (var (pipeKey, pipeline) in _pipelines)
                {
                    if (_deviceLifetimePipelineKeys.Contains(pipeKey))
                    {
                        continue;
                    }
                    if (pipeline.IsValid)
                    {
                        _pipelineRoutes.Remove(pipeline);
                        _device.DestroyGraphicsPipeline(pipeline);
                    }
                    (scenePipelineKeys ??= new List<PipelineCacheKey>()).Add(pipeKey);
                }
                if (scenePipelineKeys != null)
                {
                    for (int i = 0; i < scenePipelineKeys.Count; i++)
                    {
                        _pipelines.Remove(scenePipelineKeys[i]);
                    }
                }
                _pipelineSortIds.Clear();
                _nextPipelineSortId = 1;
                _passes.Clear();
                _depthPassMeta.Clear();
                _expandedInstancedStages.Clear();
                _expandedInstancedPasses.Clear();
                _opaquePipelines.Clear();
                _singlePassHdrpGBufferPipelines.Clear();
                _transparentPipelines.Clear();
                _depthOnlyPipelines.Clear();
                _forwardAddPipelines.Clear();

                if (_skyboxMaterial != null)
                {
                    foreach (var cb in _skyboxMaterial.OwnedConstantBuffers)
                    {
                        ReleaseBuffer(cb);
                    }
                    _skyboxMaterial = null;
                }
                InvalidateProbeAtlas();
                ReleaseTexture(_skyboxRawCubemap);
                ReleaseTexture(_bakedSkyboxCubemap);
                _skyboxRawCubemap = default;
                _bakedSkyboxCubemap = default;
                _skyboxCubemapBaked = false;
                _bakedSkyboxGeneration = -1;
                _customEnvReflection = null;
                _defaultEnvSpecCube = default;
                foreach (var pipeline in _skyboxPipelines.Values)
                {
                    ReleaseGraphicsPipeline(pipeline);
                }
                _skyboxPipelines.Clear();
                _reflectionProbes.Clear();
                _planarReflectionProbes.Clear();
                _autoPlanarReflectionProbes.Clear();
                _adaptiveProbeVolume = null;
                _adaptiveProbeVolumeGeneration++;
                _hdrpProbeInfos = [];
                _lightmaps.Clear();
                _hasSceneShadowmask = false;
                ResetEnvironmentGiState();

                ResetFallbackPbrSceneState();
                _fallbackFrameCbDirty = true;
                _fallbackFrameCbSyncedSeq = -1;
                ResetWalkAvatarSceneState();
                ResetShadowSceneState();
                ResetGpuCullingSceneBuffers();
                ReleasePickTargets();
                ReleaseHdrpDBuffer();
                ResetHdrpSceneState();
                ResetHdrpPostFxSceneState();
                ReleaseHdrpPostFxTargets();
                ResetAutoExposureHistory();
                InvalidateGpuOcclusionHistory();
                SetHdrpWaterSurface(null);
                DisposeUrpFeatureAndForwardPlusResources();
                NotifySceneSwap();
                DisposeTemporalAndEffectsResources();
                _readback.Clear();
                if (_device is D3D11PreviewDevice d3d11Readback)
                {
                    d3d11Readback.ReleaseReadback();
                }
                else
                {
                    _device.ReleaseReadback();
                }

                foreach (var entry in _dynamicAdditionalLightsByStride.Values)
                {
                    _structuredBufferHysteresis.Remove(entry.Handle.Id);
                    ReleaseBuffer(entry.Handle);
                }
                _dynamicAdditionalLightsByStride.Clear();
                if (_dynamicForwardPlusZBinSb.IsValid)
                {
                    _structuredBufferHysteresis.Remove(_dynamicForwardPlusZBinSb.Id);
                }
                ReleaseBuffer(_dynamicForwardPlusZBinSb);
                _dynamicForwardPlusZBinSb = default;
                _dynamicForwardPlusZBinSbByteLen = 0;
                if (_dynamicForwardPlusTileSb.IsValid)
                {
                    _structuredBufferHysteresis.Remove(_dynamicForwardPlusTileSb.Id);
                }
                ReleaseBuffer(_dynamicForwardPlusTileSb);
                _dynamicForwardPlusTileSb = default;
                _dynamicForwardPlusTileSbByteLen = 0;

                foreach (var sharedCb in _sharedPerFrameBuffers.Values)
                {
                    ReleaseBuffer(sharedCb.GpuBuffer);
                }
                _sharedPerFrameBuffers.Clear();
                foreach (var bucket in _sharedPerDrawBuffers.Values)
                {
                    for (int i = 0; i < bucket.Count; i++)
                    {
                        ReleaseBuffer(bucket[i].GpuBuffer);
                    }
                }
                _sharedPerDrawBuffers.Clear();
                foreach (var slGroup in _sharedShadowLayerGroups.Values)
                {
                    foreach (var variant in slGroup.Variants.Values)
                    {
                        ReleaseBuffer(variant.GpuBuffer);
                    }
                }
                _sharedShadowLayerGroups.Clear();
                foreach (var dynCb in _sharedDynamicPerDrawBuffers.Values)
                {
                    ReleaseBuffer(dynCb);
                }
                _sharedDynamicPerDrawBuffers.Clear();
                foreach (var staticCb in _sharedStaticConstantBuffers.Values)
                {
                    ReleaseBuffer(staticCb);
                }
                _sharedStaticConstantBuffers.Clear();
                foreach (var sb in _namedStructuredBuffers.Values)
                {
                    ReleaseBuffer(sb);
                }
                _namedStructuredBuffers.Clear();
                foreach (var sb in _defaultStructuredBuffers.Values)
                {
                    ReleaseBuffer(sb);
                }
                _defaultStructuredBuffers.Clear();

                foreach (var gpu in _sharedTextures.Values)
                {
                    ReleaseTexture(gpu.Image);
                    ReleaseSampler(gpu.Sampler);
                }
                _sharedTextures.Clear();
                FlushDeferredTextureAndBindlessCleanup(forceRelease: true);
                ResetTextureResidencyState();
                _residencyManager = new GpuResidencyManager();
                _texturesByReference.Clear();
                _textureRefKeys.Clear();
                _residentTextureStubs.Clear();
                if (_terrainLayers != null)
                {
                    foreach (var layer in _terrainLayers.Values)
                    {
                        if (layer.Layer == 0)
                        {
                            ReleaseTexture(layer.Array.Image);
                            ReleaseSampler(layer.Array.Sampler);
                        }
                    }
                    _terrainLayers.Clear();
                }

                _hdrpLtcLutImage = default;
                _hdrpFgdLutImage = default;
                _hdrpCharlieFgdLutImage = default;
                _decalInputs.Clear();
                _frameTargets.ReleaseDecalTargets();
                _decalTargets.Clear();
                _specCubeMipCache.Clear();

                _sharedFrameValues.Clear();
                _probeFrameValuesScratch.Clear();
                _sharedShadowCasterFrameValues.Clear();
                _perObjectLightIndicesCache.Clear();
                ClearFrameLighting();
                _cachedAdditionalLightsSource = null;
                _cachedAdditionalLightsProbeCount = -1;
                _cachedAdditionalLightsClusterCamera = null;
                _cachedAdditionalLightsClusterAtlas = null;
                _cachedPackedAdditionalLinear = null;
                _cachedPackedAdditionalGamma = null;
                _packedAdditionalGeneration++;
                _dynamicForwardPlusUploadedGeneration = -1;
                _dynamicForwardPlusUploadedPacked = null;
                _dynamicForwardPlus4UploadedGeneration = -1;
                _dynamicForwardPlus4UploadedPacked = null;

                _advancedPostFxStack = null;
                _advancedPostFxOverride = null;
                _hasLastFrameTime = false;
                _hasPrevFrameViewProj = false;
                _lastDeferredGBufferLayout = DeferredGBufferLayout.None;
                _preTonemapHdrReady = false;
                _diagnosticPostFxBuffer = Scene3DPostFxDiagnosticBuffer.None;
                _warnedMissingDepthNormals = false;
                ReleaseDiagnosticResources();
                ReleaseHighlightPlusResources();
                ResetParticleGpuResources(releasePipelines: false);
                ResetUiGpuResources(releasePipelines: false);
                SetSortingLayerRegistry(null);

                for (int i = 0; i < _renderedSetRing.Length; i++)
                {
                    _renderedSetRing[i].Reset();
                }
                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _builtinDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _opaqueGammaScratch.Clear();
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();
                _forwardAddSortScratch.Clear();
                _defaultSpotCookieTex = default;
                _defaultPointLightLutTex = default;
                _builtinDepthNormalsFallbackTex = default;
                _urpDeferredBatchScratch.Clear();
                _urpPostDeferredAddScratch.Clear();
                _urpDBufferMeshDecalsScratch.Clear();
                _urpGBufferMeshDecalsScratch.Clear();
                _urpScreenSpaceMeshDecalsScratch.Clear();
                _urpEmissiveMeshDecalsScratch.Clear();
                _sortedUrpFeaturesScratch.Clear();
                _warnedPassErrors.Clear();

                _device.TrimUnusedMemory(GpuMemoryTrimLevel.Moderate);
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _device.RegisterOomEvictionCallback(null);
            _oomEvictionRegistered = false;
            _residentTextureStubs.Clear();
            try
            {
                using (_device is D3D12PreviewDevice d3d12 ? d3d12.EnterSceneReleaseScope() : _device.EnterContextScope())
                {
                    _gpuProfiler?.Dispose();
                    _presentTargets.Dispose();
                    DisposeShadowResources();
                    DisposeEnvironmentResources();
                    DisposeFallbackPbrResources();
                    DisposeWalkAvatarResources();
                    ResetParticleGpuResources(releasePipelines: true);
                    ResetUiGpuResources(releasePipelines: true);
                    SetSortingLayerRegistry(null);
                    DisposePickResources();
                    _preTonemapHdrReady = false;
                    _diagnosticPostFxBuffer = Scene3DPostFxDiagnosticBuffer.None;
                    _warnedMissingDepthNormals = false;
                    ReleaseDiagnosticResources();
                    ReleaseHighlightPlusResources();
                    DisposeGpuCullingResources();
                    ReleaseGBufferTargets();
                    ReleaseHdrpDBuffer();
                    ReleaseBuffer(_gbufferResolveCb);
                    ReleaseBuffer(_urpGbufferResolveCb);
                    ReleaseTexture(_builtinDeferredLightsTex);
                    _builtinDeferredLightsTex = default;
                    _builtinDeferredLightsTexHeight = 0;
                    _builtinDeferredLightsScratch = Array.Empty<NumericsVector4>();
                    _defaultSpotCookieTex = default;
                    _defaultPointLightLutTex = default;
                    _builtinDepthNormalsFallbackTex = default;
                    ReleaseBuffer(_builtinGbufferResolveCb);
                    ReleaseBuffer(_hdrpResolveCb);
                    ReleaseBuffer(_hdrpLightBuffer);
                    ReleaseBuffer(_hdrpTileBuffer);
                    ReleaseHdrpDirectionalLights();
                    DisposeHdrpShadowAndDecalProjectorResources();
                    DisposeHdrpSkyAndPostResources();
                    _hdrpLtcLutImage = default;
                    _hdrpFgdLutImage = default;
                    _hdrpCharlieFgdLutImage = default;
                    ReleaseSampler(_gbufferResolveSampler);
                    ReleaseSampler(_urpGbufferResolveSampler);
                    foreach (var pipeline in _pipelines.Values)
                        ReleaseGraphicsPipeline(pipeline);
                    ReleaseGraphicsPipeline(_skyPipeline);
                    ReleaseGraphicsPipeline(_skyDepthPipeline);
                    ReleaseGraphicsPipeline(_gbufferResolvePipeline);
                    ReleaseGraphicsPipeline(_builtinGbufferResolvePipeline);
                    ReleaseGraphicsPipeline(_urpGbufferResolvePipeline);
                    ReleaseGraphicsPipeline(_hdrpResolvePipeline);

                    foreach (var entry in _dynamicAdditionalLightsByStride.Values)
                    {
                        ReleaseBuffer(entry.Handle);
                    }
                    ReleaseBuffer(_dynamicForwardPlusZBinSb);
                    ReleaseBuffer(_dynamicForwardPlusTileSb);
                    DisposeUrpFeatureAndForwardPlusResources();
                    ReleaseBuffer(_skyVertexBuffer);
                    ReleaseBuffer(_skyIndexBuffer);
                    ReleaseBuffer(_skyConstantBuffer);

                    foreach (var gpu in _sharedTextures.Values)
                    {
                        ReleaseTexture(gpu.Image);
                        ReleaseSampler(gpu.Sampler);
                    }
                    if (_terrainLayers != null)
                        foreach (var layer in _terrainLayers.Values)
                            if (layer.Layer == 0)
                            {
                                ReleaseTexture(layer.Array.Image);
                                ReleaseSampler(layer.Array.Sampler);
                            }
                    ReleaseBuffer(_defaultVertexStreamBuffer);
                    _defaultVertexStreamBuffer = default;
                    ReleaseBuffer(_cbRingBuffer);
                    _cbRingBuffer = default;
                    _cbRingOffset = 0;
                    _cbRingCapacity = 0;
                    _cbRingAllocatedBytes = 0;
                    for (int s = 0; s < _meshSlotHighWater; s++)
                    {
                        if (_denseMeshOccupied[s])
                        {
                            ReleaseSceneMesh(in _denseMeshes[s]);
                        }
                    }
                    for (int s = 0; s < _materialSlotHighWater; s++)
                    {
                        if (_denseMaterials[s] is { } material)
                        {
                            foreach (var cb in material.OwnedConstantBuffers)
                            {
                                ReleaseBuffer(cb);
                            }
                        }
                    }
                    foreach (var sharedCb in _sharedPerFrameBuffers.Values)
                    {
                        ReleaseBuffer(sharedCb.GpuBuffer);
                    }
                    foreach (var bucket in _sharedPerDrawBuffers.Values)
                    {
                        for (int i = 0; i < bucket.Count; i++)
                        {
                            ReleaseBuffer(bucket[i].GpuBuffer);
                        }
                    }
                    foreach (var slGroup in _sharedShadowLayerGroups.Values)
                    {
                        foreach (var variant in slGroup.Variants.Values)
                        {
                            ReleaseBuffer(variant.GpuBuffer);
                        }
                    }
                    foreach (var dynCb in _sharedDynamicPerDrawBuffers.Values)
                    {
                        ReleaseBuffer(dynCb);
                    }
                    foreach (var staticCb in _sharedStaticConstantBuffers.Values)
                    {
                        ReleaseBuffer(staticCb);
                    }
                    foreach (var sb in _namedStructuredBuffers.Values)
                    {
                        ReleaseBuffer(sb);
                    }
                    foreach (var sb in _defaultStructuredBuffers.Values)
                    {
                        ReleaseBuffer(sb);
                    }
                    foreach (var sampler in _inlineSamplers.Values)
                    {
                        ReleaseSampler(sampler);
                    }
                    FlushDeferredTextureAndBindlessCleanup(forceRelease: true);
                    _frameTargets.Dispose();
                }
            }
            finally
            {
                _residentTextureStubs.Clear();
                _terrainLayers?.Clear();
                _sharedTextures.Clear();
                ResetTextureResidencyState();
                InvalidateUnifiedDrawListCache();
                _residencyManager = null;
                _structuredBufferHysteresis.Clear();
                _texturesByReference.Clear();
                _textureRefKeys.Clear();
                Array.Clear(_denseMaterials, 0, _materialSlotHighWater);
                Array.Fill(_materialDirectSlots, -1);
                _materialOverflowSlots.Clear();
                _freeMaterialSlots.Clear();
                _materialSlotHighWater = 0;
                _materialCount = 0;
                _stencilMaterialCount = 0;
                Array.Clear(_denseMeshes, 0, _meshSlotHighWater);
                Array.Clear(_denseMeshOccupied, 0, _meshSlotHighWater);
                Array.Fill(_meshDirectSlots, -1);
                _meshOverflowSlots.Clear();
                _freeMeshSlots.Clear();
                _meshSlotHighWater = 0;
                _meshCount = 0;
                ResetMeshResidencyState();
                for (int i = 0; i < _renderedSetRing.Length; i++)
                {
                    _renderedSetRing[i].Reset();
                }
                _readback.Clear();
                _instancedFallbackPackScratch = null;
                _opaqueSortEntriesA = Array.Empty<OpaqueDrawSortEntry>();
                _opaqueSortEntriesB = Array.Empty<OpaqueDrawSortEntry>();
                _passes.Clear();
                _depthPassMeta.Clear();
                _expandedInstancedStages.Clear();
                _expandedInstancedPasses.Clear();
                _pipelines.Clear();
                _pipelineRoutes.Clear();
                _deviceLifetimePipelineKeys.Clear();
                _pipelineSortIds.Clear();
                _opaquePipelines.Clear();
                _singlePassHdrpGBufferPipelines.Clear();
                _transparentPipelines.Clear();
                _depthOnlyPipelines.Clear();
                _forwardAddPipelines.Clear();
                _inlineSamplers.Clear();
                _sharedPerFrameBuffers.Clear();
                _sharedPerDrawBuffers.Clear();
                _sharedShadowLayerGroups.Clear();
                _sharedDynamicPerDrawBuffers.Clear();
                _sharedStaticConstantBuffers.Clear();
                _sharedFrameValues.Clear();
                _probeFrameValuesScratch.Clear();
                _sharedShadowCasterFrameValues.Clear();
                _perObjectLightIndicesCache.Clear();
                ClearFrameLighting();
                _cachedAdditionalLightsSource = null;
                _cachedAdditionalLightsProbeCount = -1;
                _cachedAdditionalLightsClusterCamera = null;
                _cachedAdditionalLightsClusterAtlas = null;
                _cachedPackedAdditionalLinear = null;
                _cachedPackedAdditionalGamma = null;
                _packedAdditionalGeneration++;
                _dynamicForwardPlusUploadedGeneration = -1;
                _dynamicForwardPlusUploadedPacked = null;
                _dynamicForwardPlus4UploadedGeneration = -1;
                _dynamicForwardPlus4UploadedPacked = null;
                _namedStructuredBuffers.Clear();
                _defaultStructuredBuffers.Clear();
                _decalTargets.Clear();
                _visibleScratch.Clear();
                _opaqueScratch.Clear();
                _opaqueLinearScratch.Clear();
                _opaqueDeferredScratch.Clear();
                _builtinDeferredScratch.Clear();
                _hdrpDeferredScratch.Clear();
                _opaqueGammaScratch.Clear();
                _dynamicAdditionalLightsByStride.Clear();
                _gbufferResolveCb = default;
                _gbufferResolvePipeline = default;
                _hdrpResolvePipeline = default;
                _skyPipeline = default;
                _skyDepthPipeline = default;
                _urpGbufferResolveCb = default;
                _urpGbufferResolvePipeline = default;
                _urpGbufferResolveSampler = default;
                _urpGbufferResolveInitialized = false;
                _urpDeferredBatchScratch.Clear();
                _builtinGbufferResolveCb = default;
                _builtinGbufferResolvePipeline = default;
                _gbufferResolveSampler = default;
                _gbufferResolveInitialized = false;
                _transparentScratch.Clear();
                _drawnTransparentsScratch.Clear();
                _drawnUnblendedTransparentsScratch.Clear();
                _drawnBlendedTransparentsScratch.Clear();
                _forwardAddSortScratch.Clear();
                _warnedPassErrors.Clear();
                _device.Dispose();
            }
        }
    }
}
