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
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using BitOperations = System.Numerics.BitOperations;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private void ResolveUrpGBuffer(SceneFrameContext frame, bool usesOctahedralNormals, bool needsFallbackIbl)
        {
            EnsureUrpDeferredResolveResources();
            EnsureFallbackPbrResources();

            bool shadowActive = frame.ShadowActive && _shadowMap.IsValid && frame.MainLightShadowStrength > 1e-4f;
            bool ssaoActive = frame.UrpSsaoReady && _urpAoTexture.IsValid;
            bool hasSpecCube = frame.DefaultSpecCube.Image.IsValid;
            int additionalCount = frame.PackedAdditionalLinear.Count;
            int fogMode = UrpDeferredLighting.ComputeFogMode(frame.ActiveFogMode, frame.Options.EnableFog);
            float ssaoDirectStrength = frame.UrpSsaoReady
                ? frame.UrpSsaoDirectLightingStrength
                : (frame.SceneLighting?.Environment?.UrpSettings?.SsaoDirectLightingStrength ?? 0.25f);

            Span<NumericsVector4> cb = stackalloc NumericsVector4[UrpDeferredLighting.SceneConstantVectorCount];
            UrpDeferredLighting.WriteSceneResolveConstants(
                cb,
                in frame.InvViewProj,
                in frame.WorldToShadow0,
                frame.Eye,
                frame.MainLightDirLH,
                frame.MainLightColorLinear,
                frame.MainLightShadowStrength,
                frame.MainLightSoftShadows,
                frame.MainLightShadowNormalBias,
                shadowActive,
                frame.PackedShadows.ShadowmapSize,
                frame.AmbientSkyLinear,
                frame.AmbientGroundLinear,
                frame.AmbientEquatorLinear,
                needsFallbackIbl ? 1f : 0f,
                ssaoActive,
                ssaoDirectStrength,
                usesOctahedralNormals
                    ? UrpDeferredLighting.NormalEncodingOctahedral888
                    : UrpDeferredLighting.NormalEncodingRawSigned,
                additionalCount,
                frame.FogColorLinear,
                frame.FogParamsLinear,
                fogMode,
                frame.DefaultSpecCubeHdrLinear,
                hasSpecCube);
            _device.UpdateBuffer<NumericsVector4>(_urpGbufferResolveCb, cb);

            var shadowTex = shadowActive ? _shadowMap : _fallbackEmptyShadowMap;
            var shadowCmp = shadowActive && _shadowComparisonSampler.IsValid
                ? _shadowComparisonSampler
                : _fallbackShadowCmpSampler;
            var ssaoTex = ssaoActive ? _urpAoTexture : EnsureHdrpWhite2D();
            var specCubeTex = hasSpecCube ? frame.DefaultSpecCube.Image : EnsureHdrpBlackCube();
            var additionalLightsSb = GetOrUpdateDynamicAdditionalLightsBuffer(
                frame, UrpRenderPipelineProvider.AdditionalLightStructBytesLegacy);

            ReadOnlySpan<GpuTextureHandle> inputs =
            [
                _gbuffer0,
                _gbuffer1,
                _gbuffer2,
                _gbuffer3,
                _depthTexture,
                shadowTex,
                ssaoTex,
                specCubeTex
            ];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured = [(8, additionalLightsSb)];
            DrawDeferredResolve(
                frame,
                _urpGbufferResolvePipeline,
                _urpGbufferResolveCb,
                inputs,
                sampler: _urpGbufferResolveSampler,
                structuredInputs: structured,
                secondarySampler: shadowCmp);
        }

        private void ResolveBuiltInGBuffer(SceneFrameContext frame, List<Scene3DShaderDraw>? builtinDeferredOverride = null)
        {
            var builtinList = builtinDeferredOverride ?? _builtinDeferredScratch;
            EnsureSceneDeferredResolveResources();
            if (!_builtinGbufferResolvePipeline.IsValid)
            {
                _builtinGbufferResolvePipeline = CreateDeferredResolvePipeline(SceneRendererBuiltinShaders.CreateStage(BuiltInSceneDeferredResolvePsBytecode.Value));
                _builtinGbufferResolveCb = _device.CreateBuffer<NumericsVector4>([default, default, default, default], PreviewBufferKind.Constant, mutable: true);
            }
            bool targetIsLinear = frame.Options.UnifiedMode || _linearTargets;
            bool firstIsGamma = builtinList.Count > 0 && !GetMaterialByKey(builtinList[0].MaterialKey).IsLinear;
            bool convertGammaToLinear = targetIsLinear && firstIsGamma;
            var lightColor = targetIsLinear ? frame.MainLightColorLinear : frame.MainLightColorGamma;
            var ambient = targetIsLinear ? frame.AmbientEquatorLinear : ToSrgbVector(frame.AmbientEquatorLinear);
            ReadOnlySpan<NumericsVector4> cb =
            [
                new(frame.MainLightDirLH, 0f),
                new(lightColor, 1f),
                new(ambient, 1f),
                new(convertGammaToLinear ? 1f : 0f, convertGammaToLinear ? 0f : 1f, 0f, 0f)
            ];
            _device.UpdateBuffer<NumericsVector4>(_builtinGbufferResolveCb, cb);
            DrawDeferredResolve(frame, _builtinGbufferResolvePipeline, _builtinGbufferResolveCb,
                [_gbuffer0, _gbuffer2, _gbuffer3], _gbufferResolveSampler);
        }

        private GpuTextureHandle _hdrpLtcLutImage;
        private GpuTextureHandle _hdrpFgdLutImage;

        private GpuTextureHandle GetHdrpFgdLut()
        {
            if (!_hdrpFgdLutImage.IsValid)
                _hdrpFgdLutImage = GetOrUploadSharedTexture(HdrpDeferredLighting.PreintegratedFgd, "__hdrp_fgd_lut").Image;
            return _hdrpFgdLutImage;
        }

        private void ResolveHdrpGBuffer(SceneFrameContext frame, List<Scene3DShaderDraw>? hdrpDeferredOverride = null)
        {
            var hdrpList = hdrpDeferredOverride ?? _hdrpDeferredScratch;
            var lightColor = frame.MainLightColorLinear;
            if (frame.SceneLighting is { UseSceneLights: true } lighting)
            {
                lightColor = lighting.MainLightInfo is { Kind: LightType.Directional, IsRealtimeContributor: true } sun
                    ? SrgbVectorToLinear(sun.EffectiveColorRgb) * sun.Intensity : NumericsVector3.Zero;
            }
            Span<NumericsVector4> cb = stackalloc NumericsVector4[HdrpDeferredLighting.SceneConstantVectorCount];
            cb.Clear();
            cb[0] = new(frame.MainLightDirLH, HdrpRenderPipelineProvider.DirectionalMinRoughness(
                frame.SceneLighting?.MainLightInfo?.Hdrp?.AngularDiameter ?? Scene3DHdrpLight.DefaultAngularDiameter));
            cb[1] = new(lightColor, 1);
            HdrpDeferredLighting.WriteCamera(cb, frame.View, frame.RenderProjection, frame.Width, frame.Height);
            bool layers = GetMaterialByKey(hdrpList[0].MaterialKey).Scene.HdrpSettings is { LightLayers: true };
            int hdrpGen = ResolveHdrpGeneration(frame);
            if (!_hdrpResolvePipeline.IsValid)
                _hdrpResolvePipeline = CreateDeferredResolvePipeline(HdrpDeferredLighting.SceneFragment.Value);
            uint lightMask = frame.SceneLighting?.MainLightInfo?.RenderingLayerMask ?? 0xFFFFu;
            uint tileWords = PrepareHdrpLightTiles(frame);
            cb[8] = new(Bits(lightMask & 0xFFFFu), Bits(tileWords), Bits(layers ? 1u : 0u), Bits(HdrpLobes(frame.SceneLighting?.MainLightInfo?.Hdrp)));
            bool hasIbl = frame.HdrpDeferredIblCube.IsValid && frame.HdrpDeferredIblIntensity > 0f;
            cb[9] = new(
                frame.HdrpAutoExposureActive ? -1f : frame.HdrpExposureMultiplier,
                hasIbl ? frame.HdrpDeferredIblIntensity : 0f,
                hasIbl ? frame.HdrpDeferredIblMaxMip : 0f,
                Bits(frame.HdrpDeferredIblLayers & 0xFFFFu));
            cb[10] = frame.HdrpCascadeShadowAtlasSize;
            cb[11] = frame.HdrpShadowAtlasSize;
            cb[12] = new(frame.HdrpDirectionalShadowTintLinear, frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowDimmer : 0f);
            cb[13] = new(
                Bits(unchecked((uint)(frame.HdrpDirectionalShadowActive ? frame.HdrpDirectionalShadowIndex : -1))),
                Bits(frame.HdrpDirectionalShadowActive ? frame.HdrpCascadeShadowCount : 0u),
                frame.HdrpDirectionalShadowPenumbraTint,
                Bits((uint)hdrpGen));
            var camHdrp = frame.SceneLighting?.Camera?.Hdrp;
            FillHdrpFogAndExtraResolveCb(cb, frame, skyOnlyPass: false,
                skySolidColor: camHdrp?.ClearColorMode == Scene3DHdrpClearColorMode.Color,
                skyBackgroundHdr: camHdrp?.BackgroundColorHdr ?? NumericsVector4.Zero);

            if (!_hdrpResolveCb.IsValid)
                _hdrpResolveCb = _device.CreateBuffer<NumericsVector4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<NumericsVector4>(_hdrpResolveCb, cb);

            EnsureCubemapBakeResources();
            EnsureHdrpShadowBaseResources();
            if (!_hdrpDiffusionProfilesCb.IsValid)
                UpdateHdrpDiffusionProfiles(frame.SceneLighting?.Environment?.HdrpVolumes?.DiffusionProfiles, frame);
            if (!_hdrpLtcLutImage.IsValid)
                _hdrpLtcLutImage = GetOrUploadSharedTexture(HdrpLtcLut.Texture, "__hdrp_ltc_lut").Image;
            var fgd = GetHdrpFgdLut();

            var envCube = hasIbl ? frame.HdrpDeferredIblCube : EnsureHdrpBlackCube();
            var cascadeAtlas = frame.HdrpDirectionalShadowActive && _hdrpCascadeShadowAtlas.IsValid
                ? _hdrpCascadeShadowAtlas : _hdrpShadowDummyDepth;
            var punctualAtlas = frame.HdrpPunctualShadowActive && _hdrpPunctualShadowAtlas.IsValid
                ? _hdrpPunctualShadowAtlas : _hdrpShadowDummyDepth;
            var cookieAtlas = _hdrpCookieAtlas.IsValid && _hdrpCookieTiles.Count > 0
                ? _hdrpCookieAtlas : EnsureHdrpWhite2D();
            var probeCubes = frame.HdrpActiveProbeCount > 0 && _hdrpActiveProbeCubeArray.IsValid
                ? _hdrpActiveProbeCubeArray : EnsureHdrpBlackCubeArray();
            var aoTex = frame.HdrpSsaoReady && _hdrpAoTexture.IsValid
                ? _hdrpAoTexture : EnsureHdrpBlack2DArray();
            var expTex = _hdrpExposureTexture.IsValid
                ? _hdrpExposureTexture : EnsureHdrpNeutralAutoExpTexture();

            ReadOnlySpan<GpuTextureHandle> inputs = [_gbuffer0, _gbuffer1, _gbuffer2, _gbuffer3, _depthTexture, layers ? _hdrpLightLayerTarget : default];
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structured =
            [
                (6, tileWords == 0 ? default : _hdrpLightBuffer),
                (7, tileWords == 0 ? default : _hdrpTileBuffer),
                (11, _hdrpDirectionalShadowDataBuffer),
                (12, _hdrpShadowDatasBuffer),
                (16, _hdrpActiveProbesBuffer)
            ];
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures =
                [(8, envCube), (9, cascadeAtlas), (10, punctualAtlas), (13, _hdrpLtcLutImage), (14, fgd), (15, cookieAtlas), (17, probeCubes), (18, aoTex), (19, expTex)];
            DrawDeferredResolve(frame, _hdrpResolvePipeline, _hdrpResolveCb, inputs,
                sampler: _cubemapLinearClampSampler,
                structuredInputs: structured,
                extraTextures: extraTextures,
                secondarySampler: _hdrpShadowComparisonSampler,
                secondaryConstants: _hdrpDiffusionProfilesCb);
        }

        private void DrawDeferredResolve(SceneFrameContext frame, GpuGraphicsPipelineHandle pipeline, GpuBufferHandle constants,
            ReadOnlySpan<GpuTextureHandle> inputs, GpuSamplerHandle sampler = default,
            ReadOnlySpan<(int Slot, GpuBufferHandle Buffer)> structuredInputs = default,
            ReadOnlySpan<(int Slot, GpuTextureHandle Texture)> extraTextures = default,
            GpuSamplerHandle secondarySampler = default,
            GpuBufferHandle secondaryConstants = default)
        {
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: pipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frame.Width,
                ViewportHeight: frame.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, constants);
            if (secondaryConstants.IsValid)
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, secondaryConstants);
            for (int slot = 0; slot < inputs.Length; slot++)
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, inputs[slot]);
            foreach (var (slot, texture) in extraTextures)
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, slot, texture);
            }
            foreach (var (slot, buffer) in structuredInputs)
            {
                _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, slot, buffer);
            }
            if (sampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            if (secondarySampler.IsValid)
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, secondarySampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
        }

        private static byte[] BuildSceneDeferredResolvePsDxbc()
        {
            // Pixel shader matching SceneRendererBuiltinShaders.FullscreenVs output (SV_Position + TEXCOORD0 float2):
            //   r1 = sample(t1, s0, v1.xy)          // GBuffer2 (normal; cleared to -2 sentinel)
            //   r3.x = lt(r1.x, -1.5)
            //   discard_nz r3.x                      // preserve skybox & forward opaques
            //   r0 = sample(t0, s0, v1.xy)          // GBuffer0 (albedo)
            //   r2 = sample(t2, s0, v1.xy)          // GBuffer3 (GI / emission)
            //   r3.x = dp3(r1.xyz, cb0[0].xyz)      // NdotL
            //   r3.x = max(r3.x, 0.0)
            //   r3.xyz = mad(cb0[1].xyz, r3.xxx, cb0[2].xyz) // MainLightColor * NdotL + Ambient
            //   o0.xyz = mad(r0.xyz, r3.xyz, r2.xyz)
            //   o0.w = mov(1.0)
            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 3)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint neg1p5F = BitConverter.SingleToUInt32Bits(-1.5f);

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                // dcl_constantbuffer cb0[3], immediateIndexed
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 3u,
                // dcl_sampler s0, mode_default
                (3u << 24) | 90u, (1u << 20) | (6u << 12), 0u,
                // dcl_resource_texture2d (float,float,float,float) t0, t1, t2
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 0u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 1u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 2u, 0x5555u,
                // dcl_input_ps linear v1.xy
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                // dcl_output o0.xyzw
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                // dcl_temps 4
                (2u << 24) | 104u, 4u,
                // sample r1.xyzw, v1.xyxx, t1.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 1u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 1u, (1u << 20) | (6u << 12), 0u,
                // lt r3.x, r1.x, l(-1.5)
                (7u << 24) | 49u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 1u, (1u << 0) | (4u << 12), neg1p5F,
                // discard_nz r3.x
                (3u << 24) | (1u << 18) | 13u, EncodeSelect1(0, 0), 3u,
                // sample r0.xyzw, v1.xyxx, t0.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 0u, (1u << 20) | (6u << 12), 0u,
                // sample r2.xyzw, v1.xyxx, t2.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 2u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 2u, (1u << 20) | (6u << 12), 0u,
                // dp3 r3.x, r1.xyzx, cb0[0].xyzx
                (8u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeCbSrc(0x24), 0u, 0u,
                // max r3.x, r3.x, l(0.0)
                (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), zeroF,
                // mad r3.xyz, cb0[1].xyzx, r3.xxxx, cb0[2].xyzx
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeCbSrc(0x24), 0u, 1u, EncodeSrc(0, 0x00), 3u, EncodeCbSrc(0x24), 0u, 2u,
                // mad o0.xyz, r0.xyzx, r3.xyzx, r2.xyzx
                (9u << 24) | 50u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 3u, EncodeSrc(0, 0x24), 2u,
                // mov o0.w, l(1.0)
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                // ret
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            return PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;

            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static uint EncodeSelect1(uint regType, uint comp) =>
                (1u << 20) | (regType << 12) | (comp << 4) | (2u << 2) | 2u;

            static uint EncodeCbSrc(uint swizzle) =>
                (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;

            static byte[] ToBytes(uint[] words)
            {
                var bytes = new byte[words.Length * 4];
                for (int i = 0; i < words.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
                }
                return bytes;
            }
        }

        private static byte[] BuildBuiltInSceneDeferredResolvePsDxbc()
        {
            // Built-in Deferred GBuffer resolve (matches SceneRendererBuiltinShaders.FullscreenVs):
            //   r1 = sample(t1, s0, v1.xy)          // GBuffer2 (normal * 0.5 + 0.5; cleared to -2 sentinel)
            //   discard if r1.x < -1.5
            //   r1.xyz = normalize(r1.xyz * 2 - 1)
            //   r0 = sample(t0, s0, v1.xy)          // GBuffer0 (diffuse rgb, occlusion a)
            //   r2 = sample(t2, s0, v1.xy)          // GBuffer3 (emission / GI rgb)
            //   Optional exact UnityCG GammaToLinearSpace polynomial on r0 & r2 when cb0[3].x == 1.0
            //   ndotl = max(dot(r1.xyz, cb0[0].xyz), 0.0)
            //   o0.xyz = r0.xyz * (cb0[1].xyz * ndotl + cb0[2].xyz * r0.a) + r2.xyz
            byte[] psIsgn = BuildSkySignatureChunk([("SV_Position", 0, 1, 3, 0, 15), ("TEXCOORD", 0, 0, 3, 1, 3)]);
            byte[] psOsgn = BuildSkySignatureChunk([("SV_Target", 0, 0, 3, 0, 15)]);
            uint zeroF = 0u;
            uint oneF = BitConverter.SingleToUInt32Bits(1.0f);
            uint twoF = BitConverter.SingleToUInt32Bits(2.0f);
            uint negOneF = BitConverter.SingleToUInt32Bits(-1.0f);
            uint neg1p5F = BitConverter.SingleToUInt32Bits(-1.5f);
            uint epsF = BitConverter.SingleToUInt32Bits(1e-6f);
            uint g0F = BitConverter.SingleToUInt32Bits(0.305306011f);
            uint g1F = BitConverter.SingleToUInt32Bits(0.682171111f);
            uint g2F = BitConverter.SingleToUInt32Bits(0.012522878f);

            uint[] psWords =
            [
                ((uint)ShaderPreviewProgramKind.Pixel << 16) | 0x0040u, 0u,
                // dcl_constantbuffer cb0[4], immediateIndexed
                (4u << 24) | 89u, (2u << 20) | (8u << 12), 0u, 4u,
                // dcl_sampler s0, mode_default
                (3u << 24) | 90u, (1u << 20) | (6u << 12), 0u,
                // dcl_resource_texture2d (float,float,float,float) t0, t1, t2
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 0u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 1u, 0x5555u,
                (4u << 24) | (3u << 11) | 88u, (1u << 20) | (7u << 12), 2u, 0x5555u,
                // dcl_input_ps linear v1.xy
                (3u << 24) | (2u << 11) | 98u, EncodeDst(1, 0x3), 1u,
                // dcl_output o0.xyzw
                (3u << 24) | 101u, EncodeDst(2, 0xF), 0u,
                // dcl_temps 5
                (2u << 24) | 104u, 5u,
                // sample r1.xyzw, v1.xyxx, t1.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 1u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 1u, (1u << 20) | (6u << 12), 0u,
                // lt r3.x, r1.x, l(-1.5)
                (7u << 24) | 49u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 1u, (1u << 0) | (4u << 12), neg1p5F,
                // discard_nz r3.x
                (3u << 24) | (1u << 18) | 13u, EncodeSelect1(0, 0), 3u,
                // mad r1.xyz, r1.xyzx, l(2, 2, 2, 0), l(-1, -1, -1, 0)
                (15u << 24) | 50u, EncodeDst(0, 0x7), 1u, EncodeSrc(0, 0x24), 1u, (2u << 0) | (4u << 12), twoF, twoF, twoF, zeroF, (2u << 0) | (4u << 12), negOneF, negOneF, negOneF, zeroF,
                // dp3 r3.x, r1.xyzx, r1.xyzx; max r3.x, r3.x, l(1e-6); rsq r3.x, r3.x; mul r1.xyz, r1.xyzx, r3.xxxx
                (7u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeSrc(0, 0x24), 1u,
                (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), epsF,
                (5u << 24) | 68u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u,
                (7u << 24) | 56u, EncodeDst(0, 0x7), 1u, EncodeSrc(0, 0x24), 1u, EncodeSrc(0, 0x00), 3u,
                // sample r0.xyzw, v1.xyxx, t0.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 0u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 0u, (1u << 20) | (6u << 12), 0u,
                // sample r2.xyzw, v1.xyxx, t2.xyzw, s0
                (9u << 24) | 69u, EncodeDst(0, 0xF), 2u, EncodeSrc(1, 0x04), 1u, EncodeSrc(7, 0xE4), 2u, (1u << 20) | (6u << 12), 0u,
                // Optional sRGB->linear on r0.xyz via cb0[3].x (1=toLinear) / cb0[3].y (1=keep):
                // max r0.xyz, r0.xyzx, l(0,0,0,0)
                (10u << 24) | 52u, EncodeDst(0, 0x7), 0u, EncodeSrc(0, 0x24), 0u, (2u << 0) | (4u << 12), zeroF, zeroF, zeroF, zeroF,
                // mad r4.xyz, r0.xyzx, l(g0), l(g1)
                (15u << 24) | 50u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 0u, (2u << 0) | (4u << 12), g0F, g0F, g0F, zeroF, (2u << 0) | (4u << 12), g1F, g1F, g1F, zeroF,
                // mad r4.xyz, r0.xyzx, r4.xyzx, l(g2)
                (12u << 24) | 50u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 4u, (2u << 0) | (4u << 12), g2F, g2F, g2F, zeroF,
                // mul r4.xyz, r0.xyzx, r4.xyzx
                (7u << 24) | 56u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 4u,
                // mul r4.xyz, r4.xyzx, cb0[3].xxxx
                (8u << 24) | 56u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 4u, EncodeCbSrc(0x00), 0u, 3u,
                // mad r0.xyz, r0.xyzx, cb0[3].yyyy, r4.xyzx
                (10u << 24) | 50u, EncodeDst(0, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeCbSrc(0x55), 0u, 3u, EncodeSrc(0, 0x24), 4u,
                // Optional sRGB->linear on r2.xyz (emission / GI):
                (10u << 24) | 52u, EncodeDst(0, 0x7), 2u, EncodeSrc(0, 0x24), 2u, (2u << 0) | (4u << 12), zeroF, zeroF, zeroF, zeroF,
                (15u << 24) | 50u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 2u, (2u << 0) | (4u << 12), g0F, g0F, g0F, zeroF, (2u << 0) | (4u << 12), g1F, g1F, g1F, zeroF,
                (12u << 24) | 50u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 2u, EncodeSrc(0, 0x24), 4u, (2u << 0) | (4u << 12), g2F, g2F, g2F, zeroF,
                (7u << 24) | 56u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 2u, EncodeSrc(0, 0x24), 4u,
                (8u << 24) | 56u, EncodeDst(0, 0x7), 4u, EncodeSrc(0, 0x24), 4u, EncodeCbSrc(0x00), 0u, 3u,
                (10u << 24) | 50u, EncodeDst(0, 0x7), 2u, EncodeSrc(0, 0x24), 2u, EncodeCbSrc(0x55), 0u, 3u, EncodeSrc(0, 0x24), 4u,
                // dp3 r3.x, r1.xyzx, cb0[0].xyzx
                (8u << 24) | 16u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x24), 1u, EncodeCbSrc(0x24), 0u, 0u,
                // max r3.x, r3.x, l(0.0)
                (7u << 24) | 52u, EncodeDst(0, 0x1), 3u, EncodeSrc(0, 0x00), 3u, (1u << 0) | (4u << 12), zeroF,
                // mad r3.xyz, cb0[1].xyzx, r3.xxxx, cb0[2].xyzx
                (11u << 24) | 50u, EncodeDst(0, 0x7), 3u, EncodeCbSrc(0x24), 0u, 1u, EncodeSrc(0, 0x00), 3u, EncodeCbSrc(0x24), 0u, 2u,
                // mad o0.xyz, r0.xyzx, r3.xyzx, r2.xyzx
                (9u << 24) | 50u, EncodeDst(2, 0x7), 0u, EncodeSrc(0, 0x24), 0u, EncodeSrc(0, 0x24), 3u, EncodeSrc(0, 0x24), 2u,
                // mov o0.w, l(1.0)
                (5u << 24) | 54u, EncodeDst(2, 0x8), 0u, (1u << 0) | (4u << 12), oneF,
                // ret
                (1u << 24) | 62u
            ];
            psWords[1] = (uint)psWords.Length;
            return PackSkyDxbc([("ISGN", psIsgn), ("OSGN", psOsgn), ("SHDR", ToBytes(psWords))]);

            static uint EncodeDst(uint regType, uint writeMask) =>
                (1u << 20) | (regType << 12) | (writeMask << 4) | 2u;
            static uint EncodeSrc(uint regType, uint swizzle) =>
                (1u << 20) | (regType << 12) | (swizzle << 4) | (1u << 2) | 2u;
            static uint EncodeSelect1(uint regType, uint comp) =>
                (1u << 20) | (regType << 12) | (comp << 4) | (2u << 2) | 2u;
            static uint EncodeCbSrc(uint swizzle) =>
                (2u << 20) | (8u << 12) | (swizzle << 4) | (1u << 2) | 2u;
            static byte[] ToBytes(uint[] words)
            {
                var bytes = new byte[words.Length * 4];
                for (int i = 0; i < words.Length; i++)
                {
                    BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(i * 4), words[i]);
                }
                return bytes;
            }
        }
    }
}
