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
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private struct PassBindState
        {
            public GpuGraphicsPipelineHandle LastPipeline;
            public byte LastStencilRef;
            public GpuBufferHandle LastVertexBuffer;
            public GpuBufferHandle LastIndexBuffer;
            public int LastIndexByteOffset;
            public PreviewVertexLayoutKind LastVertexLayout;
            public PreviewPrimitiveTopology LastTopology;
            public bool LastHasInstanceIdStream;
            public GpuBufferHandle LastInstanceIdBuffer;
            public bool HasVertexBinding;
            public CompiledPass? LastMaterialPass;
            public bool HasPipeline;
            public bool IsFallbackBound;
            public int LastFallbackMaterialKey;
            public GpuSamplerHandle LastFallbackSampler;
            public int LastLightmapIndex;
            public GpuTextureHandle LastSpecCubeImage;
            public GpuTextureHandle LastSpecCube1Image;
            public CompiledReflectionProbe? HdrpFirstProbe;
            public CompiledReflectionProbe? HdrpSecondProbe;
            public BoundCbSlots LastVsCbIds;
            public BoundCbSlots LastPsCbIds;

            public void InvalidateConstantBuffers()
            {
                LastVsCbIds = default;
                LastPsCbIds = default;
            }
        }

        private struct DrawMatrixCache
        {
            public NumericsMatrix4x4 World;
            public NumericsMatrix4x4 InverseWorld;
            public NumericsMatrix4x4 ModelView;
            public NumericsMatrix4x4 ModelViewProjection;
            public NumericsMatrix4x4 InverseTransposeModelView;
            public bool IsMirrored;
            public bool HasInverseWorld;
            public bool HasModelView;
            public bool HasModelViewProjection;
            public bool HasInverseTransposeModelView;
        }

        private sealed class SceneFrameContext
        {
            public long FrameId;
            public int Width;
            public int Height;
            public float Near;
            public float Far;
            public float Time;
            public float DeltaTime;
            public NumericsMatrix4x4 View;
            public NumericsMatrix4x4 RenderProjection;
            public NumericsMatrix4x4 UnjitteredProjection;
            public NumericsMatrix4x4 ViewProj;
            public NumericsMatrix4x4 UnjitteredViewProj;
            public NumericsMatrix4x4 InvViewProj;
            public NumericsMatrix4x4 InvUnjitteredViewProj;
            public NumericsMatrix4x4 PrevUnjitteredViewProj;
            public NumericsVector2 CurrentJitterUv;
            public NumericsVector2 PreviousJitterUv;
            public NumericsVector3 Eye;
            public Scene3DEffectiveLighting? SceneLighting;
            public IReadOnlyList<Scene3DLightInfo> ActiveAdditionalLights = Array.Empty<Scene3DLightInfo>();
            public (Scene3DHeightFogVolume? Volume, float Weight) HeightFog;
            public Scene3DShaderRenderOptions Options;

            public NumericsVector3 MainLightDirLH;
            public NumericsVector3 MainLightColorLinear;
            public NumericsVector3 MainLightColorGamma;
            public float MainLightShadowStrength;
            public bool MainLightSoftShadows;
            public float MainLightShadowBias;
            public float MainLightShadowNormalBias;

            public bool ShadowActive;
            public bool ScreenSpaceShadowReady;
            public NumericsMatrix4x4 LightView;
            public NumericsMatrix4x4 LightOrthoRev;
            public NumericsMatrix4x4 LightViewProj;
            public NumericsMatrix4x4 WorldToShadow0;
            public NumericsVector4 ShadowBiasUrp;
            public NumericsVector4 ShadowBiasBuiltIn;
            public PackedMainLightShadowUniforms PackedShadows;
            public ShadowCascadeResult MainShadowCascades;
            public bool HasMainShadowCascades;
            public PackedAdditionalLightShadowUniforms AdditionalShadows;
            public bool HasAdditionalShadows;
            public GpuTextureHandle AdditionalShadowAtlas;
            public GpuTextureHandle HdrpShadowMaskTarget;
            public GpuTextureHandle HdrpLightmapMaskTarget;
            public Scene3DLightingProvenance? LightingProvenance;

            internal static readonly PackedUrpAdditionalLights EmptyUrpLights = UrpRenderPipelineProvider.PackAdditionalLights(null);
            public PackedUrpAdditionalLights PackedAdditionalLinear = EmptyUrpLights;
            public bool HasDynamicAdditionalLights;
            public uint HdrpDirectionalLightCount;
            public bool IsHdrpScene;
            public bool UseBuiltInStandard;
            public RenderPipelineKind PipelineKind;
            public string PipelineFamilyName = string.Empty;
            public int PipelineMajorVersion;
            public int PipelineMinorVersion;
            public bool IsLightweightPipeline;
            public bool IsPostProcessingV1;
            public bool HasHdrpVolumeState;
            public EvaluatedHdrpVolumeState HdrpVolumeState;
            public float HdrpExposureMultiplier = 1f;
            public float HdrpInverseExposureMultiplier = 1f;
            public bool HasHdrpSky;
            public bool HasHdrpLightingIbl;
            public GpuTextureHandle HdrpSkyCube;
            public GpuTextureHandle HdrpSkyCubeArray;
            public GpuTextureHandle HdrpDeferredIblCube;
            public float HdrpDeferredIblMaxMip;
            public float HdrpDeferredIblIntensity;
            public uint HdrpDeferredIblLayers = 255u;
            public bool HdrpDirectionalShadowActive;
            public bool HdrpPunctualShadowActive;
            public uint HdrpCascadeShadowCount;
            public int HdrpDirectionalShadowIndex = -1;
            public NumericsVector4 HdrpCascadeShadowAtlasSize = NumericsVector4.One;
            public NumericsVector4 HdrpShadowAtlasSize = NumericsVector4.One;
            public NumericsVector3 HdrpDirectionalShadowTintLinear;
            public float HdrpDirectionalShadowDimmer;
            public float HdrpDirectionalShadowPenumbraTint;
            public bool HdrpDecalPrepassActive;
            public uint HdrpActiveProbeCount;
            public bool HasHdrpLitDraws;
            public bool HasHdrpLitLightTiles;
            public bool InstanceByMaterial;
            public bool MultiplePbrMeshes;
            public bool HdrpLitScreenActive;
            public bool HdrpLitSsr;
            public bool HdrpSubsurfaceActive;
            public int HdrpSubsurfaceSamples;
            public bool HdrpLitApv;
            public bool HdrpLitContactShadows;
            public bool HasHdrpMaterials;
            public ShaderPreviewRenderer.GpuTexture HdrpSceneReflection;
            public NumericsVector4 HdrpSceneReflectionParams;
            public HdrpRenderPipelineProvider.HdrpFogShaderParams HdrpFog;
            public NumericsVector4[]? HdrpDpShapeParams;
            public NumericsVector4[]? HdrpDpTransmissionTints;
            public NumericsVector4[]? HdrpDpWorldScales;
            public NumericsVector4[]? HdrpDpDualLobe;
            public uint[]? HdrpDpHashTable;
            public uint HdrpDpCount = 1u;
            public uint HdrpDpTexturingModeFlags;
            public uint HdrpDpTransmissionFlags;
            public NumericsVector4 HdrpCookieAtlasSize = NumericsVector4.One;
            public NumericsVector4 HdrpCookieAtlasData = new(1f, 1f, 0f, 0f);
            public bool HdrpSsaoReady;
            public bool HdrpColorPyramidReady;
            public bool HdrpDepthPyramidReady;
            public bool HdrpNormalBufferReady;
            public bool HdrpMotionVectorsReady;
            public NumericsVector4 HdrpColorPyramidScale = NumericsVector4.One;
            public NumericsVector4 HdrpColorPyramidUvScaleAndLimitCurrent = NumericsVector4.One;
            public NumericsVector4 HdrpColorPyramidUvScaleAndLimitPrev = NumericsVector4.One;
            public NumericsVector4 HdrpDepthPyramidScale = NumericsVector4.One;
            public bool HdrpAutoExposureActive;
            public bool HdrpAutoExposureSnapImmediate;
            public float HdrpAutoExposureDeltaTime;
            public GpuTextureHandle HdrpAutoExposureStateTex;
            public GpuTextureHandle HdrpBloomTexture;
            public UrpDepthCoverage DepthCoverage;
            public bool UrpDepthNormalsReady => DepthCoverage.Valid;
            public bool UrpDepthPrepassReady;
            public bool UrpSplitCameraTextureOpaques;
            public bool UrpRenderingLayersReady;
            public bool UrpSsaoReady;
            public float UrpSsaoDirectLightingStrength;
            public bool UrpForwardPlusActive;
            public bool UrpDeferredPlusActive;
            public Scene3DUrpRendererSettings? ResolvedUrpSettings;
            public IReadOnlyList<Scene3DRendererFeatureDescriptor>? ResolvedUrpFeatures;
            public Scene3DHdrpFrameSettings? ResolvedHdrpFrameSettings;

            public NumericsVector4 FogParamsLinear;
            public NumericsVector4 FogColorLinear;
            public NumericsVector4 FogParamsGamma;
            public NumericsVector4 FogColorGamma;
            public int ActiveFogMode;
            public UnityShaderShVectors AmbientSh;
            public NumericsVector3 AmbientSkyLinear;
            public NumericsVector3 AmbientEquatorLinear;
            public NumericsVector3 AmbientGroundLinear;
            public float ReflectionIntensity = 1f;
            public ProbeAtlas? ReflectionAtlas;

            public ShaderPreviewRenderer.GpuTexture DefaultSpecCube;
            public NumericsVector4 DefaultSpecCubeHdrLinear;
            public NumericsVector4 DefaultSpecCubeHdrGamma;
            public NumericsVector4 DefaultSpecCubeHdrFallback;

            public EvaluatedAdvancedPostFxState AdvancedPostFx;
            public bool HasAdvancedPostFx;
            public bool PlanarReflectionReady;
            public NumericsMatrix4x4 PlanarReflViewProj;
            public Scene3DPlanarReflectionProbe? ActivePlanarProbe;
            public bool ApvActive;
            public UnityShaderShVectors ApvBaseSh;
        }

        private struct DrawContext
        {
            public Scene3DShaderDraw Draw;
            public NumericsVector3 WorldCenterLH;
            public NumericsVector4 LightmapST;
            public CompiledLightmap? Lightmap;
            public ShaderPreviewRenderer.GpuTexture SpecCube;
            public NumericsVector4 SpecCubeHdrLinear;
            public NumericsVector4 SpecCubeHdrGamma;
            public NumericsVector4 SpecCubeHdrFallback;
            public CompiledReflectionProbe? HdrpFirstProbe;
            public CompiledReflectionProbe? HdrpSecondProbe;
            public NumericsVector4 SpecCubeBoxMin;
            public NumericsVector4 SpecCubeBoxMax;
            public NumericsVector4 SpecCubeProbePos;
            public NumericsVector4 SpecCubeRotation;
            public ShaderPreviewRenderer.GpuTexture SpecCube1;
            public NumericsVector4 SpecCube1HdrLinear;
            public NumericsVector4 SpecCube1HdrGamma;
            public NumericsVector4 SpecCube1BoxMin;
            public NumericsVector4 SpecCube1BoxMax;
            public NumericsVector4 SpecCube1ProbePos;
            public NumericsVector4 SpecCube1Rotation;
            public bool HasUrpLightIndices;
            public NumericsVector4 UrpLightData;
            public NumericsVector4 UrpLightIndices0;
            public NumericsVector4 UrpLightIndices1;
            public bool HasBuiltInVertexLights;
            public PackedBuiltInVertexLights BuiltInVertexLights;
            public NumericsMatrix4x4 ForwardAddWorldToLight;
            public NumericsVector4 ForwardAddLightPos;
            public NumericsVector4 ForwardAddLightColor;
            public NumericsVector4 ForwardAddSpotDirection;
            public ShaderPreviewRenderer.GpuTexture ForwardAddSpotCookie;
            public ShaderPreviewRenderer.GpuTexture ForwardAddRadialLut;
            public bool IsForwardAddPass;
            public NumericsMatrix4x4 HdrpDecalNormalToWorld;
            public uint HdrpDecalLayerMask;
            public CompiledLightmap? DynamicLightmap;
            public NumericsVector4 DynamicLightmapST;
            public UnityShaderShVectors ProbeSh;
            public bool HasProbeSh;
            public NumericsVector4 ProbesOcclusion;
            public NumericsVector4 OcclusionMaskSelector;
            public CompiledLppvVolume? Lppv;
        }

        private readonly List<Scene3DLightInfo> _activeAdditionalLightsScratch = new();
        private readonly List<Scene3DLightInfo> _frustumCulledAdditionalLightsScratch = new();

        private int[] _volumeSelections = [];

        private void ClearFrameLighting()
        {
            _activeAdditionalLightsScratch.Clear();
            _frustumCulledAdditionalLightsScratch.Clear();
            _frameContext.SceneLighting = null;
            _frameContext.LightingProvenance = null;
            _frameContext.ActiveAdditionalLights = Array.Empty<Scene3DLightInfo>();
            _frameContext.PackedAdditionalLinear = SceneFrameContext.EmptyUrpLights;
            _frameContext.AdditionalShadows = default;
            _frameContext.ReflectionAtlas = null;
        }

        private float ComputeFrameDeltaTime(float time)
        {
            if (!_hasLastFrameTime || !float.IsFinite(time))
            {
                _hasLastFrameTime = float.IsFinite(time);
                _lastFrameTime = float.IsFinite(time) ? time : 0f;
                return 1f / 60f;
            }

            float dt = time - _lastFrameTime;
            _lastFrameTime = time;
            return float.IsFinite(dt) && dt > 0f
                ? Math.Clamp(dt, 1e-4f, 0.25f)
                : 1f / 60f;
        }

        private void PopulateSceneFrameContext(
            SceneFrameContext ctx,
            long frameId,
            NumericsMatrix4x4 view,
            NumericsMatrix4x4 renderProjection,
            NumericsVector3 eye,
            int width,
            int height,
            float near,
            float far,
            float time,
            float deltaTime,
            Scene3DEffectiveLighting? sceneLighting,
            Scene3DShaderRenderOptions options,
            bool anyForwardPlusMaterial,
            bool anyHdrpMaterial,
            bool needsProbeAtlas,
            CancellationToken token)
        {
            ctx.FrameId = frameId;
            ctx.Width = width;
            ctx.Height = height;
            ctx.Near = near;
            ctx.Far = far;
            ctx.Time = time;
            ctx.DeltaTime = deltaTime;
            ctx.View = view;
            ctx.RenderProjection = renderProjection;
            ctx.UnjitteredProjection = renderProjection;
            ctx.ViewProj = view * renderProjection;
            ctx.UnjitteredViewProj = ctx.ViewProj;
            ctx.InvViewProj = NumericsMatrix4x4.Invert(ctx.ViewProj, out var invVp) ? invVp : NumericsMatrix4x4.Identity;
            ctx.InvUnjitteredViewProj = ctx.InvViewProj;
            ctx.PrevUnjitteredViewProj = ctx.UnjitteredViewProj;
            ctx.CurrentJitterUv = default;
            ctx.PreviousJitterUv = default;
            ctx.Eye = eye;
            ctx.SceneLighting = sceneLighting;
            ctx.HeightFog = options.EnableFog ? (sceneLighting?.Environment?.HeightFog?.SelectVolume(eye) ?? default) : default;
            ctx.Options = options;
            ctx.ShadowActive = false;
            ctx.ScreenSpaceShadowReady = false;
            ctx.MainShadowCascades = default;
            ctx.HasMainShadowCascades = false;
            ctx.AdditionalShadows = default;
            ctx.HasAdditionalShadows = false;
            ctx.AdditionalShadowAtlas = default;
            ctx.HdrpShadowMaskTarget = default;
            ctx.HdrpLightmapMaskTarget = default;
            ctx.LightingProvenance = sceneLighting?.Provenance ?? sceneLighting?.Environment?.LightingProvenance;
            ctx.ReflectionAtlas = null;

            // Main directional light resolution (RH -> Unity LH -X)
            var fallbackLightDirLH = NumericsVector3.Normalize(new NumericsVector3(-0.45f, 0.78f, 0.42f));
            if (sceneLighting?.MainLightInfo is { IsEnabled: true } mainInfo)
            {
                var forwardLH = UrpRenderPipelineProvider.ConvertDirectionRhToLh(mainInfo.EffectiveDirectionRH, -fallbackLightDirLH);
                ctx.MainLightDirLH = -forwardLH;
                if (mainInfo.IsRealtimeContributor)
                {
                    float intensity = float.IsFinite(mainInfo.Intensity) ? MathF.Max(0f, mainInfo.Intensity) : 1f;
                    var linRgb = mainInfo.EffectiveColorLinear;
                    var srgbRgb = ToSrgbVector(linRgb);
                    ctx.MainLightColorLinear = SanitizeColor(linRgb * intensity);
                    ctx.MainLightColorGamma = SanitizeColor(srgbRgb * intensity);
                    ctx.MainLightShadowStrength = mainInfo.ShadowType != 0
                        ? (float.IsFinite(mainInfo.ShadowStrength) ? Math.Clamp(mainInfo.ShadowStrength, 0f, 1f) : 1f)
                        : 0f;
                    ctx.MainLightSoftShadows = mainInfo.ShadowType >= 2;
                    ctx.MainLightShadowBias = float.IsFinite(mainInfo.ShadowBias) ? MathF.Max(0f, mainInfo.ShadowBias) : 0f;
                    ctx.MainLightShadowNormalBias = float.IsFinite(mainInfo.ShadowNormalBias) ? MathF.Max(0f, mainInfo.ShadowNormalBias) : 0f;
                }
                else
                {
                    // Baked-only or zero-intensity main light contributes zero realtime direct illumination and casts no realtime shadow.
                    ctx.MainLightColorLinear = NumericsVector3.Zero;
                    ctx.MainLightColorGamma = NumericsVector3.Zero;
                    ctx.MainLightShadowStrength = 0f;
                    ctx.MainLightSoftShadows = false;
                    ctx.MainLightShadowBias = 0f;
                    ctx.MainLightShadowNormalBias = 0f;
                }
            }
            else if (sceneLighting != null)
            {
                ctx.MainLightDirLH = NormalizeDirectionOrDefault(
                    new NumericsVector3(-sceneLighting.KeyLightDirection.X, sceneLighting.KeyLightDirection.Y, sceneLighting.KeyLightDirection.Z),
                    fallbackLightDirLH);
                float keyScale = sceneLighting.UsingSceneLights ? 1f : 0.55f;
                ctx.MainLightColorLinear = SanitizeColor(sceneLighting.KeyLightColor * keyScale);
                ctx.MainLightColorGamma = ToSrgbVector(ctx.MainLightColorLinear);
                ctx.MainLightShadowStrength = ctx.MainLightColorLinear.LengthSquared() > 1e-6f ? 0.85f : 0f;
                ctx.MainLightSoftShadows = true;
                ctx.MainLightShadowBias = 0.05f;
                ctx.MainLightShadowNormalBias = 0.4f;
            }
            else
            {
                ctx.MainLightDirLH = fallbackLightDirLH;
                ctx.MainLightColorLinear = new NumericsVector3(1.1f, 1.06f, 0.98f);
                ctx.MainLightColorGamma = new NumericsVector3(1f, 0.98f, 0.95f);
                ctx.MainLightShadowStrength = 0.85f;
                ctx.MainLightSoftShadows = true;
                ctx.MainLightShadowBias = 0.05f;
                ctx.MainLightShadowNormalBias = 0.4f;
            }

            var activeEnv = sceneLighting?.Environment;
            var activeCam = sceneLighting?.Camera;
            var urpSettings = activeEnv?.ResolveUrpSettingsForCamera(activeCam);
            ctx.ResolvedUrpSettings = urpSettings;
            ctx.ResolvedUrpFeatures = activeEnv?.GetRendererFeaturesForCamera(activeCam)
                ?? urpSettings?.RendererFeatures;
            ctx.ResolvedHdrpFrameSettings = activeEnv?.ResolveHdrpFrameSettingsForCamera(activeCam);
            var additionalLights = sceneLighting?.AdditionalLights;
            _activeAdditionalLightsScratch.Clear();
            if (additionalLights is { Count: > 0 })
            {
                for (int i = 0; i < additionalLights.Count; i++)
                {
                    var l = additionalLights[i];
                    if (l is { IsRealtimeContributor: true })
                    {
                        _activeAdditionalLightsScratch.Add(l);
                    }
                }
            }
            bool isHdrpEnv = sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
            bool isLwrpEnv = urpSettings is { UrpGeneration: >= 4 and <= 6 };
            bool explicitNonClustered = urpSettings is { RenderingMode: 0 or 1 };
            bool urpForwardPlusActive = !isHdrpEnv
                && (anyForwardPlusMaterial
                    || (!isLwrpEnv && urpSettings is { UsesClusteredLighting: true })
                    || (!isLwrpEnv && !explicitNonClustered
                        && (_activeAdditionalLightsScratch.Count > UrpRenderPipelineProvider.MaxPerObjectAdditionalLights
                            || _reflectionProbes.Count > 2)));
            ctx.UrpForwardPlusActive = urpForwardPlusActive;
            ctx.UrpDeferredPlusActive = !isHdrpEnv && !isLwrpEnv && urpSettings is { IsDeferredPlus: true };

            if ((needsProbeAtlas || (urpForwardPlusActive && _reflectionProbes.Count > 0)) && options.UnifiedMode)
            {
                ctx.ReflectionAtlas = GetProbeAtlas(token);
            }

            // Pack enabled realtime additional lights (frustum-culled when exceeding the per-object limit).
            ctx.ActiveAdditionalLights = _activeAdditionalLightsScratch;
            if (!isHdrpEnv && _activeAdditionalLightsScratch.Count > UrpRenderPipelineProvider.MaxPerObjectAdditionalLights)
            {
                Span<NumericsVector4> camPlanes = stackalloc NumericsVector4[6];
                SceneVisibility.ExtractFrustumPlanes6(in ctx.ViewProj, IsReversedZProjection(in renderProjection), camPlanes);
                _frustumCulledAdditionalLightsScratch.Clear();
                for (int i = 0; i < _activeAdditionalLightsScratch.Count; i++)
                {
                    var l = _activeAdditionalLightsScratch[i];
                    if (l.Kind == LightType.Directional)
                    {
                        _frustumCulledAdditionalLightsScratch.Add(l);
                    }
                    else if (l.Kind is LightType.Point or LightType.Spot)
                    {
                        var posLH = UrpRenderPipelineProvider.ConvertPointRhToLh(l.DirectionOrPositionRH);
                        float range = float.IsFinite(l.Range) && l.Range > 1e-3f ? l.Range : 10f;
                        var rangeExt = new NumericsVector3(range);
                        if (SceneVisibility.AabbIntersectsFrustum(posLH - rangeExt, posLH + rangeExt, camPlanes))
                        {
                            _frustumCulledAdditionalLightsScratch.Add(l);
                        }
                    }
                }
                // Shadow indices and light buffers must use the same sequence after camera culling.
                ctx.ActiveAdditionalLights = _frustumCulledAdditionalLightsScratch;
            }

            int probeCount = ctx.ReflectionAtlas?.Position.Length ?? 0;
            ForwardPlusClusterCamera? clusterCam = null;
            if (urpForwardPlusActive && (ctx.ActiveAdditionalLights.Count + probeCount) > UrpRenderPipelineProvider.MaxPerObjectAdditionalLights)
            {
                var (_, _, vpW, vpH, _) = ResolveCameraViewport(sceneLighting, width, height);
                int clusterTilesX = 16;
                int clusterTilesY = 9;
                if (vpW > 0 && vpH > 0)
                {
                    float aspect = MathF.Max(0.1f, (float)vpW / vpH);
                    if (aspect >= 1f)
                    {
                        clusterTilesY = Math.Max(1, (int)MathF.Round(MathF.Sqrt(144f / aspect)));
                        clusterTilesX = Math.Max(1, (int)MathF.Round(clusterTilesY * aspect));
                    }
                    else
                    {
                        clusterTilesX = Math.Max(1, (int)MathF.Round(MathF.Sqrt(144f * aspect)));
                        clusterTilesY = Math.Max(1, (int)MathF.Round(clusterTilesX / aspect));
                    }
                }
                clusterCam = new ForwardPlusClusterCamera(
                    ViewLH: view,
                    ProjectionLH: renderProjection,
                    NearClip: near,
                    FarClip: far,
                    IsOrthographic: PipelineUniformContext.IsOrthographic(renderProjection),
                    FlipScreenY: true,
                    TileCountX: clusterTilesX,
                    TileCountY: clusterTilesY);
            }
            ctx.PackedAdditionalLinear = isHdrpEnv
                ? SceneFrameContext.EmptyUrpLights
                : GetOrPackAdditionalLights(ctx.ActiveAdditionalLights, probeCount, clusterCam, ctx.ReflectionAtlas);
            ctx.HasDynamicAdditionalLights = ctx.PackedAdditionalLinear.Count > 0;

            if ((anyForwardPlusMaterial || urpForwardPlusActive) && (options.UnifiedMode || ctx.HasDynamicAdditionalLights))
            {
                UploadForwardPlusStructuredBuffers(ctx.PackedAdditionalLinear);
                UploadOrResizeMutableStructuredBuffer(
                    ref _dynamicForwardPlusZBinSb4,
                    ref _dynamicForwardPlusZBinSb4ByteLen,
                    ctx.PackedAdditionalLinear.ZBinBufferBytes,
                    stride: 4);
                UploadOrResizeMutableStructuredBuffer(
                    ref _dynamicForwardPlusTileSb4,
                    ref _dynamicForwardPlusTileSb4ByteLen,
                    ctx.PackedAdditionalLinear.TileBufferBytes,
                    stride: 4);
            }

            bool isHdrp = anyHdrpMaterial || sceneLighting?.Environment?.ActiveRenderPipeline == PlayerRenderPipelineSettings.HighDefinition;
            ctx.IsHdrpScene = isHdrp;
            ctx.HasHdrpLitDraws &= isHdrp;
            ctx.HasHdrpLitLightTiles = false;
            ctx.HdrpLitScreenActive = false;
            ctx.HdrpLitSsr = false;
            ctx.HdrpSubsurfaceActive = false;
            ctx.HdrpSubsurfaceSamples = sceneLighting?.Camera?.Hdrp is { SubsurfaceSampleBudget: > 0 } camera
                ? camera.SubsurfaceSampleBudget
                : ctx.ResolvedHdrpFrameSettings?.SubsurfaceSampleBudget ?? 0;
            ctx.HdrpLitApv = false;
            ctx.HdrpLitContactShadows = false;
            ctx.HasHdrpMaterials = anyHdrpMaterial;
            ctx.HdrpDirectionalShadowActive = false;
            ctx.HdrpPunctualShadowActive = false;
            ctx.HdrpCascadeShadowCount = 0;
            ctx.HdrpDirectionalShadowIndex = -1;
            ctx.HdrpCascadeShadowAtlasSize = NumericsVector4.One;
            ctx.HdrpShadowAtlasSize = NumericsVector4.One;
            ctx.HdrpDirectionalShadowTintLinear = default;
            ctx.HdrpDirectionalShadowDimmer = 0f;
            ctx.HdrpDirectionalShadowPenumbraTint = 0f;
            ctx.HdrpDecalPrepassActive = false;
            ctx.HdrpSsaoReady = false;
            ctx.HdrpColorPyramidReady = false;
            ctx.HdrpDepthPyramidReady = false;
            ctx.HdrpNormalBufferReady = false;
            ctx.HdrpMotionVectorsReady = false;
            ctx.HdrpColorPyramidScale = NumericsVector4.One;
            ctx.HdrpColorPyramidUvScaleAndLimitCurrent = NumericsVector4.One;
            ctx.HdrpColorPyramidUvScaleAndLimitPrev = NumericsVector4.One;
            ctx.HdrpDepthPyramidScale = NumericsVector4.One;
            ctx.HdrpAutoExposureActive = false;
            ctx.HdrpAutoExposureSnapImmediate = false;
            ctx.HdrpAutoExposureDeltaTime = 0f;
            ctx.HdrpAutoExposureStateTex = default;
            ctx.HdrpBloomTexture = default;
            if (isHdrp)
            {
                if (!options.UnifiedMode)
                {
                    PrepareHdrpDirectionalLights(ctx);
                }
            }
            else
            {
                ctx.HdrpDirectionalLightCount = 0;
                ctx.HasHdrpVolumeState = false;
                ctx.HdrpExposureMultiplier = 1f;
                ctx.HdrpInverseExposureMultiplier = 1f;
                ctx.HasHdrpSky = false;
                ctx.HasHdrpLightingIbl = false;
                ctx.HdrpDeferredIblCube = default;
                ctx.HdrpDeferredIblIntensity = 0f;
            }

            // Resolve Fog, L2 SH, Environment Reflection, and bake Skybox Cubemap IBL if needed.
            PopulatePipelineMetadata(ctx, sceneLighting?.Environment);
            ResolveFrameEnvironmentAndBakeIbl(ctx, token);

            // Evaluate optional advanced post-processing & rendering overrides (zero cost when none active).
            ctx.PlanarReflectionReady = false;
            ctx.ActivePlanarProbe = null;
            ctx.PlanarReflViewProj = NumericsMatrix4x4.Identity;
            if (_advancedPostFxOverride.HasValue)
            {
                ctx.AdvancedPostFx = _advancedPostFxOverride.Value;
            }
            else if (!ctx.IsHdrpScene && _advancedPostFxStack != null)
            {
                var volumeCamera = sceneLighting?.Camera;
                var environment = sceneLighting?.Environment;
                var grading = volumeCamera == null ? environment?.CameraVolumes?.InspectionGrading : volumeCamera.Grading;
                if (volumeCamera is { RenderPostProcessing: false } || (grading == null && environment?.CameraVolumes != null))
                {
                    ctx.AdvancedPostFx = EvaluatedAdvancedPostFxState.Disabled;
                }
                else
                {
                    var anchor = grading?.TriggerUnity ?? eye;
                    uint layerMask = grading?.LayerMask ?? _advancedPostFxStack.DefaultVolumeLayerMask;
                    int count = environment?.GroupSelectors.Length ?? 0;
                    if (_volumeSelections.Length < count) Array.Resize(ref _volumeSelections, count);
                    var selections = _volumeSelections.AsSpan(0, count);
                    environment?.SelectGroups(eye, selections);
                    ctx.AdvancedPostFx = AdvancedPostFxEvaluator.Evaluate(_advancedPostFxStack, anchor, layerMask, selections);
                }
            }
            else if (_advancedPostFxStack != null
                || (ctx.HasHdrpVolumeState && options.EnableVolumetricFog && ctx.HdrpVolumeState.Fog.Enabled && ctx.HdrpVolumeState.Fog.EnableVolumetricFog))
            {
                var hdrpFog = ctx.HdrpVolumeState.Fog;
                var evaluatedAdv = HdrpVolumeSettings.EvaluateAdvancedPostFx(
                    _advancedPostFxStack,
                    eye,
                    sceneLighting?.Camera,
                    in hdrpFog,
                    ctx.HasHdrpVolumeState && options.EnableVolumetricFog);
                ctx.AdvancedPostFx = evaluatedAdv;
            }
            else
            {
                ctx.AdvancedPostFx = EvaluatedAdvancedPostFxState.Disabled;
            }
            if (!options.EnableVolumetricFog && ctx.AdvancedPostFx.HasVolumetricFog)
                ctx.AdvancedPostFx = ctx.AdvancedPostFx with { VolumetricFog = EvaluatedAdvancedVolumetricFog.Default };
            if (ctx.HasHdrpVolumeState)
            {
                ref readonly var hState = ref ctx.HdrpVolumeState;
                var adv = ctx.AdvancedPostFx;
                var wb = hState.WhiteBalance ?? adv.WhiteBalance;
                var lgg = hState.LiftGammaGain ?? adv.LiftGammaGain;
                var smh = hState.ShadowsMidtonesHighlights ?? adv.ShadowsMidtonesHighlights;
                var ssr = adv.ScreenSpaceReflection;
                if (hState.ScreenSpaceReflection is { } hSsr && !adv.HasSsr)
                {
                    ssr = new EvaluatedAdvancedSsr(
                        Enabled: hSsr.Enabled ?? false,
                        MaxRaySteps: hSsr.MaxRaySteps ?? 32,
                        MinSmoothness: hSsr.MinSmoothness ?? 0.5f,
                        SmoothnessFadeStart: hSsr.SmoothnessFadeStart ?? 0.6f,
                        ObjectThickness: hSsr.ObjectThickness ?? 0.05f,
                        ScreenFadeDistance: hSsr.ScreenFadeDistance ?? 0.1f,
                        MaxRayDistance: 30f,
                        Intensity: 1f,
                        ReflectSky: true);
                }
                ctx.AdvancedPostFx = adv with
                {
                    WhiteBalance = wb,
                    LiftGammaGain = lgg,
                    ShadowsMidtonesHighlights = smh,
                    ScreenSpaceReflection = ssr
                };
            }
            ctx.HasAdvancedPostFx = ctx.AdvancedPostFx.HasAnyActiveEffect;
        }

        private static void PopulatePipelineMetadata(SceneFrameContext ctx, Scene3DEnvironmentInfo? env)
        {
            var camStack = env?.CameraVolumes;
            var descriptor = env?.PipelineDescriptor;
            string family = !string.IsNullOrWhiteSpace(camStack?.PipelineFamilyName)
                ? camStack.PipelineFamilyName
                : (!string.IsNullOrWhiteSpace(env?.ActiveRenderPipeline)
                    ? env.ActiveRenderPipeline
                    : (descriptor?.Family.ToString() ?? string.Empty));

            bool isLwrp = descriptor?.Family == RenderPipelineFamily.Lwrp
                || family.Contains("Lightweight", StringComparison.OrdinalIgnoreCase)
                || family.Contains("LWRP", StringComparison.OrdinalIgnoreCase);

            RenderPipelineKind kind;
            if (ctx.IsHdrpScene || descriptor?.Family == RenderPipelineFamily.Hdrp
                || family.Contains("HighDefinition", StringComparison.OrdinalIgnoreCase)
                || family.Contains("High Definition", StringComparison.OrdinalIgnoreCase)
                || family.Contains("HDRP", StringComparison.OrdinalIgnoreCase))
            {
                kind = RenderPipelineKind.Hdrp;
                isLwrp = false;
            }
            else if (descriptor?.Family == RenderPipelineFamily.CustomSrp
                || family.Contains("Custom SRP", StringComparison.OrdinalIgnoreCase)
                || family.Contains("CustomSrp", StringComparison.OrdinalIgnoreCase))
            {
                kind = RenderPipelineKind.CustomSrp;
                isLwrp = false;
            }
            else if (descriptor?.Family == RenderPipelineFamily.BuiltIn
                || family.Equals("Built-in", StringComparison.OrdinalIgnoreCase)
                || family.Equals("BuiltIn", StringComparison.OrdinalIgnoreCase)
                || family.Equals("Built-in Render Pipeline", StringComparison.OrdinalIgnoreCase))
            {
                kind = RenderPipelineKind.BuiltIn;
                isLwrp = false;
            }
            else if (isLwrp
                || descriptor?.Family == RenderPipelineFamily.Urp
                || family.Contains("Universal", StringComparison.OrdinalIgnoreCase)
                || family.Contains("URP", StringComparison.OrdinalIgnoreCase)
                || env?.UsesUniversalPipeline == true
                || ctx.ResolvedUrpSettings != null)
            {
                kind = RenderPipelineKind.Urp;
            }
            else
            {
                kind = RenderPipelineKind.BuiltIn;
            }

            int major = camStack?.PipelineMajorVersion ?? 0;
            int minor = camStack?.PipelineMinorVersion ?? 0;
            if (major <= 0 && !string.IsNullOrWhiteSpace(descriptor?.Generation))
            {
                ParseLeadingVersionNumbers(descriptor.Generation, out major, out minor);
            }
            if (major <= 0 && kind == RenderPipelineKind.Urp && ctx.ResolvedUrpSettings is { UrpGeneration: > 0 } urpSettings)
            {
                major = urpSettings.UrpGeneration;
            }

            ctx.PipelineKind = kind;
            ctx.PipelineFamilyName = family;
            ctx.PipelineMajorVersion = major;
            ctx.PipelineMinorVersion = minor;
            ctx.IsLightweightPipeline = isLwrp;
            ctx.IsPostProcessingV1 = kind == RenderPipelineKind.BuiltIn && !isLwrp && major == 1;
        }

        private static void ParseLeadingVersionNumbers(string text, out int major, out int minor)
        {
            major = 0;
            minor = 0;
            int i = 0;
            while (i < text.Length && !char.IsAsciiDigit(text[i]))
            {
                i++;
            }
            if (i >= text.Length)
            {
                return;
            }

            int parsedMajor = 0;
            while (i < text.Length && char.IsAsciiDigit(text[i]))
            {
                int digit = text[i] - '0';
                if (parsedMajor <= (int.MaxValue - digit) / 10)
                {
                    parsedMajor = parsedMajor * 10 + digit;
                }
                i++;
            }
            major = parsedMajor;

            if (i < text.Length && text[i] == '.')
            {
                i++;
                int parsedMinor = 0;
                while (i < text.Length && char.IsAsciiDigit(text[i]))
                {
                    int digit = text[i] - '0';
                    if (parsedMinor <= (int.MaxValue - digit) / 10)
                    {
                        parsedMinor = parsedMinor * 10 + digit;
                    }
                    i++;
                }
                minor = parsedMinor;
            }
        }
    }
}
