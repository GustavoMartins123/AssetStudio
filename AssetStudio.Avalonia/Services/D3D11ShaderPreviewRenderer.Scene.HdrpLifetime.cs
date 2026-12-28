using System;
using System.Collections.Generic;
using System.IO;
using BitOperations = System.Numerics.BitOperations;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void DisposeHdrpSkyAndPostResources()
        {
            DisposeHdrpPostFxResources();
            DisposeHdrpAuxiliaryResources();
            ClearHdrpPrefilteredProbes();
            _hdrpSkyCubemaps.Clear();
            ReleaseTexture(_hdrpExposureTexture);
            ReleaseSampler(_hdrpPointClampSampler);
            ReleaseTexture(_hdrpSkyProcRawCube);
            ReleaseTexture(_hdrpSkyHdriRawCube);
            ReleaseTexture(_hdrpSkyCube);
            ReleaseTexture(_hdrpSkyCubeArray);
            ReleaseTexture(_hdrpStudioCube);
            ReleaseTexture(_hdrpStudioCubeArray);
            ReleaseTexture(_hdrpAmbientFallbackCube);
            ReleaseTexture(_hdrpAmbientFallbackCubeArray);
            ReleaseTexture(_hdrpSkyStripTarget);
            ReleaseBuffer(_hdrpSkyCopyCb);
            ReleaseBuffer(_hdrpSkyStripCb);
            ReleaseBuffer(_hdrpSkyBackdropCb);
            ReleaseBuffer(_hdrpCameraColorBuffer);
            ReleaseTexture(_hdrpActiveProbeCubeArray);
            ReleaseBuffer(_hdrpActiveProbesBuffer);
            ReleaseBuffer(_hdrpProbeFilterCb);
            foreach (var kernel in _hdrpProbeKernels)
                ReleaseBuffer(kernel);
            Array.Clear(_hdrpProbeKernels);
            ReleaseBuffer(_hdrpDiffusionProfilesCb);

            _hdrpExposureTexture = default;
            _hdrpPointClampSampler = default;
            _hdrpExposureLastValue = float.NaN;
            _hdrpBlackCube = default;
            _hdrpBlackCubeArray = default;
            _hdrpActiveProbeCubeArray = default;
            _hdrpProbeSlotCapacity = 0;
            _hdrpProbeSlotSource = [];
            _hdrpProbeSlotLastFrame = [];
            _hdrpProbeSelectedCube = [];
            _hdrpProbeSelectedSlot = [];
            _hdrpActiveProbesScratch = [];
            _hdrpActiveProbesBuffer = default;
            _hdrpActiveProbesBufferBytes = 0;
            ReleaseGraphicsPipeline(_hdrpProbeFilterPipeline);
            _hdrpProbeFilterPipeline = default;
            _hdrpProbeFilterCb = default;
            _hdrpMultiProbeInitialized = false;
            _hdrpProbeCandidatesScratch.Clear();
            _hdrpDiffusionProfilesCb = default;
            _hdrpDpCachedSource = null;
            _hdrpDpInitialized = false;
            _hdrpSkyProcRawCube = default;
            _hdrpSkyHdriRawCube = default;
            _hdrpSkyCube = default;
            _hdrpSkyCubeArray = default;
            _hdrpStudioCube = default;
            _hdrpStudioCubeArray = default;
            _hdrpStudioSh = default;
            _hdrpStudioBaked = false;
            _hdrpAmbientFallbackCube = default;
            _hdrpAmbientFallbackCubeArray = default;
            _hdrpAmbientFallbackBaked = false;
            _hdrpSkyStripTarget = default;
            ReleaseGraphicsPipeline(_hdrpSkyCopyPipeline);
            ReleaseGraphicsPipeline(_hdrpSkyStripPipeline);
            ReleaseGraphicsPipeline(_hdrpSkyBackdropPipeline);
            ReleaseGraphicsPipeline(_hdrpSkyBackdropDepthPipeline);
            _hdrpSkyCopyPipeline = default;
            _hdrpSkyStripPipeline = default;
            _hdrpSkyBackdropPipeline = default;
            _hdrpSkyBackdropDepthPipeline = default;
            _hdrpSkyCopyCb = default;
            _hdrpSkyStripCb = default;
            _hdrpSkyBackdropCb = default;
            _hdrpSkyResourcesInitialized = false;
            _hdrpSkyBaked = false;
            _hdrpSkyCpuFaceScratch = null;
            ReleaseGraphicsPipeline(_hdrpTonemapResolvePipeline);
            _hdrpTonemapResolvePipeline = default;
            _hdrpCameraColorBuffer = default;
            _hdrpTonemapInitialized = false;
        }

        private void ResetHdrpSceneState()
        {
            ClearHdrpPrefilteredProbes();
            _hdrpSkyCubemaps.Clear();
            ReleaseHdrpDirectionalLights();
            ReleaseBuffer(_hdrpLightBuffer);
            ReleaseBuffer(_hdrpTileBuffer);
            _hdrpLightBuffer = default;
            _hdrpLightBufferBytes = 0;
            _hdrpTileBuffer = default;
            _hdrpTileBufferBytes = 0;
            _hdrpTileLights = null;
            _hdrpTileCamera = default;

            ReleaseTexture(_hdrpActiveProbeCubeArray);
            ReleaseBuffer(_hdrpActiveProbesBuffer);
            _hdrpActiveProbeCubeArray = default;
            _hdrpProbeSlotCapacity = 0;
            Array.Clear(_hdrpProbeSlotSource);
            Array.Clear(_hdrpProbeSlotLastFrame);
            Array.Clear(_hdrpProbeSelectedCube);
            Array.Clear(_hdrpProbeSelectedSlot);
            _hdrpActiveProbesBuffer = default;
            _hdrpActiveProbesBufferBytes = 0;
            _hdrpProbeCandidatesScratch.Clear();

            _hdrpBlackCube = default;
            _hdrpBlackCubeArray = default;
            _hdrpSkyBaked = false;
            _hdrpSkyCacheKey = default;
            _hdrpDpCachedSource = null;
            _hdrpDpInitialized = false;

            _hdrpDirShadowCached = false;
            _hdrpDirShadowDynamicHash = 0;
            _hdrpDirShadowDynamicCount = 0;
            Array.Clear(_hdrpCascadeCache);
            Array.Clear(_hdrpPunctualTileSlots);
            _hdrpShadowCastersScratch.Clear();
            _hdrpShadowCasterCache = [];
            _hdrpCasterBoundsScratch = [];
            _hdrpShadowMinsScratch = [];
            _hdrpShadowMaxsScratch = [];
            _hdrpShadowDirtyIndicesScratch = [];
            _hdrpShadowDirtyMinsScratch = [];
            _hdrpShadowDirtyMaxsScratch = [];
            _hdrpShadowLbvhCount = 0;
            _hdrpShadowLbvhHash = 0;
            ReleaseTexture(_hdrpStaticCascadeShadowAtlas);
            _hdrpStaticCascadeShadowAtlas = default;
            ReleaseTexture(_hdrpStaticPunctualShadowAtlas);
            _hdrpStaticPunctualShadowAtlas = default;
            _hdrpPunctualStaticMapValid = false;
            for (int i = 0; i < _hdrpCascadeCulledIndices.Length; i++)
            {
                _hdrpCascadeCulledIndices[i].Clear();
                _hdrpCascadeStaticIndices[i].Clear();
                _hdrpCascadeDynamicIndices[i].Clear();
            }
            for (int i = 0; i < _hdrpPunctualSphereIndices.Length; i++)
            {
                _hdrpPunctualSphereIndices[i].Clear();
            }
            _hdrpPunctualFaceIndices.Clear();
            foreach (var entry in _hdrpShadowCasterPipelines.Values)
            {
                ReleaseGraphicsPipeline(entry.Pipeline);
            }
            _hdrpShadowCasterPipelines.Clear();
            foreach (var entry in _hdrpDepthPipelines.Values)
            {
                ReleaseGraphicsPipeline(entry.Pipeline);
            }
            _hdrpDepthPipelines.Clear();
            _sharedHdrpShadowCasterFrameValues.Clear();
            _hdrpPunctualCandidatesScratch.Clear();
            _hdrpAllocatedPunctualScratch.Clear();

            _hdrpDecalProjectors = [];
            _visibleHdrpProjectorsScratch.Clear();
            _anyVisibleHdrpEmissiveProjector = false;

            _urpDecalProjectors = [];
            _visibleUrpProjectorsScratch.Clear();
            _urpDepthNormalsIndicesScratch.Clear();
            _anyVisibleUrpDBufferProjector = false;
            _anyVisibleUrpScreenSpaceProjector = false;
            _anyVisibleUrpGBufferProjector = false;
            _anyVisibleUrpEmissiveProjector = false;
            _anyVisibleUrpDBufferMeshDecal = false;
            _anyVisibleUrpGBufferMeshDecal = false;
            _anyVisibleUrpScreenSpaceMeshDecal = false;
            _anyVisibleUrpEmissiveMeshDecal = false;
            _urpDBufferDirty = false;
            ReleaseHdrpAndUrpDecalTargets();
            ReleaseHdrpAuxiliaryRenderTargets();
            ClearHdrpCustomPassTracking();
        }

        private void ReleaseHdrpAndUrpDecalTargets()
        {
            ReleaseTexture(_hdrpDecalPrepassTexture);
            _hdrpDecalPrepassTexture = default;
            _hdrpDecalPrepassWidth = 0;
            _hdrpDecalPrepassHeight = 0;
            for (int i = 0; i < _urpDBuffer.Length; i++)
            {
                ReleaseTexture(_urpDBuffer[i]);
                _urpDBuffer[i] = default;
            }
            _urpDBufferExtra = [];
            _urpDBufferWidth = 0;
            _urpDBufferHeight = 0;
            _urpDBufferCount = 0;
            _urpDBufferDirty = false;
            ReleaseTexture(_urpCameraNormalsTexture);
            ReleaseTexture(_urpRenderingLayersTexture);
            _urpCameraNormalsTexture = default;
            _urpCameraNormalsWidth = 0;
            _urpCameraNormalsHeight = 0;
            _urpRenderingLayersTexture = default;
            _urpRenderingLayersWidth = 0;
            _urpRenderingLayersHeight = 0;
        }

        private void DisposeHdrpShadowAndDecalProjectorResources()
        {
            ReleaseSampler(_hdrpShadowComparisonSampler);
            ReleaseTexture(_hdrpShadowDummyDepth);
            ReleaseTexture(_hdrpCascadeShadowAtlas);
            ReleaseTexture(_hdrpStaticCascadeShadowAtlas);
            ReleaseTexture(_hdrpPunctualShadowAtlas);
            ReleaseTexture(_hdrpStaticPunctualShadowAtlas);
            ReleaseBuffer(_hdrpDirectionalShadowDataBuffer);
            ReleaseBuffer(_hdrpDirectionalShadowDataBuffer104);
            ReleaseBuffer(_hdrpShadowDatasBuffer);
            ReleaseBuffer(_hdrpShadowDatasBuffer240);
            ReleaseHdrpAndUrpDecalTargets();
            ReleaseHdrpAuxiliaryRenderTargets();
            ClearHdrpCustomPassTracking();
            _urpDecalProjectors = [];
            _visibleUrpProjectorsScratch.Clear();
            _urpDepthNormalsIndicesScratch.Clear();
            _anyVisibleUrpDBufferProjector = false;
            _anyVisibleUrpScreenSpaceProjector = false;
            _anyVisibleUrpGBufferProjector = false;
            _anyVisibleUrpEmissiveProjector = false;
            _anyVisibleUrpDBufferMeshDecal = false;
            _anyVisibleUrpGBufferMeshDecal = false;
            _anyVisibleUrpScreenSpaceMeshDecal = false;
            _anyVisibleUrpEmissiveMeshDecal = false;
            if (_hdrpDecalCubeInitialized)
            {
                ReleaseSceneMesh(in _hdrpDecalCubeMesh);
                _hdrpDecalCubeMesh = default;
                _hdrpDecalCubeInitialized = false;
            }

            _hdrpShadowComparisonSampler = default;
            _hdrpShadowDummyDepth = default;
            ReleaseGraphicsPipeline(_hdrpShadowTileClearPipeline);
            _hdrpShadowTileClearPipeline = default;
            _hdrpCascadeShadowAtlas = default;
            _hdrpStaticCascadeShadowAtlas = default;
            _hdrpCascadeAtlasWidth = 0;
            _hdrpCascadeAtlasHeight = 0;
            _hdrpPunctualShadowAtlas = default;
            _hdrpStaticPunctualShadowAtlas = default;
            _hdrpPunctualStaticMapValid = false;
            _hdrpDirectionalShadowDataBuffer = default;
            _hdrpDirectionalShadowDataBufferBytes = 0;
            _hdrpDirectionalShadowDataBuffer104 = default;
            _hdrpDirectionalShadowDataBuffer104Bytes = 0;
            _hdrpDirShadowData104Version = -1;
            _hdrpDirShadowDataUploadedHash = 0;
            _hdrpDirShadowDataUploadedBytes = 0;
            _hdrpShadowDatasBuffer = default;
            _hdrpShadowDatasBufferBytes = 0;
            _hdrpShadowDatasBuffer240 = default;
            _hdrpShadowDatasBuffer240Bytes = 0;
            _hdrpShadowDatasSlotCount = 0;
            _hdrpShadowDatas240Version = -1;
            _hdrpShadowDatasUploadedHash = 0;
            _hdrpShadowDatasUploadedBytes = 0;
            _hdrpShadowBaseInitialized = false;
            _hdrpDirShadowCached = false;
            _hdrpDirShadowDynamicHash = 0;
            _hdrpDirShadowDynamicCount = 0;
            Array.Clear(_hdrpCascadeCache);
            Array.Clear(_hdrpPunctualTileSlots);
            _hdrpShadowCastersScratch.Clear();
            _hdrpShadowCasterCache = [];
            _hdrpCasterBoundsScratch = [];
            _hdrpShadowMinsScratch = [];
            _hdrpShadowMaxsScratch = [];
            _hdrpShadowDirtyIndicesScratch = [];
            _hdrpShadowDirtyMinsScratch = [];
            _hdrpShadowDirtyMaxsScratch = [];
            _hdrpShadowLbvhCount = 0;
            _hdrpShadowLbvhHash = 0;
            for (int i = 0; i < _hdrpCascadeCulledIndices.Length; i++)
            {
                _hdrpCascadeCulledIndices[i].Clear();
                _hdrpCascadeStaticIndices[i].Clear();
                _hdrpCascadeDynamicIndices[i].Clear();
            }
            for (int i = 0; i < _hdrpPunctualSphereIndices.Length; i++)
            {
                _hdrpPunctualSphereIndices[i].Clear();
            }
            _hdrpPunctualFaceIndices.Clear();
            foreach (var entry in _hdrpShadowCasterPipelines.Values)
            {
                ReleaseGraphicsPipeline(entry.Pipeline);
            }
            _hdrpShadowCasterPipelines.Clear();
            foreach (var entry in _hdrpDepthPipelines.Values)
            {
                ReleaseGraphicsPipeline(entry.Pipeline);
            }
            _hdrpDepthPipelines.Clear();
            _sharedHdrpShadowCasterFrameValues.Clear();
            _hdrpPunctualCandidatesScratch.Clear();
            _hdrpAllocatedPunctualScratch.Clear();
            _hdrpDecalProjectors = [];
            _visibleHdrpProjectorsScratch.Clear();
            _anyVisibleHdrpEmissiveProjector = false;
        }
    }
}
