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

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        public long DeviceAdapterLuid => _device is D3D11PreviewDevice d3d11 ? d3d11.AdapterLuid : 0L;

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

                foreach (var pipeline in _pipelines.Values)
                {
                    if (pipeline.IsValid)
                    {
                        _device.DestroyGraphicsPipeline(pipeline);
                    }
                }
                _pipelines.Clear();
                _pipelineSortIds.Clear();
                _nextPipelineSortId = 1;
                _passes.Clear();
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

                ResetFallbackPbrSceneState();
                ResetWalkAvatarSceneState();
                ResetShadowSceneState();
                ResetGpuCullingSceneBuffers();
                ReleasePickTargets();
                ReleaseHdrpDBuffer();
                ResetHdrpSceneState();
                ResetHdrpPostFxSceneState();
                ReleaseHdrpPostFxTargets();
                DisposeTemporalAndEffectsResources();
                _readback.Clear();
                if (_device is D3D11PreviewDevice d3d11Readback)
                {
                    d3d11Readback.ReleaseReadback();
                }
                else if (_device is VulkanPreviewDevice vkReadback)
                {
                    vkReadback.ReleaseReadback();
                }

                foreach (var entry in _dynamicAdditionalLightsByStride.Values)
                {
                    ReleaseBuffer(entry.Handle);
                }
                _dynamicAdditionalLightsByStride.Clear();
                ReleaseBuffer(_dynamicForwardPlusZBinSb);
                _dynamicForwardPlusZBinSb = default;
                _dynamicForwardPlusZBinSbByteLen = 0;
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
                    ReleaseBuffer(slGroup.FallbackGpuBuffer);
                }
                _sharedShadowLayerGroups.Clear();
                foreach (var dynCb in _sharedDynamicPerDrawBuffers.Values)
                {
                    ReleaseBuffer(dynCb);
                }
                _sharedDynamicPerDrawBuffers.Clear();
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
                foreach (var sampler in _inlineSamplers.Values)
                {
                    ReleaseSampler(sampler);
                }
                _inlineSamplers.Clear();

                foreach (var gpu in _sharedTextures.Values)
                {
                    ReleaseTexture(gpu.Image);
                    ReleaseSampler(gpu.Sampler);
                }
                _sharedTextures.Clear();
                _texturesByReference.Clear();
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
                _decalInputs.Clear();

                _sharedFrameValues.Clear();
                _probeFrameValuesScratch.Clear();
                _sharedShadowCasterFrameValues.Clear();
                _perObjectLightIndicesCache.Clear();
                _cachedAdditionalLightsSource = null;
                _cachedAdditionalLightsProbeCount = -1;
                _cachedAdditionalLightsClusterCamera = null;
                _cachedAdditionalLightsClusterAtlas = null;
                _cachedPackedAdditionalLinear = null;

                _advancedPostFxStack = null;
                _advancedPostFxOverride = null;
                _hasLastFrameTime = false;
                _hasPrevFrameViewProj = false;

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
                _forwardAddLightsScratch.Clear();
                _urpDeferredBatchScratch.Clear();
                _warnedPassErrors.Clear();

                if (_device is VulkanPreviewDevice vkDevice)
                {
                    vkDevice.TrimUnusedMemory();
                }
            }
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _residentTextureStubs.Clear();
            try
            {
                using (_device.EnterContextScope())
                {
                    _gpuProfiler?.Dispose();
                    _presentTargets.Dispose();
                    DisposeShadowResources();
                    DisposeEnvironmentResources();
                    DisposeFallbackPbrResources();
                    DisposeWalkAvatarResources();
                    DisposePickResources();
                    DisposeGpuCullingResources();
                    ReleaseGBufferTargets();
                    ReleaseHdrpDBuffer();
                    ReleaseBuffer(_gbufferResolveCb);
                    ReleaseBuffer(_urpGbufferResolveCb);
                    ReleaseBuffer(_builtinGbufferResolveCb);
                    ReleaseBuffer(_hdrpResolveCb);
                    ReleaseBuffer(_hdrpLightBuffer);
                    ReleaseBuffer(_hdrpTileBuffer);
                    ReleaseHdrpDirectionalLights();
                    DisposeHdrpShadowAndDecalProjectorResources();
                    DisposeHdrpSkyAndPostResources();
                    _hdrpLtcLutImage = default;
                    _hdrpFgdLutImage = default;
                    ReleaseSampler(_gbufferResolveSampler);
                    ReleaseSampler(_urpGbufferResolveSampler);
                    foreach (var pipeline in _pipelines.Values)
                        ReleaseGraphicsPipeline(pipeline);
                    foreach (var pipeline in _opaquePipelines.Values)
                        ReleaseGraphicsPipeline(pipeline);
                    foreach (var pipeline in _singlePassHdrpGBufferPipelines.Values)
                        ReleaseGraphicsPipeline(pipeline);
                    foreach (var pipeline in _transparentPipelines.Values)
                        ReleaseGraphicsPipeline(pipeline);
                    foreach (var pipeline in _depthOnlyPipelines.Values)
                        ReleaseGraphicsPipeline(pipeline);
                    foreach (var pipeline in _forwardAddPipelines.Values)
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
                        ReleaseBuffer(slGroup.FallbackGpuBuffer);
                    }
                    foreach (var dynCb in _sharedDynamicPerDrawBuffers.Values)
                    {
                        ReleaseBuffer(dynCb);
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
                    _frameTargets.Dispose();
                }
            }
            finally
            {
                _residentTextureStubs.Clear();
                _terrainLayers?.Clear();
                _sharedTextures.Clear();
                _texturesByReference.Clear();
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
                for (int i = 0; i < _renderedSetRing.Length; i++)
                {
                    _renderedSetRing[i].Reset();
                }
                _readback.Clear();
                _instancedFallbackPackScratch = null;
                _sortEntriesA = Array.Empty<DrawSortEntry>();
                _sortEntriesB = Array.Empty<DrawSortEntry>();
                _passes.Clear();
                _expandedInstancedStages.Clear();
                _expandedInstancedPasses.Clear();
                _pipelines.Clear();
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
                _sharedFrameValues.Clear();
                _probeFrameValuesScratch.Clear();
                _sharedShadowCasterFrameValues.Clear();
                _perObjectLightIndicesCache.Clear();
                _cachedAdditionalLightsSource = null;
                _cachedAdditionalLightsProbeCount = -1;
                _cachedPackedAdditionalLinear = null;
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
                _forwardAddLightsScratch.Clear();
                _warnedPassErrors.Clear();
                _device.Dispose();
            }
        }
    }
}
