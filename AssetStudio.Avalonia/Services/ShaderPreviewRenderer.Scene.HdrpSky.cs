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

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        // --- HDRP 14 Volume Sky, Dynamic Exposure, IBL & Color Grading ---

        private const int HdrpProcSkySize = 64;
        private const int HdrpSkyStripFaceSize = 16;

        private readonly record struct HdrpSkyCacheKey(
            Scene3DHdrpSkyType SkyType,
            long SkyCubemapsGeneration,
            string HdriCubemapId,
            EvaluatedHdrpSkyBase SkyBase,
            EvaluatedHdrpPhysicallyBasedSky PhysicallyBased,
            EvaluatedHdrpGradientSky Gradient,
            Vec3 SunDirLH,
            Vec3 SunColorLinear);

        private readonly Dictionary<string, ShaderPreviewRenderer.GpuTexture> _hdrpSkyCubemaps = new(StringComparer.OrdinalIgnoreCase);
        private long _hdrpSkyCubemapsGeneration;
        private GpuTextureHandle _hdrpExposureTexture;
        private GpuSamplerHandle _hdrpPointClampSampler;
        private float _hdrpExposureLastValue = float.NaN;
        private GpuTextureHandle _hdrpBlackCube;

        private GpuTextureHandle _hdrpSkyProcRawCube;
        private GpuTextureHandle _hdrpSkyHdriRawCube;
        private GpuTextureHandle _hdrpSkyCube;
        private GpuTextureHandle _hdrpSkyCubeArray;
        private GpuTextureHandle _hdrpSkyStripTarget;
        private GpuGraphicsPipelineHandle _hdrpSkyCopyPipeline;
        private GpuGraphicsPipelineHandle _hdrpSkyStripPipeline;
        private GpuGraphicsPipelineHandle _hdrpSkyBackdropPipeline;
        private GpuGraphicsPipelineHandle _hdrpSkyBackdropDepthPipeline;
        private GpuBufferHandle _hdrpSkyCopyCb;
        private GpuBufferHandle _hdrpSkyStripCb;
        private GpuBufferHandle _hdrpSkyBackdropCb;
        private bool _hdrpSkyResourcesInitialized;
        private HdrpSkyCacheKey _hdrpSkyCacheKey;
        private bool _hdrpSkyBaked;
        private UnityShaderShVectors _hdrpSkySh;
        private GpuTextureHandle _hdrpStudioCube;
        private GpuTextureHandle _hdrpStudioCubeArray;
        private UnityShaderShVectors _hdrpStudioSh;
        private bool _hdrpStudioBaked;
        private GpuTextureHandle _hdrpAmbientFallbackCube;
        private GpuTextureHandle _hdrpAmbientFallbackCubeArray;
        private Vec3 _hdrpAmbientFallbackSky;
        private Vec3 _hdrpAmbientFallbackEquator;
        private Vec3 _hdrpAmbientFallbackGround;
        private bool _hdrpAmbientFallbackBaked;
        private Half[]? _hdrpSkyCpuFaceScratch;

        public void SetHdrpSkyCubemaps(IReadOnlyDictionary<string, ShaderPreviewTexture>? cubemaps)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using (_device.EnterContextScope())
            {
                _hdrpSkyCubemaps.Clear();
                if (cubemaps != null)
                {
                    foreach (var (key, texture) in cubemaps)
                    {
                        if (string.IsNullOrWhiteSpace(key) || texture == null || texture.Dimension != ShaderPreviewTextureDimension.Cube)
                        {
                            continue;
                        }

                        var gpuTex = GetOrUploadSharedTexture(texture, $"__hdrp_sky_{key}");
                        _hdrpSkyCubemaps[key] = gpuTex;
                    }
                }

                _hdrpSkyCubemapsGeneration++;
                _hdrpSkyBaked = false;
            }
        }

        public void AddHdrpSkyCubemap(string assetUniqueId, ShaderPreviewTexture cubemap)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(assetUniqueId) || cubemap == null || cubemap.Dimension != ShaderPreviewTextureDimension.Cube)
            {
                return;
            }

            using (_device.EnterContextScope())
            {
                var gpuTex = GetOrUploadSharedTexture(cubemap, $"__hdrp_sky_{assetUniqueId}");
                _hdrpSkyCubemaps[assetUniqueId] = gpuTex;
                _hdrpSkyCubemapsGeneration++;
                _hdrpSkyBaked = false;
            }
        }

        private void EnsureHdrpExposureTexture()
        {
            if (_hdrpExposureTexture.IsValid)
            {
                return;
            }

            Span<float> initial = [1f, 1f, 1f, 1f];
            var sub = new PreviewTextureSubresource(0, 16, 16, 16);
            _hdrpExposureTexture = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba32Float,
                    Usage: PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    MipLevels: 1,
                    ArraySize: 1,
                    Mutable: true),
                MemoryMarshal.AsBytes(initial),
                [sub]);
            _hdrpPointClampSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 0, WrapMode: 1));
            _hdrpExposureLastValue = 1f;
        }

        private void UpdateHdrpExposureTexture(float exposure, float inverseExposure)
        {
            EnsureHdrpExposureTexture();
            if (exposure == _hdrpExposureLastValue)
            {
                return;
            }

            Span<float> data = [exposure, inverseExposure, 1f, 1f];
            _device.UpdateTexture2D(_hdrpExposureTexture, MemoryMarshal.AsBytes(data), rowPitch: 16);
            _hdrpExposureLastValue = exposure;
        }

        private GpuTextureHandle EnsureHdrpBlackCube()
        {
            if (_hdrpBlackCube.IsValid)
            {
                return _hdrpBlackCube;
            }

            var blackCube = SoftUniformDefaults.CreateSolidCube([0, 0, 0, 255]);
            _hdrpBlackCube = GetOrUploadSharedTexture(blackCube, "__hdrp_black_cube").Image;
            return _hdrpBlackCube;
        }

        private void EnsureHdrpSkyResources()
        {
            EnsureCubemapBakeResources();
            if (_hdrpSkyResourcesInitialized)
            {
                return;
            }

            _hdrpSkyProcRawCube = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpProcSkySize,
                Height: HdrpProcSkySize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: 1,
                ArraySize: 6,
                Mutable: true));

            _hdrpSkyHdriRawCube = _device.CreateTexture(new PreviewTextureDesc(
                Width: SkyboxCubemapSize,
                Height: SkyboxCubemapSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: 1,
                ArraySize: 6));

            _hdrpSkyCube = _device.CreateTexture(new PreviewTextureDesc(
                Width: SkyboxCubemapSize,
                Height: SkyboxCubemapSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.Cube,
                MipLevels: SkyboxCubemapMips,
                ArraySize: 6));

            _hdrpSkyCubeArray = _device.CreateTexture(new PreviewTextureDesc(
                Width: SkyboxCubemapSize,
                Height: SkyboxCubemapSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                Dimension: ShaderPreviewTextureDimension.TextureCubeArray,
                MipLevels: SkyboxCubemapMips,
                ArraySize: 6));

            _hdrpSkyStripTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpSkyStripFaceSize * 6,
                Height: HdrpSkyStripFaceSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                MipLevels: 1,
                ArraySize: 1));

            var fullscreenAlways = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.Always,
                ZWrite = false,
                Blend = false
            };
            var fullscreenReversedFar = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = false,
                Blend = false
            };

            _hdrpSkyCopyPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.CubemapPrefilterVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSkyCopyPs),
                State: fullscreenAlways,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpSkyStripPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSkyStripPs),
                State: fullscreenAlways,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpSkyBackdropPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSkyBackdropPs),
                State: fullscreenAlways,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpSkyBackdropDepthPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.HdrpSkyBackdropPs),
                State: fullscreenReversedFar,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));

            _hdrpSkyCopyCb = _device.CreateBuffer<HdrpSkyCopyCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpSkyStripCb = _device.CreateBuffer<HdrpSkyStripCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpSkyBackdropCb = _device.CreateBuffer<HdrpSkyBackdropCb>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpSkyResourcesInitialized = true;
        }

        private void ResolveHdrpFrameEnvironment(SceneFrameContext frameCtx, CancellationToken token)
        {
            var env = frameCtx.SceneLighting?.Environment;
            bool enableExposure = _postFxIsolationMask.IsEnabled(PostFxEffectFlags.AutoExposure);
            var sun = frameCtx.SceneLighting is { UsingSceneLights: true } lighting ? lighting.MainLightInfo : null;
            bool physicalSun = enableExposure && sun is { Kind: LightType.Directional, IsRealtimeContributor: true };
            var evaluated = env?.HdrpVolumes != null || physicalSun
                ? HdrpVolumeSettings.Evaluate(env?.HdrpVolumes, frameCtx.Eye, frameCtx.SceneLighting?.Camera)
                : default;
            var exposure = evaluated.Exposure;

            // Match the HDRP preview's metering policy for physical sunlight outside the exposure range.
            // An explicit camera or volume exposure always owns the EV and lens attenuation.
            bool meterSun = physicalSun && !exposure.HasExplicitOverride
                && MathF.Log2(sun!.Intensity / exposure.LensAttenuation) > exposure.LimitMax;
            if (meterSun)
            {
                float initialEv = float.Lerp(exposure.LimitMin, exposure.LimitMax, 0.5f);
                var (multiplier, inverse) = HdrpVolumeSettings.ComputeExposureMultipliers(initialEv, exposure.LensAttenuation);
                exposure = exposure with
                {
                    Mode = Scene3DHdrpExposureMode.Automatic,
                    EffectiveEv100 = initialEv,
                    ExposureMultiplier = multiplier,
                    InverseExposureMultiplier = inverse
                };
                evaluated = evaluated with { Exposure = exposure };
            }

            frameCtx.HasHdrpVolumeState = env?.HdrpVolumes != null || meterSun;
            frameCtx.HdrpVolumeState = frameCtx.HasHdrpVolumeState ? evaluated : default;
            bool applyExposure = frameCtx.HasHdrpVolumeState && enableExposure;
            frameCtx.HdrpExposureMultiplier = applyExposure ? exposure.ExposureMultiplier : 1f;
            frameCtx.HdrpInverseExposureMultiplier = applyExposure ? exposure.InverseExposureMultiplier : 1f;

            frameCtx.HdrpSsaoReady = false;
            frameCtx.HdrpBloomTexture = default;
            UpdateTemporalAndEffectsFrameState(frameCtx, ResolveActiveCameraId(frameCtx));
            PrepareHdrpAutoExposureFrame(frameCtx);

            frameCtx.HasHdrpSky = false;
            frameCtx.HasHdrpLightingIbl = false;
            frameCtx.HdrpSkyCube = default;
            frameCtx.HdrpSkyCubeArray = default;
            frameCtx.HdrpDeferredIblCube = default;
            frameCtx.HdrpDeferredIblMaxMip = 0f;
            frameCtx.HdrpDeferredIblIntensity = 0f;
            frameCtx.HdrpDeferredIblLayers = frameCtx.HasHdrpVolumeState
                ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLayers
                : 255u;
            frameCtx.HdrpActiveProbeCount = 0;

            UpdateHdrpDiffusionProfiles(env?.HdrpVolumes?.DiffusionProfiles, frameCtx);
            frameCtx.HdrpFog = frameCtx.HasHdrpVolumeState
                ? HdrpRenderPipelineProvider.ComputeHdrpFogShaderParams(frameCtx.HdrpVolumeState.Fog, frameCtx.Options.EnableFog, frameCtx.Eye.Y)
                : default;
            bool hasCookies = _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0;
            frameCtx.HdrpCookieAtlasSize = hasCookies
                ? new Vec4(HdrpCookieAtlasSize, HdrpCookieAtlasSize, 1f / HdrpCookieAtlasSize, 1f / HdrpCookieAtlasSize)
                : Vec4.One;
            frameCtx.HdrpCookieAtlasData = new Vec4(1f, 1f, 0f, 0f);

            if (frameCtx.HasHdrpVolumeState && frameCtx.HdrpVolumeState.SkyType != Scene3DHdrpSkyType.None)
            {
                EnsureHdrpSkyBaked(frameCtx, token);
                if (_hdrpSkyBaked)
                {
                    frameCtx.HasHdrpSky = true;
                    frameCtx.HasHdrpLightingIbl = true;
                    frameCtx.HdrpSkyCube = _hdrpSkyCube;
                    frameCtx.HdrpSkyCubeArray = _hdrpSkyCubeArray;
                    frameCtx.AmbientSh = _hdrpSkySh;
                }
            }

            ApplyAdaptiveProbeVolumeToFrame(frameCtx);
            UpdateActiveApvShaderParams(frameCtx);

            float reflectionMult = frameCtx.HasHdrpVolumeState
                ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionLightingMultiplier
                : 1f;
            float probeMult = frameCtx.HasHdrpVolumeState
                ? frameCtx.HdrpVolumeState.IndirectLighting.ReflectionProbeIntensityMultiplier
                : 1f;
            uint probeLayerMask = frameCtx.SceneLighting?.Camera?.Hdrp?.ProbeLayerMask ?? uint.MaxValue;

            // Keep _EnvironmentCube bound to the HDRP sky cubemap for deferred probe fallback + SkyColor mip-fog.
            if (frameCtx.HasHdrpSky)
            {
                frameCtx.HdrpDeferredIblCube = frameCtx.HdrpSkyCube;
                frameCtx.HdrpDeferredIblMaxMip = SkyboxCubemapMips - 1;
                frameCtx.HdrpDeferredIblIntensity = reflectionMult;
                frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(frameCtx.HdrpSkyCube, _cubemapLinearClampSampler);
                frameCtx.DefaultSpecCubeHdrLinear = new Vec4(reflectionMult, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrLinear;
                frameCtx.DefaultSpecCubeHdrFallback = new Vec4(reflectionMult, 0f, 0f, 0f);
            }
            else if (frameCtx.SceneLighting is { UseSceneLights: false })
            {
                EnsureHdrpStudioIblBaked(token);
                float invExp = float.IsFinite(frameCtx.HdrpInverseExposureMultiplier) && frameCtx.HdrpInverseExposureMultiplier > 0f
                    ? frameCtx.HdrpInverseExposureMultiplier
                    : 1f;
                float studioScale = invExp;
                float iblIntensity = reflectionMult * studioScale;

                frameCtx.HasHdrpLightingIbl = true;
                frameCtx.AmbientSh = ScaleShVectors(_hdrpStudioSh, studioScale);
                frameCtx.HdrpSkyCube = _hdrpStudioCube;
                frameCtx.HdrpSkyCubeArray = _hdrpStudioCubeArray;
                frameCtx.HdrpDeferredIblCube = _hdrpStudioCube;
                frameCtx.HdrpDeferredIblMaxMip = SkyboxCubemapMips - 1;
                frameCtx.HdrpDeferredIblIntensity = iblIntensity;
                frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(_hdrpStudioCube, _cubemapLinearClampSampler);
                frameCtx.DefaultSpecCubeHdrLinear = new Vec4(iblIntensity, 1f, 0f, 0f);
                frameCtx.DefaultSpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrLinear;
                frameCtx.DefaultSpecCubeHdrFallback = new Vec4(iblIntensity, 0f, 0f, 0f);
            }
            else
            {
                if (!frameCtx.ApvActive)
                {
                    if (env is { HasRenderSettings: true })
                    {
                        float ambIntensity = float.IsFinite(env.AmbientIntensity)
                            ? MathF.Max(0f, env.AmbientIntensity)
                            : 1f;
                        if (env.AmbientMode == 4)
                        {
                            frameCtx.AmbientSh = env.AmbientProbeSh is { Length: >= SphericalHarmonicsL2.CoefficientCount } probe
                                ? SphericalHarmonicsL2.ToUnityShaderVectors(probe)
                                : default;
                            var sh = frameCtx.AmbientSh;
                            var ambient = Vec3.Max(Vec3.Zero, new Vec3(sh.ShAr.W, sh.ShAg.W, sh.ShAb.W));
                            frameCtx.AmbientSkyLinear = ambient;
                            frameCtx.AmbientEquatorLinear = ambient;
                            frameCtx.AmbientGroundLinear = ambient;
                        }
                        else if (env.AmbientMode == 1)
                        {
                            frameCtx.AmbientSh = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(env, Vec3.Zero, default, useSceneEnvironment: true);
                            frameCtx.AmbientSkyLinear = SrgbVectorToLinear(env.AmbientSkyColor) * ambIntensity;
                            frameCtx.AmbientEquatorLinear = SrgbVectorToLinear(env.AmbientEquatorColor) * ambIntensity;
                            frameCtx.AmbientGroundLinear = SrgbVectorToLinear(env.AmbientGroundColor) * ambIntensity;
                        }
                        else if (env.AmbientMode == 0
                            && (env.AmbientProbeSh is not { Length: >= SphericalHarmonicsL2.CoefficientCount } ambientProbe
                                || !UrpRenderPipelineProvider.HasNonZeroShEnergy(ambientProbe)))
                        {
                            // Do not substitute Built-in ambientSkyColor when AmbientMode is Skybox and no baked probe exists.
                            frameCtx.AmbientSh = default;
                            frameCtx.AmbientSkyLinear = Vec3.Zero;
                            frameCtx.AmbientEquatorLinear = Vec3.Zero;
                            frameCtx.AmbientGroundLinear = Vec3.Zero;
                        }
                        else
                        {
                            frameCtx.AmbientSh = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(env, Vec3.Zero, default, useSceneEnvironment: true);
                            var sh = frameCtx.AmbientSh;
                            var ambient = Vec3.Max(Vec3.Zero, new Vec3(sh.ShAr.W, sh.ShAg.W, sh.ShAb.W));
                            frameCtx.AmbientSkyLinear = ambient;
                            frameCtx.AmbientEquatorLinear = ambient;
                            frameCtx.AmbientGroundLinear = ambient;
                        }
                    }
                    else
                    {
                        frameCtx.AmbientSh = default;
                        frameCtx.AmbientSkyLinear = Vec3.Zero;
                        frameCtx.AmbientEquatorLinear = Vec3.Zero;
                        frameCtx.AmbientGroundLinear = Vec3.Zero;
                    }
                }

                var ambTop = Vec3.Max(frameCtx.AmbientSkyLinear, Vec3.Zero);
                var ambMid = Vec3.Max(frameCtx.AmbientEquatorLinear, Vec3.Zero);
                var ambBot = Vec3.Max(frameCtx.AmbientGroundLinear, Vec3.Zero);
                bool hasAmbientEnergy = ambTop.LengthSquared() > 1e-8f
                    || ambMid.LengthSquared() > 1e-8f
                    || ambBot.LengthSquared() > 1e-8f;
                bool hasRenderSettingsAmbient = env is { HasRenderSettings: true } && hasAmbientEnergy;

                if (hasRenderSettingsAmbient)
                {
                    EnsureHdrpAmbientFallbackIblBaked(ambTop, ambMid, ambBot, token);
                    frameCtx.HasHdrpLightingIbl = true;
                    frameCtx.HdrpSkyCube = _hdrpAmbientFallbackCube;
                    frameCtx.HdrpSkyCubeArray = _hdrpAmbientFallbackCubeArray;
                    frameCtx.HdrpDeferredIblCube = _hdrpAmbientFallbackCube;
                    frameCtx.HdrpDeferredIblMaxMip = SkyboxCubemapMips - 1;
                    frameCtx.HdrpDeferredIblIntensity = reflectionMult;
                    frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(_hdrpAmbientFallbackCube, _cubemapLinearClampSampler);
                    frameCtx.DefaultSpecCubeHdrLinear = new Vec4(reflectionMult, 1f, 0f, 0f);
                    frameCtx.DefaultSpecCubeHdrGamma = frameCtx.DefaultSpecCubeHdrLinear;
                    frameCtx.DefaultSpecCubeHdrFallback = new Vec4(reflectionMult, 0f, 0f, 0f);
                }
                else
                {
                    // No sky and no ambient when UseSceneLights is true stays physically dark before local probes.
                    frameCtx.DefaultSpecCube = new ShaderPreviewRenderer.GpuTexture(EnsureHdrpBlackCube(), EnsureLinearClampSampler());
                    frameCtx.DefaultSpecCubeHdrLinear = default;
                    frameCtx.DefaultSpecCubeHdrGamma = default;
                    frameCtx.DefaultSpecCubeHdrFallback = default;
                }
            }

            EnsureLppvGpuVolumesBuilt();
            frameCtx.HdrpSceneReflection = frameCtx.DefaultSpecCube;
            frameCtx.HdrpSceneReflectionParams = frameCtx.DefaultSpecCubeHdrFallback;
            UpdateHdrpActiveReflectionProbes(frameCtx, reflectionMult, probeMult, probeLayerMask, token);
        }

        internal static bool HasExplicitHdrpSkyNoneOverride(Scene3DHdrpVolumeStack? stack)
        {
            if (stack == null)
            {
                return false;
            }
            if (stack.DefaultProfile?.VisualEnvironment?.SkyType == Scene3DHdrpSkyType.None)
            {
                return true;
            }
            if (stack.Volumes is { Count: > 0 } volumes)
            {
                for (int i = 0; i < volumes.Count; i++)
                {
                    if (volumes[i].VisualEnvironment?.SkyType == Scene3DHdrpSkyType.None)
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static UnityShaderShVectors ScaleShVectors(in UnityShaderShVectors sh, float scale) => new(
            sh.ShAr * scale,
            sh.ShAg * scale,
            sh.ShAb * scale,
            sh.ShBr * scale,
            sh.ShBg * scale,
            sh.ShBb * scale,
            sh.ShC * scale);

        private void EnsureHdrpAmbientFallbackIblBaked(Vec3 skyLinear, Vec3 equatorLinear, Vec3 groundLinear, CancellationToken token)
        {
            if (_hdrpAmbientFallbackBaked
                && _hdrpAmbientFallbackCube.IsValid
                && _hdrpAmbientFallbackCubeArray.IsValid
                && _hdrpAmbientFallbackSky == skyLinear
                && _hdrpAmbientFallbackEquator == equatorLinear
                && _hdrpAmbientFallbackGround == groundLinear)
            {
                return;
            }

            EnsureHdrpSkyResources();
            if (!_hdrpAmbientFallbackCube.IsValid)
            {
                _hdrpAmbientFallbackCube = _device.CreateTexture(new PreviewTextureDesc(
                    Width: SkyboxCubemapSize,
                    Height: SkyboxCubemapSize,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Cube,
                    MipLevels: SkyboxCubemapMips,
                    ArraySize: 6));
            }
            if (!_hdrpAmbientFallbackCubeArray.IsValid)
            {
                _hdrpAmbientFallbackCubeArray = _device.CreateTexture(new PreviewTextureDesc(
                    Width: SkyboxCubemapSize,
                    Height: SkyboxCubemapSize,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.TextureCubeArray,
                    MipLevels: SkyboxCubemapMips,
                    ArraySize: 6));
            }

            var ambSkyBase = new EvaluatedHdrpSkyBase(
                Rotation: 0f,
                IntensityMode: Scene3DHdrpSkyIntensityMode.Multiplier,
                Exposure: 0f,
                Multiplier: 1f,
                UpperHemisphereLuxValue: 1f,
                DesiredLuxValue: 1f,
                IntensityMultiplier: 1f);
            var ambState = new EvaluatedHdrpVolumeState(
                SkyType: Scene3DHdrpSkyType.Gradient,
                SkyAmbientMode: Scene3DHdrpSkyAmbientMode.Dynamic,
                HdriSky: default,
                PhysicallyBasedSky: default,
                GradientSky: new EvaluatedHdrpGradientSky(
                    Sky: ambSkyBase,
                    Top: skyLinear,
                    Middle: equatorLinear,
                    Bottom: groundLinear,
                    GradientDiffusion: 1.0f),
                IndirectLighting: default,
                Exposure: default,
                TonemappingMode: Scene3DHdrpTonemappingMode.Neutral,
                ColorAdjustments: default,
                Shadows: default);

            _hdrpSkyCpuFaceScratch ??= new Half[HdrpProcSkySize * HdrpProcSkySize * 4];
            BuildProceduralHdrpSkyCubemapAndSh(ambState, default, default, _hdrpSkyCpuFaceScratch);

            PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpAmbientFallbackCube, SkyboxCubemapSize, token);
            PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpAmbientFallbackCubeArray, SkyboxCubemapSize, token);
            _device.ClearBindings();
            _hdrpAmbientFallbackSky = skyLinear;
            _hdrpAmbientFallbackEquator = equatorLinear;
            _hdrpAmbientFallbackGround = groundLinear;
            _hdrpAmbientFallbackBaked = true;
        }

        private void EnsureHdrpStudioIblBaked(CancellationToken token)
        {
            if (_hdrpStudioBaked && _hdrpStudioCube.IsValid && _hdrpStudioCubeArray.IsValid)
            {
                return;
            }

            EnsureHdrpSkyResources();
            if (!_hdrpStudioCube.IsValid)
            {
                _hdrpStudioCube = _device.CreateTexture(new PreviewTextureDesc(
                    Width: SkyboxCubemapSize,
                    Height: SkyboxCubemapSize,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.Cube,
                    MipLevels: SkyboxCubemapMips,
                    ArraySize: 6));
            }
            if (!_hdrpStudioCubeArray.IsValid)
            {
                _hdrpStudioCubeArray = _device.CreateTexture(new PreviewTextureDesc(
                    Width: SkyboxCubemapSize,
                    Height: SkyboxCubemapSize,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                    Dimension: ShaderPreviewTextureDimension.TextureCubeArray,
                    MipLevels: SkyboxCubemapMips,
                    ArraySize: 6));
            }

            var studioSkyBase = new EvaluatedHdrpSkyBase(
                Rotation: 0f,
                IntensityMode: Scene3DHdrpSkyIntensityMode.Multiplier,
                Exposure: 0f,
                Multiplier: 1f,
                UpperHemisphereLuxValue: 1f,
                DesiredLuxValue: 1f,
                IntensityMultiplier: 1f);
            var studioState = new EvaluatedHdrpVolumeState(
                SkyType: Scene3DHdrpSkyType.Gradient,
                SkyAmbientMode: Scene3DHdrpSkyAmbientMode.Dynamic,
                HdriSky: default,
                PhysicallyBasedSky: default,
                GradientSky: new EvaluatedHdrpGradientSky(
                    Sky: studioSkyBase,
                    Top: new Vec3(0.62f, 0.70f, 0.82f),
                    Middle: new Vec3(0.48f, 0.50f, 0.54f),
                    Bottom: new Vec3(0.20f, 0.20f, 0.22f),
                    GradientDiffusion: 1.0f),
                IndirectLighting: default,
                Exposure: default,
                TonemappingMode: Scene3DHdrpTonemappingMode.Neutral,
                ColorAdjustments: default,
                Shadows: default);

            _hdrpSkyCpuFaceScratch ??= new Half[HdrpProcSkySize * HdrpProcSkySize * 4];
            _hdrpStudioSh = BuildProceduralHdrpSkyCubemapAndSh(studioState, default, default, _hdrpSkyCpuFaceScratch);

            PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpStudioCube, SkyboxCubemapSize, token);
            PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpStudioCubeArray, SkyboxCubemapSize, token);
            _device.ClearBindings();
            _hdrpStudioBaked = true;
        }

        private void EnsureHdrpSkyBaked(SceneFrameContext frameCtx, CancellationToken token)
        {
            var state = frameCtx.HdrpVolumeState;
            string hdriId = state.SkyType == Scene3DHdrpSkyType.Hdri ? state.HdriSky.Cubemap.EffectiveUniqueId : string.Empty;
            bool hasSun = state.SkyType == Scene3DHdrpSkyType.PhysicallyBased
                && frameCtx.SceneLighting?.MainLightInfo is { Kind: LightType.Directional, InteractsWithSky: true, IsRealtimeContributor: true };
            var sunDir = hasSun ? frameCtx.MainLightDirLH : default;
            var sunColor = hasSun ? VolumetricDirectionalRadiance(frameCtx.SceneLighting) : default;

            var key = new HdrpSkyCacheKey(
                state.SkyType,
                state.SkyType == Scene3DHdrpSkyType.Hdri ? _hdrpSkyCubemapsGeneration : 0L,
                hdriId,
                state.ActiveSky,
                state.SkyType == Scene3DHdrpSkyType.PhysicallyBased ? state.PhysicallyBasedSky : default,
                state.SkyType == Scene3DHdrpSkyType.Gradient ? state.GradientSky : default,
                sunDir,
                sunColor);

            if (_hdrpSkyBaked && _hdrpSkyCacheKey == key)
            {
                return;
            }

            if (state.SkyType == Scene3DHdrpSkyType.Hdri)
            {
                if (!TryResolveHdrpSkyCubemap(state.HdriSky.Cubemap, out var sourceCube))
                {
                    _hdrpSkyBaked = false;
                    return;
                }

                EnsureHdrpSkyResources();
                float rotRad = state.HdriSky.Sky.Rotation * (MathF.PI / 180f);
                var (sinRot, cosRot) = MathF.SinCos(rotRad);
                float intensity = MathF.Max(0f, state.HdriSky.Sky.IntensityMultiplier);

                for (int face = 0; face < 6; face++)
                {
                    token.ThrowIfCancellationRequested();
                    var cb = new HdrpSkyCopyCb
                    {
                        FaceIndex = (uint)face,
                        CosRot = cosRot,
                        SinRot = sinRot,
                        Intensity = intensity
                    };
                    _device.UpdateBuffer<HdrpSkyCopyCb>(_hdrpSkyCopyCb, [cb]);
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: _hdrpSkyHdriRawCube,
                        DepthTarget: default,
                        Pipeline: _hdrpSkyCopyPipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: SkyboxCubemapSize,
                        ViewportHeight: SkyboxCubemapSize,
                        RenderTargetArraySlice: face,
                        RenderTargetMipSlice: 0));
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSkyCopyCb.Slot, _hdrpSkyCopyCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, sourceCube.Image);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                    _device.DrawVertices(3);
                }

                _device.ClearBindings();
                PrefilterCubemapToTarget(_hdrpSkyHdriRawCube, SkyboxCubemapSize, _hdrpSkyCube, SkyboxCubemapSize, token);
                PrefilterCubemapToTarget(_hdrpSkyHdriRawCube, SkyboxCubemapSize, _hdrpSkyCubeArray, SkyboxCubemapSize, token);
                _device.ClearBindings();

                // Project 6-face strip (16x16 per face at mip 1) to exact L2 SH once on sky change.
                var stripCb = new HdrpSkyStripCb { SampleMip = 1f };
                _device.UpdateBuffer<HdrpSkyStripCb>(_hdrpSkyStripCb, [stripCb]);
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpSkyStripTarget,
                    DepthTarget: default,
                    Pipeline: _hdrpSkyStripPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: HdrpSkyStripFaceSize * 6,
                    ViewportHeight: HdrpSkyStripFaceSize));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSkyStripCb.Slot, _hdrpSkyStripCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpSkyCube);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();

                var stripPixels = _readback.ReadRawHdrPixelsView(_hdrpSkyStripTarget, HdrpSkyStripFaceSize * 6, HdrpSkyStripFaceSize);
                _hdrpSkySh = SkyCubemapIrradiance.IntegrateCubemapStripToSh(stripPixels, HdrpSkyStripFaceSize);
                _hdrpSkyCacheKey = key;
                _hdrpSkyBaked = true;
                return;
            }

            if (state.SkyType is Scene3DHdrpSkyType.Gradient or Scene3DHdrpSkyType.PhysicallyBased)
            {
                EnsureHdrpSkyResources();
                _hdrpSkyCpuFaceScratch ??= new Half[HdrpProcSkySize * HdrpProcSkySize * 4];
                _hdrpSkySh = BuildProceduralHdrpSkyCubemapAndSh(state, sunDir, sunColor, _hdrpSkyCpuFaceScratch);

                PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpSkyCube, SkyboxCubemapSize, token);
                PrefilterCubemapToTarget(_hdrpSkyProcRawCube, HdrpProcSkySize, _hdrpSkyCubeArray, SkyboxCubemapSize, token);
                _device.ClearBindings();

                _hdrpSkyCacheKey = key;
                _hdrpSkyBaked = true;
                return;
            }

            _hdrpSkyBaked = false;
        }

        private bool TryResolveHdrpSkyCubemap(Scene3DAssetRef cubemapRef, out ShaderPreviewRenderer.GpuTexture gpuTex)
        {
            if (cubemapRef.IsValid && _hdrpSkyCubemaps.TryGetValue(cubemapRef.EffectiveUniqueId, out gpuTex))
                return true;

            gpuTex = default;
            return false;
        }

        private void PrefilterCubemapToTarget(
            GpuTextureHandle sourceCube,
            int sourceSize,
            GpuTextureHandle destinationCube,
            int destinationSize,
            CancellationToken token)
        {
            for (int mip = 0; mip < SkyboxCubemapMips; mip++)
            {
                int mipSize = Math.Max(1, destinationSize >> mip);
                float roughness = mip == 0 ? 0f : mip / (float)(SkyboxCubemapMips - 1);
                uint sampleCount = mip == 0 ? 1u : 32u;

                for (int face = 0; face < 6; face++)
                {
                    token.ThrowIfCancellationRequested();
                    var cb = CubemapPrefilterCb.CreateDefault((uint)face, roughness, sourceSize, sampleCount);
                    _device.UpdateBuffer<CubemapPrefilterCb>(_cubemapPrefilterCb, [cb]);

                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: destinationCube,
                        DepthTarget: default,
                        Pipeline: _cubemapPrefilterPipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: mipSize,
                        ViewportHeight: mipSize,
                        RenderTargetArraySlice: face,
                        RenderTargetMipSlice: mip));
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, CubemapPrefilterCb.Slot, _cubemapPrefilterCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.CubemapPrefilterSourceSlot, sourceCube);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.CubemapPrefilterSamplerSlot, _cubemapLinearClampSampler);
                    _device.DrawVertices(3);
                }
            }
        }

        internal static float GradientSkyBlend(float verticalDirection, float diffusion) =>
            Math.Clamp(MathF.Abs(verticalDirection) * diffusion, 0f, 1f);

        private UnityShaderShVectors BuildProceduralHdrpSkyCubemapAndSh(
            in EvaluatedHdrpVolumeState state,
            Vec3 sunDirLH,
            Vec3 sunColorLinear,
            Half[] faceBuffer)
        {
            bool isGradient = state.SkyType == Scene3DHdrpSkyType.Gradient;
            float rotRad = state.ActiveSky.Rotation * (MathF.PI / 180f);
            var (sinRot, cosRot) = MathF.SinCos(rotRad);
            float intensity = MathF.Max(0f, state.SkyIntensityMultiplier);

            // GradientSky parameters (serialized linear HDR colors in HDRP)
            var gradTop = Vec3.Max(state.GradientSky.Top, Vec3.Zero);
            var gradMid = Vec3.Max(state.GradientSky.Middle, Vec3.Zero);
            var gradBot = Vec3.Max(state.GradientSky.Bottom, Vec3.Zero);
            float gradDiff = MathF.Max(state.GradientSky.GradientDiffusion, 0f);

            // PhysicallyBasedSky parameters (tints serialized sRGB -> convert to linear)
            var pbs = state.PhysicallyBasedSky;
            var airTint = SrgbVectorToLinear(pbs.AirTint);
            var aerosolTint = SrgbVectorToLinear(pbs.AerosolTint);
            var groundTint = SrgbVectorToLinear(pbs.GroundTint);
            var horizonTint = SrgbVectorToLinear(pbs.HorizonTint);
            var zenithTint = SrgbVectorToLinear(pbs.ZenithTint);

            var betaR = new Vec3(
                MathF.Max(pbs.AirDensityR, 0f),
                MathF.Max(pbs.AirDensityG, 0f),
                MathF.Max(pbs.AirDensityB, 0f)) * airTint;
            var betaM = new Vec3(MathF.Max(pbs.AerosolDensity, 0f)) * aerosolTint * 0.08f;
            float g = Math.Clamp(pbs.AerosolAnisotropy, -0.95f, 0.95f);
            float g2 = g * g;
            float horizonShiftPower = MathF.Pow(2f, Math.Clamp(pbs.HorizonZenithShift, -1f, 1f) * 2f);
            float saturation = MathF.Max(pbs.ColorSaturation, 0f);
            float spaceEmissionMul = float.IsFinite(pbs.SpaceEmissionMultiplier) ? MathF.Max(0f, pbs.SpaceEmissionMultiplier) : 1f;
            float groundEmissionMul = float.IsFinite(pbs.GroundEmissionMultiplier) ? MathF.Max(0f, pbs.GroundEmissionMultiplier) : 1f;
            var modelType = pbs.ModelType;

            Vec3 effSunDir;
            Vec3 effSunColor;
            bool hasSunDir = sunDirLH.LengthSquared() > 1e-6f;
            if (hasSunDir)
            {
                effSunDir = Vec3.Normalize(sunDirLH);
            }
            else
            {
                effSunDir = Vec3.Zero;
            }

            if (sunColorLinear.LengthSquared() > 1e-4f)
            {
                var clampedSun = Vec3.Max(sunColorLinear, Vec3.Zero);
                if (state.ActiveSky.IntensityMode == Scene3DHdrpSkyIntensityMode.Multiplier)
                {
                    effSunColor = clampedSun;
                }
                else
                {
                    float sunPeak = MathF.Max(clampedSun.X, MathF.Max(clampedSun.Y, clampedSun.Z));
                    effSunColor = sunPeak > 1f ? clampedSun / sunPeak : clampedSun;
                }
            }
            else
            {
                effSunColor = Vec3.Zero;
            }

            // Physically smooth transition through sunset (y ~ 0), twilight (y in [-0.18, 0.02]), and night (y < -0.18).
            float sunTwilight = SmoothStep(-0.18f, 0.02f, effSunDir.Y);
            float rayleighScale = modelType switch
            {
                Scene3DHdrpPhysicallyBasedSkyModel.EarthAdvanced => 140f,
                Scene3DHdrpPhysicallyBasedSkyModel.Custom => MathF.Max(16f, 80f * horizonShiftPower),
                _ => 120f
            };
            float mieScale = modelType switch
            {
                Scene3DHdrpPhysicallyBasedSkyModel.EarthAdvanced => 95f,
                Scene3DHdrpPhysicallyBasedSkyModel.Custom => MathF.Max(8f, 48f * horizonShiftPower),
                _ => 80f
            };
            float multiScatterScale = modelType == Scene3DHdrpPhysicallyBasedSkyModel.Custom ? 0f : 1f;
            var betaOzone = modelType == Scene3DHdrpPhysicallyBasedSkyModel.EarthAdvanced
                ? new Vec3(0.065f, 0.1881f, 0.0085f) * 0.18f
                : Vec3.Zero;

            float sunAirmassR = SphericalAirmass(effSunDir.Y, rayleighScale);
            float sunAirmassM = SphericalAirmass(effSunDir.Y, mieScale);
            float sunAirmassO = SphericalAirmass(effSunDir.Y, 60f);
            var sunTrans = ExpVec3(-(betaR * sunAirmassR + betaM * sunAirmassM + betaOzone * sunAirmassO)) * sunTwilight;
            float groundIrradFactor = SmoothStep(-0.08f, 0.1f, effSunDir.Y) * MathF.Max(effSunDir.Y, 0f);
            var spaceAirglow = new Vec3(0.0012f, 0.0018f, 0.0036f) * spaceEmissionMul * intensity;

            var horizonAvg = EvaluatePhysicallyBasedUpper(
                dirY: 0.02f,
                cosTheta: 0f,
                betaR, betaM, betaOzone, rayleighScale, mieScale, multiScatterScale, g, g2, effSunColor, sunTrans, sunTwilight,
                horizonTint, zenithTint, horizonShiftPower, spaceAirglow, intensity);
            var groundColor = (effSunColor * (groundIrradFactor * 0.35f * intensity) + horizonAvg * 0.5f) * groundTint * groundEmissionMul;

            Span<double> shR = stackalloc double[9];
            Span<double> shG = stackalloc double[9];
            Span<double> shB = stackalloc double[9];
            double weightSum = 0.0;

            const float invSize = 1f / HdrpProcSkySize;
            int rowPitch = HdrpProcSkySize * 8;

            for (int face = 0; face < 6; face++)
            {
                int o = 0;
                for (int y = 0; y < HdrpProcSkySize; y++)
                {
                    float vc = 1f - 2f * ((y + 0.5f) * invSize);
                    for (int x = 0; x < HdrpProcSkySize; x++)
                    {
                        float uc = 2f * ((x + 0.5f) * invSize) - 1f;
                        var dir = SkyCubemapIrradiance.CubemapFaceUvToDir(face, uc, vc);
                        var rotDir = new Vec3(dir.X * cosRot - dir.Z * sinRot, dir.Y, dir.X * sinRot + dir.Z * cosRot);

                        Vec3 rgb;
                        if (isGradient)
                        {
                            float factor = GradientSkyBlend(rotDir.Y, gradDiff);
                            rgb = Vec3.Lerp(gradMid, rotDir.Y >= 0f ? gradTop : gradBot, factor) * intensity;
                        }
                        else
                        {
                            float cosTheta = Math.Clamp(Vec3.Dot(rotDir, effSunDir), -1f, 1f);
                            var upper = EvaluatePhysicallyBasedUpper(
                                MathF.Max(rotDir.Y, 0f),
                                cosTheta,
                                betaR, betaM, betaOzone, rayleighScale, mieScale, multiScatterScale, g, g2, effSunColor, sunTrans, sunTwilight,
                                horizonTint, zenithTint, horizonShiftPower, spaceAirglow, intensity);
                            if (rotDir.Y >= 0f)
                            {
                                rgb = upper;
                            }
                            else
                            {
                                float gt = Math.Clamp(-rotDir.Y / 0.12f, 0f, 1f);
                                gt = gt * gt * (3f - 2f * gt);
                                rgb = Vec3.Lerp(upper, groundColor, gt);
                            }

                            if (MathF.Abs(saturation - 1f) > 1e-4f)
                            {
                                float luma = rgb.X * 0.2126729f + rgb.Y * 0.7151522f + rgb.Z * 0.0721750f;
                                rgb = Vec3.Max(new Vec3(luma) + (rgb - new Vec3(luma)) * saturation, Vec3.Zero);
                            }
                        }

                        rgb = SkyCubemapIrradiance.SanitizeHdrColor(rgb);
                        faceBuffer[o++] = (Half)rgb.X;
                        faceBuffer[o++] = (Half)rgb.Y;
                        faceBuffer[o++] = (Half)rgb.Z;
                        faceBuffer[o++] = (Half)1f;

                        double w = 1.0 / Math.Pow(1.0 + uc * uc + vc * vc, 1.5);
                        SkyCubemapIrradiance.AccumulateShSample(dir, rgb, w, shR, shG, shB);
                        weightSum += w;
                    }
                }

                _device.UpdateTexture2D(
                    _hdrpSkyProcRawCube,
                    MemoryMarshal.AsBytes(faceBuffer.AsSpan()),
                    rowPitch,
                    arraySlice: face,
                    mipLevel: 0);
            }

            return SkyCubemapIrradiance.FinalizeSh(shR, shG, shB, weightSum);

            static float SmoothStep(float edge0, float edge1, float x)
            {
                float t = Math.Clamp((x - edge0) / MathF.Max(edge1 - edge0, 1e-6f), 0f, 1f);
                return t * t * (3f - 2f * t);
            }

            static float SphericalAirmass(float y, float rOverH)
            {
                float ry = rOverH * MathF.Max(y, 0f);
                return MathF.Sqrt(ry * ry + 2f * rOverH + 1f) - ry;
            }

            static Vec3 ExpVec3(Vec3 v) => new(MathF.Exp(v.X), MathF.Exp(v.Y), MathF.Exp(v.Z));

            static Vec3 EvaluatePhysicallyBasedUpper(
                float dirY,
                float cosTheta,
                Vec3 betaR,
                Vec3 betaM,
                Vec3 betaOzone,
                float rayleighScale,
                float mieScale,
                float multiScatterScale,
                float g,
                float g2,
                Vec3 sunColor,
                Vec3 sunTrans,
                float sunTwilight,
                Vec3 horizonTint,
                Vec3 zenithTint,
                float shiftPower,
                Vec3 spaceAirglow,
                float intensity)
            {
                float airR = SphericalAirmass(dirY, rayleighScale);
                float airM = SphericalAirmass(dirY, mieScale);
                float airO = SphericalAirmass(dirY, 60f);
                var tauR = betaR * airR;
                var tauM = betaM * airM;
                var tauO = betaOzone * airO;
                var transmittance = ExpVec3(-(tauR + tauM + tauO));

                float phaseR = (3f / (16f * MathF.PI)) * (1f + cosTheta * cosTheta);
                float mieDenom = MathF.Max(1f + g2 - 2f * g * cosTheta, 1e-4f);
                float phaseM = (1f - g2) / (4f * MathF.PI * mieDenom * MathF.Sqrt(mieDenom));

                var sigmaT = Vec3.Max(tauR + tauM + tauO, new Vec3(1e-4f));
                var singleScatter = sunColor * sunTrans * ((tauR * phaseR + tauM * phaseM) / sigmaT) * (Vec3.One - transmittance);
                var multiScatter = sunColor * (sunTrans * 0.12f + new Vec3(0.04f) * sunTwilight) * (Vec3.One - ExpVec3(-(tauR * 0.85f + tauM * 0.5f))) * multiScatterScale;
                var sky = (singleScatter * 3.5f + multiScatter) * intensity;

                float zenithT = MathF.Pow(Math.Clamp(dirY, 0f, 1f), shiftPower);
                var tint = Vec3.Lerp(horizonTint, zenithTint, zenithT);
                return sky * tint + spaceAirglow * transmittance;
            }
        }

        private bool DrawHdrpSkyBackdrop(
            GpuTextureHandle colorTarget,
            GpuTextureHandle depthTarget,
            SceneFrameContext frameCtx)
        {
            bool heightFog = frameCtx.HdrpFog.Enabled && !frameCtx.AdvancedPostFx.HasVolumetricFog;
            var camHdrp = frameCtx.SceneLighting?.Camera?.Hdrp;
            var clearMode = camHdrp?.ClearColorMode ?? Scene3DHdrpClearColorMode.Sky;
            if (clearMode == Scene3DHdrpClearColorMode.None)
            {
                return false;
            }
            if (!frameCtx.Options.EnableSkybox && !heightFog && clearMode != Scene3DHdrpClearColorMode.Color)
            {
                return false;
            }

            bool solidColor = clearMode == Scene3DHdrpClearColorMode.Color
                || (heightFog && (!frameCtx.Options.EnableSkybox || !frameCtx.HasHdrpSky));
            bool studioBackdrop = !solidColor
                && !frameCtx.HasHdrpSky
                && frameCtx.HasHdrpLightingIbl
                && frameCtx.SceneLighting is { UseSceneLights: false }
                && !HasExplicitHdrpSkyNoneOverride(frameCtx.SceneLighting?.Environment?.HdrpVolumes);
            if (!solidColor && !frameCtx.HasHdrpVolumeState && !studioBackdrop)
            {
                return false;
            }
            if (!solidColor && !frameCtx.HasHdrpSky && !studioBackdrop)
            {
                return false;
            }

            EnsureHdrpSkyResources();
            if (!studioBackdrop && heightFog && _depthTexture.IsValid)
            {
                DrawHdrpSkyWithFog(colorTarget, solidColor, camHdrp?.BackgroundColorHdr ?? Vec4.Zero, frameCtx);
                return true;
            }

            var relView = HdrpDeferredLighting.RelativeView(frameCtx.View);
            if (!System.Numerics.Matrix4x4.Invert(relView * frameCtx.RenderProjection, out var invVp))
            {
                invVp = System.Numerics.Matrix4x4.Identity;
            }

            var viewForward = HdrpDeferredLighting.ViewForward(frameCtx.View, frameCtx.RenderProjection);
            float skyExposure = studioBackdrop ? 1f : frameCtx.HdrpExposureMultiplier;
            float skyAutoExposure = !studioBackdrop && frameCtx.HdrpAutoExposureActive ? 1f : 0f;
            var cb = new HdrpSkyBackdropCb
            {
                InvViewProj = invVp,
                SkyParams = new Vec4(skyExposure, solidColor ? 1f : 0f, viewForward.W, skyAutoExposure),
                BackgroundColorHdr = camHdrp?.BackgroundColorHdr ?? Vec4.Zero,
                OrthoForward = new Vec4(-viewForward.X, -viewForward.Y, -viewForward.Z, 0f)
            };
            _device.UpdateBuffer<HdrpSkyBackdropCb>(_hdrpSkyBackdropCb, [cb]);

            var skyCube = frameCtx.HdrpSkyCube.IsValid ? frameCtx.HdrpSkyCube : EnsureHdrpBlackCube();
            var expTex = _hdrpExposureTexture.IsValid ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: colorTarget,
                DepthTarget: depthTarget,
                Pipeline: depthTarget.IsValid ? _hdrpSkyBackdropDepthPipeline : _hdrpSkyBackdropPipeline,
                ViewportX: vpX,
                ViewportY: vpY,
                ViewportWidth: vpW,
                ViewportHeight: vpH));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, HdrpSkyBackdropCb.Slot, _hdrpSkyBackdropCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, skyCube);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, expTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            return true;
        }

        private void DrawHdrpSkyWithFog(
            GpuTextureHandle colorTarget,
            bool solidColor,
            Vec4 backgroundColorHdr,
            SceneFrameContext frameCtx)
        {
            if (!_hdrpResolvePipeline.IsValid)
                _hdrpResolvePipeline = CreateDeferredResolvePipeline(HdrpDeferredLighting.SceneFragment.Value);

            Span<Vec4> cb = stackalloc Vec4[HdrpDeferredLighting.SceneConstantVectorCount];
            cb.Clear();
            HdrpDeferredLighting.WriteCamera(cb, frameCtx.View, frameCtx.RenderProjection, frameCtx.Width, frameCtx.Height);
            cb[9] = new(frameCtx.HdrpAutoExposureActive ? -1f : frameCtx.HdrpExposureMultiplier, 0f, SkyboxCubemapMips - 1, Bits(255u));
            FillHdrpFogAndExtraResolveCb(cb, frameCtx, skyOnlyPass: true, skySolidColor: solidColor, skyBackgroundHdr: backgroundColorHdr);

            if (!_hdrpResolveCb.IsValid)
                _hdrpResolveCb = _device.CreateBuffer<Vec4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<Vec4>(_hdrpResolveCb, cb);

            var skyCube = frameCtx.HdrpSkyCube.IsValid ? frameCtx.HdrpSkyCube : EnsureHdrpBlackCube();
            var expTex = _hdrpExposureTexture.IsValid ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
            _device.ClearBindings();
            // On Direct3D 11, copy the active DepthStencil surface into the non-DSV depth SRV texture before
            // sampling it in the sky-with-fog pixel shader so compressed depth metadata is resolved cleanly.
            var depthSrv = _depthTexture;
            if (_device.BackendKind == ShaderPreviewBackendKind.Direct3D11 && _depthCopy.Image.IsValid)
            {
                CopyCameraDepth(CameraDepthViews.Texture2D);
                depthSrv = _depthCopy.Image;
            }
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: colorTarget,
                DepthTarget: default,
                Pipeline: _hdrpResolvePipeline,
                ViewportX: vpX,
                ViewportY: vpY,
                ViewportWidth: vpW,
                ViewportHeight: vpH));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpResolveCb);
            ReadOnlySpan<int> unusedSlots = [0, 1, 2, 3, 5, 6, 7, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18];
            for (int i = 0; i < unusedSlots.Length; i++)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, unusedSlots[i], default);
            }
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, depthSrv);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 8, skyCube);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 19, expTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        private void FillHdrpFogAndExtraResolveCb(
            Span<Vec4> cb,
            SceneFrameContext frameCtx,
            bool skyOnlyPass,
            bool skySolidColor,
            Vec4 skyBackgroundHdr)
        {
            var fog = frameCtx.HdrpFog;

            // cb[14]: _ActiveProbeCount, _FogEnabled, _SkyOnlyPass, _SkyClearMode
            cb[14] = new Vec4(
                Bits(skyOnlyPass ? 0u : frameCtx.HdrpActiveProbeCount),
                Bits(fog.Enabled && !frameCtx.AdvancedPostFx.HasVolumetricFog ? 1u : 0u),
                Bits(skyOnlyPass ? 1u : 0u),
                Bits(skySolidColor ? 1u : 0u));

            // cb[15]: _CookieAtlasSize
            cb[15] = _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                ? new Vec4(HdrpCookieAtlasSize, HdrpCookieAtlasSize, 1f / HdrpCookieAtlasSize, 1f / HdrpCookieAtlasSize)
                : Vec4.One;

            // cb[16..19]: _FogColorAndMode, _FogHeightAndExtinction, _FogMipAndMaxDist, _SkyBackgroundColor
            cb[16] = new Vec4(fog.FogColor.X, fog.FogColor.Y, fog.FogColor.Z, fog.ColorMode);
            cb[17] = new Vec4(fog.HeightFogBaseHeightRWS, fog.HeightFogExponents.X, fog.HeightFogExponents.Y, fog.HeightFogBaseExtinction);
            cb[18] = new Vec4(fog.MipFogParameters.X, fog.MipFogParameters.Y, fog.MipFogParameters.Z, fog.MaxFogDistance);
            cb[19] = new Vec4(skyBackgroundHdr.X, skyBackgroundHdr.Y, skyBackgroundHdr.Z, SkyboxCubemapMips - 1);

            FillHdrpScreenLighting(cb[20..28], frameCtx, skyOnlyPass);
        }

        private static void FillHdrpScreenLighting(Span<Vec4> cb, SceneFrameContext frameCtx, bool skyOnlyPass)
        {
            var relVp = HdrpDeferredLighting.RelativeView(frameCtx.View) * frameCtx.RenderProjection;
            MemoryMarshal.Write(MemoryMarshal.AsBytes(cb[..4]), in relVp);
            cb[4] = new Vec4(
                frameCtx.RenderProjection.M31,
                frameCtx.RenderProjection.M32,
                frameCtx.RenderProjection.M33,
                frameCtx.RenderProjection.M34);

            // cb[5..7]: _ContactShadowParams0/1/2 (.w on cb[7] encodes SSAO DirectLightingStrength; <0 = SSAO disabled)
            float ssaoDirectStrength = !skyOnlyPass && frameCtx.HdrpSsaoReady && frameCtx.HasHdrpVolumeState
                ? Math.Clamp(frameCtx.HdrpVolumeState.AmbientOcclusion.DirectLightingStrength, 0f, 1f)
                : -1f;
            if (!skyOnlyPass
                && frameCtx.Options.EnableShadows
                && frameCtx.HasHdrpVolumeState
                && frameCtx.HdrpVolumeState.ContactShadows is { Enable: true, Opacity: > 1e-4f, Length: > 1e-4f } cs)
            {
                float maxDist = MathF.Max(cs.MaxDistance, 0.05f);
                float minDist = Math.Clamp(cs.MinDistance, 0f, maxDist);
                float fadeDist = Math.Clamp(cs.FadeDistance, 1e-4f, maxDist);
                float fadeInDist = Math.Clamp(cs.FadeInDistance, 1e-6f, maxDist);
                float distScale = float.IsFinite(cs.DistanceScaleFactor) ? Math.Clamp(cs.DistanceScaleFactor, 0f, 1f) : 0.5f;
                float rayBias = float.IsFinite(cs.RayBias) ? Math.Clamp(cs.RayBias, 0f, 1f) * 0.01f : 0.002f;
                float thickness = float.IsFinite(cs.ThicknessScale) ? Math.Clamp(cs.ThicknessScale, 0.02f, 1f) * 10f : 1.5f;
                int samples = cs.SampleCount;

                cb[5] = new Vec4(MathF.Max(cs.Length, 1e-4f), Math.Clamp(cs.Opacity, 0f, 1f), distScale, rayBias);
                cb[6] = new Vec4(minDist, maxDist, 1f / fadeDist, 1f / fadeInDist);
                cb[7] = new Vec4(thickness, samples, 1f, ssaoDirectStrength);
            }
            else
            {
                cb[5] = default;
                cb[6] = default;
                cb[7] = new Vec4(0f, 0f, 0f, ssaoDirectStrength);
            }
        }

        private int ResolveHdrpGeneration(SceneFrameContext frameCtx)
        {
            if (frameCtx.ResolvedHdrpFrameSettings is { HdrpGeneration: > 0 } resolvedGen)
                return resolvedGen.HdrpGeneration;
            if (frameCtx.SceneLighting?.Environment?.HdrpSettings is { HdrpGeneration: > 0 } envGen)
                return envGen.HdrpGeneration;
            if (_hdrpDecalSettings is { HdrpGeneration: > 0 } decGen)
                return decGen.HdrpGeneration;
            if (_hdrpDeferredScratch.Count > 0
                && TryGetMaterial(_hdrpDeferredScratch[0].MaterialKey, out var mat)
                && mat.Scene.HdrpSettings is { HdrpGeneration: > 0 } matGen)
                return matGen.HdrpGeneration;
            return 14;
        }
    }
}
