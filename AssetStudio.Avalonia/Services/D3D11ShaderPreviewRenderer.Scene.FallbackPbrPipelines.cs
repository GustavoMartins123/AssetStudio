#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private static readonly ShaderPreviewStage FallbackPbrVsStage =
            SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrVs);
        private static readonly ShaderPreviewStage FallbackPbrInstancedVsStage =
            SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrInstancedVs);
        private static readonly ShaderPreviewStage FallbackPbrInstancedIndirectVsStage =
            SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrInstancedIndirectVs);

        private readonly Dictionary<(FallbackPbrPipelineKey BaseKey, ShaderPreviewStencil Stencil), GpuGraphicsPipelineHandle> _fallbackPbrStencilPipelines = new();
        private readonly Dictionary<(FallbackPbrPipelineKey BaseKey, ShaderPreviewStencil Stencil), GpuGraphicsPipelineHandle> _fallbackPbrInstancedStencilPipelines = new();
        private readonly Dictionary<(FallbackPbrPipelineKey BaseKey, ShaderPreviewStencil Stencil), GpuGraphicsPipelineHandle> _fallbackPbrInstancedIndirectStencilPipelines = new();

        private static FallbackPbrPipelineStateKey ResolveFallbackPipelineStateKey(
            FallbackPbrMaterialData data,
            ShaderPreviewCull effectiveCull,
            bool transparent)
        {
            bool zWrite = data.ZWrite ?? !transparent;
            var zTest = data.ZTest ?? ShaderPreviewDepth.LEqual;
            byte colorMask = data.ColorMask ?? 15;
            bool alphaToMask = data.AlphaToMask;

            bool blendEnabled;
            ShaderPreviewBlend src;
            ShaderPreviewBlend dst;
            ShaderPreviewBlend srcAlpha;
            ShaderPreviewBlend dstAlpha;
            var blendOp = data.BlendOp ?? ShaderPreviewBlendOp.Add;
            var blendOpAlpha = data.BlendOpAlpha ?? blendOp;

            bool hasExplicitColorBlend = data.SrcBlend.HasValue
                || data.DstBlend.HasValue
                || (data.BlendOp.HasValue && data.BlendOp.Value != ShaderPreviewBlendOp.Add);
            bool hasActiveAlphaBlend = (data.SrcBlendAlpha.HasValue && data.SrcBlendAlpha.Value != ShaderPreviewBlend.One)
                || (data.DstBlendAlpha.HasValue && data.DstBlendAlpha.Value != ShaderPreviewBlend.Zero)
                || (data.BlendOpAlpha.HasValue && data.BlendOpAlpha.Value != ShaderPreviewBlendOp.Add);
            if (hasExplicitColorBlend || hasActiveAlphaBlend)
            {
                src = data.SrcBlend ?? ShaderPreviewBlend.One;
                dst = data.DstBlend ?? ShaderPreviewBlend.Zero;
                bool colorBlendActive = !(src == ShaderPreviewBlend.One && dst == ShaderPreviewBlend.Zero && blendOp == ShaderPreviewBlendOp.Add);
                if (data.SrcBlendAlpha.HasValue || data.DstBlendAlpha.HasValue)
                {
                    srcAlpha = data.SrcBlendAlpha ?? src;
                    dstAlpha = data.DstBlendAlpha ?? dst;
                }
                else
                {
                    bool isExplicitAdditiveOrMultiply = data.IsAdditiveBlend
                        || data.IsMultiplyBlend
                        || dst == ShaderPreviewBlend.One
                        || src == ShaderPreviewBlend.DstColor
                        || dst == ShaderPreviewBlend.SrcColor;
                    if (isExplicitAdditiveOrMultiply)
                    {
                        srcAlpha = ShaderPreviewBlend.Zero;
                        dstAlpha = ShaderPreviewBlend.One;
                    }
                    else
                    {
                        srcAlpha = ShaderPreviewBlend.One;
                        dstAlpha = colorBlendActive ? ShaderPreviewBlend.OneMinusSrcAlpha : ShaderPreviewBlend.Zero;
                    }
                }
                blendEnabled = colorBlendActive
                    || !(srcAlpha == ShaderPreviewBlend.One && dstAlpha == ShaderPreviewBlend.Zero && blendOpAlpha == ShaderPreviewBlendOp.Add);
            }
            else if (data.IsPremultipliedAlpha)
            {
                blendEnabled = true;
                src = ShaderPreviewBlend.One;
                dst = ShaderPreviewBlend.OneMinusSrcAlpha;
                srcAlpha = ShaderPreviewBlend.One;
                dstAlpha = ShaderPreviewBlend.OneMinusSrcAlpha;
            }
            else if (data.IsAdditiveBlend)
            {
                blendEnabled = true;
                src = ShaderPreviewBlend.SrcAlpha;
                dst = ShaderPreviewBlend.One;
                srcAlpha = ShaderPreviewBlend.Zero;
                dstAlpha = ShaderPreviewBlend.One;
            }
            else if (data.IsMultiplyBlend)
            {
                blendEnabled = true;
                src = ShaderPreviewBlend.DstColor;
                dst = ShaderPreviewBlend.Zero;
                srcAlpha = ShaderPreviewBlend.Zero;
                dstAlpha = ShaderPreviewBlend.One;
            }
            else if (data.AlphaMode == 2)
            {
                blendEnabled = true;
                src = ShaderPreviewBlend.SrcAlpha;
                dst = ShaderPreviewBlend.OneMinusSrcAlpha;
                srcAlpha = ShaderPreviewBlend.One;
                dstAlpha = ShaderPreviewBlend.OneMinusSrcAlpha;
            }
            else
            {
                blendEnabled = false;
                src = ShaderPreviewBlend.One;
                dst = ShaderPreviewBlend.Zero;
                srcAlpha = ShaderPreviewBlend.One;
                dstAlpha = ShaderPreviewBlend.Zero;
            }

            return new FallbackPbrPipelineStateKey(
                CullMode: effectiveCull,
                ZWrite: zWrite,
                ZTest: zTest,
                BlendEnabled: blendEnabled,
                SrcBlend: src,
                DstBlend: dst,
                SrcBlendAlpha: srcAlpha,
                DstBlendAlpha: dstAlpha,
                BlendOp: blendOp,
                BlendOpAlpha: blendOpAlpha,
                ColorMask: colorMask,
                AlphaToMask: alphaToMask);
        }

        private static ShaderPreviewState BuildFallbackPbrState(
            FallbackPbrPipelineStateKey key,
            ShaderPreviewStencil? stencil = null) =>
            AdaptStateForReversedZ(new ShaderPreviewState
            {
                Cull = key.CullMode,
                ZTest = key.ZTest,
                ZWrite = key.ZWrite,
                ZClip = true,
                Blend = key.BlendEnabled,
                Source = key.SrcBlend,
                Destination = key.DstBlend,
                SourceAlpha = key.SrcBlendAlpha,
                DestinationAlpha = key.DstBlendAlpha,
                Operation = key.BlendOp,
                AlphaOperation = key.BlendOpAlpha,
                ColorMask = key.ColorMask,
                Stencil = stencil,
                AlphaToMask = key.AlphaToMask
            });

        private GpuGraphicsPipelineHandle GetOrCreateFallbackPbrPipeline(
            Dictionary<FallbackPbrPipelineKey, GpuGraphicsPipelineHandle> cache,
            Dictionary<(FallbackPbrPipelineKey BaseKey, ShaderPreviewStencil Stencil), GpuGraphicsPipelineHandle> stencilCache,
            ShaderPreviewStage vertexStage,
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass,
            bool ssr,
            ShaderPreviewStencil? stencil = null)
        {
            var targetFormats = PbrTargetFormats(pass, ssr);
            var formatsKey = ColorTargetFormatsKey.From(targetFormats);
            var key = new FallbackPbrPipelineKey(
                stateKey,
                frontCounterClockwise,
                vertexLayout,
                pass,
                ssr,
                formatsKey,
                SampleCount: 1);
            if (stencil == null)
            {
                if (cache.TryGetValue(key, out var cached))
                {
                    return cached;
                }
            }
            else if (stencilCache.TryGetValue((key, stencil), out var cachedStencil))
            {
                return cachedStencil;
            }

            var desc = new PreviewGraphicsPipelineDesc(
                Vertex: vertexStage,
                Fragment: GetPbrFragment(pass),
                ColorTargetCount: targetFormats.Length,
                ColorTargetFormats: targetFormats,
                State: BuildFallbackPbrState(stateKey, stencil),
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: false,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: vertexLayout);
            var pipeline = GetOrCreateGraphicsPipelineCore(desc, isDeviceLifetime: true);
            var ownedKey = key with { ColorTargetFormats = formatsKey.ToOwned() };
            if (stencil == null)
            {
                cache.Add(ownedKey, pipeline);
            }
            else
            {
                stencilCache.Add((ownedKey, stencil), pipeline);
            }
            return pipeline;
        }

        private GpuGraphicsPipelineHandle GetFallbackPbrPipeline(
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass, bool ssr) =>
            GetFallbackPbrPipeline(stateKey, frontCounterClockwise, vertexLayout, pass, ssr, stencil: null);

        private GpuGraphicsPipelineHandle GetFallbackPbrPipeline(
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass, bool ssr,
            ShaderPreviewStencil? stencil) =>
            GetOrCreateFallbackPbrPipeline(
                _fallbackPbrPipelines,
                _fallbackPbrStencilPipelines,
                FallbackPbrVsStage,
                stateKey,
                frontCounterClockwise,
                vertexLayout,
                pass,
                ssr,
                stencil);

        private GpuGraphicsPipelineHandle GetFallbackPbrInstancedPipeline(
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass, bool ssr) =>
            GetFallbackPbrInstancedPipeline(stateKey, frontCounterClockwise, vertexLayout, pass, ssr, stencil: null);

        private GpuGraphicsPipelineHandle GetFallbackPbrInstancedPipeline(
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass, bool ssr,
            ShaderPreviewStencil? stencil) =>
            GetOrCreateFallbackPbrPipeline(
                _fallbackPbrInstancedPipelines,
                _fallbackPbrInstancedStencilPipelines,
                FallbackPbrInstancedVsStage,
                stateKey,
                frontCounterClockwise,
                vertexLayout,
                pass,
                ssr,
                stencil);

        private GpuGraphicsPipelineHandle GetFallbackPbrInstancedIndirectPipeline(
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass, bool ssr) =>
            GetFallbackPbrInstancedIndirectPipeline(stateKey, frontCounterClockwise, vertexLayout, pass, ssr, stencil: null);

        private GpuGraphicsPipelineHandle GetFallbackPbrInstancedIndirectPipeline(
            FallbackPbrPipelineStateKey stateKey,
            bool frontCounterClockwise,
            PreviewVertexLayoutKind vertexLayout,
            PbrPass pass, bool ssr,
            ShaderPreviewStencil? stencil) =>
            GetOrCreateFallbackPbrPipeline(
                _fallbackPbrInstancedIndirectPipelines,
                _fallbackPbrInstancedIndirectStencilPipelines,
                FallbackPbrInstancedIndirectVsStage,
                stateKey,
                frontCounterClockwise,
                vertexLayout,
                pass,
                ssr,
                stencil);

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        private int MeasureFallbackInstancesCbRingBytes(int instanceCount) =>
            AlignCbRingSize(instanceCount * FallbackInstanceData.SizeInBytes);

        private unsafe CbRingSlice PackFallbackInstancesToRing(
            nint mappedBase,
            ref int ringWriteOffset,
            ReadOnlySpan<Scene3DShaderDraw> items,
            int startIndex,
            int instanceCount,
            SceneFrameContext frameCtx)
        {
            _ = frameCtx;
            int byteLen = instanceCount * FallbackInstanceData.SizeInBytes;
            int alignedLen = AlignCbRingSize(byteLen);
            int offset = ringWriteOffset;
            ringWriteOffset += alignedLen;

            var first = items[startIndex];
            bool hasLightmap = first.LightmapIndex >= 0 && _lightmaps.ContainsKey(first.LightmapIndex);
            var identitySt = new NumericsVector4(1f, 1f, 0f, 0f);

            var destPtr = (FallbackInstanceData*)(mappedBase + offset);
            for (int i = 0; i < instanceCount; i++)
            {
                ref readonly var draw = ref items[startIndex + i];
                if (!NumericsMatrix4x4.Invert(draw.WorldUnity, out var invWorld))
                {
                    invWorld = NumericsMatrix4x4.Identity;
                }
                var st = draw.LightmapScaleOffset;
                var lmSt = hasLightmap && !(st.X == 0f && st.Y == 0f) ? st : identitySt;
                destPtr[i] = new FallbackInstanceData
                {
                    ObjectToWorld = draw.WorldUnity,
                    WorldToObject = invWorld,
                    LightmapST = lmSt
                };
            }

            if (alignedLen > byteLen)
            {
                new Span<byte>((byte*)(mappedBase + offset + byteLen), alignedLen - byteLen).Clear();
            }

            LastFrameCbRingSliceCount++;
            return new CbRingSlice(offset, alignedLen);
        }

        internal static float ResolveFallbackHdrpExposureScaleValue(bool isHdrpScene, float hdrpExposureMultiplier)
        {
            if (!isHdrpScene)
            {
                return 1f;
            }
            return float.IsFinite(hdrpExposureMultiplier) && hdrpExposureMultiplier > 0f ? hdrpExposureMultiplier : 1f;
        }

        private static float ResolveFallbackHdrpExposureScale(SceneFrameContext frameCtx) =>
            ResolveFallbackHdrpExposureScaleValue(frameCtx.IsHdrpScene, frameCtx.HdrpExposureMultiplier);

        internal static NumericsVector4 ScaleFallbackSpecCubeHdr(NumericsVector4 specCubeHdr, float exposureScale)
        {
            if (MathF.Abs(exposureScale - 1f) <= 1e-6f)
            {
                return specCubeHdr;
            }
            return new NumericsVector4(
                MathF.Max(0f, specCubeHdr.X * exposureScale),
                specCubeHdr.W != 0f && specCubeHdr.Z != 0f ? specCubeHdr.Y * exposureScale : specCubeHdr.Y,
                specCubeHdr.Z,
                specCubeHdr.W);
        }

        internal static NumericsVector3 ResolveFallbackMainLightColorLinearValue(
            bool isHdrpScene,
            NumericsVector3 defaultMainLightColorLinear,
            Scene3DEffectiveLighting? sceneLighting,
            float hdrpExposureScale)
        {
            if (!isHdrpScene)
            {
                return defaultMainLightColorLinear;
            }

            // In HDRP Scene Lights mode, physical directional lights carry Lux intensities (often 1000..130000)
            // which PopulateSceneFrameContext clamped to 16 for URP/Built-in compatibility. Reconstruct the true
            // pre-exposed linear radiance (intensity * linearColor * exposure) so FallbackPBR matches HDRP/Lit.
            // In Studio Lights mode (!UsingSceneLights or no physical MainLightInfo), MainLightColorLinear is
            // already in pre-exposed range and must not be attenuated by physical EV100 exposure.
            if (sceneLighting is { UsingSceneLights: true, MainLightInfo: { IsEnabled: true, IsRealtimeContributor: true } mainInfo })
            {
                float physIntensity = float.IsFinite(mainInfo.Intensity) ? MathF.Max(0f, mainInfo.Intensity) : 0f;
                var linRgb = mainInfo.EffectiveColorLinear;
                return SanitizeColor(linRgb * (physIntensity * hdrpExposureScale), maxChannel: float.MaxValue);
            }

            return defaultMainLightColorLinear;
        }

        private static NumericsVector3 ResolveFallbackMainLightColorLinear(SceneFrameContext frameCtx, float hdrpExposureScale) =>
            ResolveFallbackMainLightColorLinearValue(
                frameCtx.IsHdrpScene,
                frameCtx.MainLightColorLinear,
                frameCtx.SceneLighting,
                hdrpExposureScale);

        private enum PbrPass : byte
        {
            Standard, HdrpLit, HdrpLitProbeBlend, HdrpLitScreen, HdrpLitApv, HdrpLitScreenApv,
            HdrpLitAdvanced, HdrpLitAdvancedScreen, HdrpLitAdvancedApv, HdrpLitAdvancedScreenApv,
            HdrpLitLayered, HdrpLitLayeredScreen, HdrpLitLayeredApv, HdrpLitLayeredScreenApv,
            HdrpLitSubsurface, HdrpLitSubsurfaceScreen, HdrpLitSubsurfaceApv, HdrpLitSubsurfaceScreenApv
        }

        private static readonly PreviewTextureFormat[] LitColorFormat = [PreviewTextureFormat.Rgba16Float];
        private static readonly PreviewTextureFormat[] LitSsrFormats =
            [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.R11G11B10Float, PreviewTextureFormat.R11G11B10Float];
        private static readonly PreviewTextureFormat[] LitSubsurfaceSsrFormats =
            [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba8Unorm,
             PreviewTextureFormat.Rgba8Unorm, PreviewTextureFormat.R11G11B10Float, PreviewTextureFormat.R11G11B10Float];

        private static PreviewTextureFormat[] PbrTargetFormats(PbrPass pass, bool ssr) =>
            UsesSubsurfaceTargets(pass)
                ? (ssr ? LitSubsurfaceSsrFormats : HdrpSubsurfaceFormats)
                : (ssr ? LitSsrFormats : LitColorFormat);

        private PreviewRenderPassDesc CreatePbrRenderPass(SceneFrameContext frame, GpuTextureHandle colorTarget,
            GpuGraphicsPipelineHandle pipeline, PbrPass pass, bool ssr)
        {
            bool scatter = UsesSubsurfaceTargets(pass);
            if (scatter && !frame.HdrpSubsurfaceActive)
                BeginHdrpSubsurface(frame);

            var targets = scatter ? _subsurfaceTargets : null;
            if (ssr)
            {
                if (scatter)
                {
                    _subsurfaceSsrTargets ??= new GpuTextureHandle[5];
                    _subsurfaceTargets!.CopyTo(_subsurfaceSsrTargets, 0);
                    _litSsrTargets!.CopyTo(_subsurfaceSsrTargets, 2);
                    targets = _subsurfaceSsrTargets;
                }
                else
                    targets = _litSsrTargets;
            }

            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frame.SceneLighting, frame.Width, frame.Height);
            return new PreviewRenderPassDesc(colorTarget, _depthTexture, pipeline, vpX, vpY, vpW, vpH,
                AdditionalColorTargets: targets);
        }

        private static bool NeedsProbeBlend(in DrawContext draw) =>
            draw.HdrpFirstProbe != null || draw.HdrpSecondProbe != null;

        private static PbrPass SelectPbrPass(SceneFrameContext frame, FallbackSceneMaterial material, in DrawContext draw) =>
            !UsesHdrpLit(frame, material) ? PbrPass.Standard :
            material.HdrpLit is { UsesLayeredPass: true } ? (frame.HdrpLitApv && draw.Lightmap is not { Color.Image.IsValid: true }
                ? (frame.HdrpLitScreenActive ? PbrPass.HdrpLitLayeredScreenApv : PbrPass.HdrpLitLayeredApv)
                : (frame.HdrpLitScreenActive ? PbrPass.HdrpLitLayeredScreen : PbrPass.HdrpLitLayered)) :
            frame.HdrpSubsurfaceSamples > 0 && !material.Transparent && material.HdrpLit?.Material is
                { Feature: HdrpLitFeature.Subsurface, SubsurfaceMask: > 0, DiffusionProfileHash: > 0 }
                ? (frame.HdrpLitApv
                    ? (frame.HdrpLitScreenActive ? PbrPass.HdrpLitSubsurfaceScreenApv : PbrPass.HdrpLitSubsurfaceApv)
                    : (frame.HdrpLitScreenActive ? PbrPass.HdrpLitSubsurfaceScreen : PbrPass.HdrpLitSubsurface)) :
            material.HdrpLit != null ? (frame.HdrpLitApv
                ? (frame.HdrpLitScreenActive ? PbrPass.HdrpLitAdvancedScreenApv : PbrPass.HdrpLitAdvancedApv)
                : (frame.HdrpLitScreenActive ? PbrPass.HdrpLitAdvancedScreen : PbrPass.HdrpLitAdvanced)) :
            frame.HdrpLitApv ? (frame.HdrpLitScreenActive ? PbrPass.HdrpLitScreenApv : PbrPass.HdrpLitApv) :
            frame.HdrpLitScreenActive ? PbrPass.HdrpLitScreen :
            frame.HasHdrpLitLightTiles || NeedsProbeBlend(in draw) ? PbrPass.HdrpLitProbeBlend : PbrPass.HdrpLit;

        private static ShaderPreviewStage GetPbrFragment(PbrPass pass) => pass switch
        {
            PbrPass.Standard => SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FallbackPbrPs),
            PbrPass.HdrpLit => HdrpDeferredLighting.LitFragment.Value,
            PbrPass.HdrpLitProbeBlend => HdrpDeferredLighting.LitProbeBlendFragment.Value,
            PbrPass.HdrpLitScreen => HdrpDeferredLighting.LitScreenFragment.Value,
            PbrPass.HdrpLitApv => HdrpDeferredLighting.LitApvFragment.Value,
            PbrPass.HdrpLitScreenApv => HdrpDeferredLighting.LitScreenApvFragment.Value,
            PbrPass.HdrpLitAdvanced => HdrpDeferredLighting.LitAdvancedFragment.Value,
            PbrPass.HdrpLitAdvancedScreen => HdrpDeferredLighting.LitAdvancedScreenFragment.Value,
            PbrPass.HdrpLitAdvancedApv => HdrpDeferredLighting.LitAdvancedApvFragment.Value,
            PbrPass.HdrpLitAdvancedScreenApv => HdrpDeferredLighting.LitAdvancedScreenApvFragment.Value,
            PbrPass.HdrpLitLayered => HdrpDeferredLighting.LitLayeredFragment.Value,
            PbrPass.HdrpLitLayeredScreen => HdrpDeferredLighting.LitLayeredScreenFragment.Value,
            PbrPass.HdrpLitLayeredApv => HdrpDeferredLighting.LitLayeredApvFragment.Value,
            PbrPass.HdrpLitLayeredScreenApv => HdrpDeferredLighting.LitLayeredScreenApvFragment.Value,
            PbrPass.HdrpLitSubsurface => HdrpDeferredLighting.LitSubsurfaceFragment.Value,
            PbrPass.HdrpLitSubsurfaceScreen => HdrpDeferredLighting.LitSubsurfaceScreenFragment.Value,
            PbrPass.HdrpLitSubsurfaceApv => HdrpDeferredLighting.LitSubsurfaceApvFragment.Value,
            PbrPass.HdrpLitSubsurfaceScreenApv => HdrpDeferredLighting.LitSubsurfaceScreenApvFragment.Value,
            _ => throw new ArgumentOutOfRangeException(nameof(pass))
        };

        private static bool UsesHdrpLit(SceneFrameContext frameCtx, FallbackSceneMaterial material) =>
            material.HdrpLit != null || (frameCtx.HasHdrpLitDraws && material.IsLit);

        private void BindHdrpLitTexture(SceneFrameContext frameCtx, FallbackSceneMaterial material)
        {
            if (UsesHdrpLit(frameCtx, material))
            {
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.HdrpFgdSlot, GetHdrpFgdLut());
                if (frameCtx.HasHdrpLitLightTiles)
                {
                    _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 20, _hdrpLightBuffer);
                    _device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 21, _hdrpTileBuffer);
                }
                if (frameCtx.HdrpLitApv)
                    BindHdrpLitApv();
                if (frameCtx.HdrpLitScreenActive)
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 3, _hdrpLitScreenCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 37, frameCtx.PlanarReflectionReady ? _planarReflColor : EnsureHdrpBlack2D());
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 13, frameCtx.HdrpSsaoReady ? _hdrpAoTexture : EnsureHdrpBlack2DArray());
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 14, frameCtx.HdrpLitContactShadows ? _depthCopy.Image : EnsureHdrpBlack2D());
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 15, _hdrpExposureTexture);
                }
            }
        }
    }
}
