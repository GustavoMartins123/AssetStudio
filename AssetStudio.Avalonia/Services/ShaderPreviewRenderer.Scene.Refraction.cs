#nullable enable
using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct SceneRefractionCb
        {
            public const int Slot = 0;
            public Mat4 View;
            public Mat4 Projection;
            public Mat4 InvViewProj;
            public Vec4 CameraPosAndOrtho;
            public Vec4 ScreenSize;
            public Vec4 DepthAndMipFlags;
            public Vec4 SkyAndEdge;
        }

        private GpuGraphicsPipelineHandle _refractionPipeline;
        private GpuBufferHandle _refractionCb;
        private GpuTextureHandle _refractionOutputTex;
        private GpuTextureHandle _refractionParamsTex;
        private GpuTextureHandle _refractionTintTex;
        private GpuTextureHandle _reflectionNormalTex;
        private readonly GpuTextureHandle[] _surfaceExtraTargets = new GpuTextureHandle[1];
        private GpuBufferHandle _reflectionFrameBuffer;
        private GpuBufferHandle _reflectionSurfaceBuffer;
        private readonly Dictionary<(ShaderPreviewCull, bool, PreviewVertexLayoutKind, bool), GpuGraphicsPipelineHandle> _reflectionSurfacePipelines = new();
        private bool _hasOpaqueReflectionSurface;
        private GpuTextureHandle _refractionDepthTex;
        private int _refractionMaskWidth;
        private int _refractionMaskHeight;
        private bool _refractionDepthHasStencil;
        private int _refractionOutputWidth;
        private int _refractionOutputHeight;
        private bool _refractionInitialized;

        internal bool LastFrameRefractionActive { get; private set; }
        internal GpuTextureHandle RefractionOutputTexture => _refractionOutputTex;

        private static bool IsRefractiveFallbackMaterial(FallbackSceneMaterial fbMat) =>
            fbMat.Data.IsWater
            || (float.IsFinite(fbMat.Data.Transmission) && fbMat.Data.Transmission > 0f)
            || (fbMat.IsLit && fbMat.Transparent && fbMat.Data.AlphaMode == 2
                && !fbMat.Data.IsAdditiveBlend && !fbMat.Data.IsMultiplyBlend
                && fbMat.Data.Metallic < 1f && fbMat.Data.BaseColorLinear.W < 1f);

        private void EnsureRefractionMaskResources(int width, int height, bool needStencil)
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            bool sizeChanged = _refractionMaskWidth != w || _refractionMaskHeight != h;
            if (!_reflectionNormalTex.IsValid || sizeChanged)
            {
                ReleaseTexture(_reflectionNormalTex);
                _reflectionNormalTex = _device.CreateTexture(new PreviewTextureDesc(
                    w, h, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _device.TagTextureCategory(_reflectionNormalTex, GpuMemoryCategory.ReflectionResources);
            }
            if (!_refractionParamsTex.IsValid || sizeChanged)
            {
                ReleaseTexture(_refractionParamsTex);
                _refractionParamsTex = _device.CreateTexture(new PreviewTextureDesc(
                    Width: w,
                    Height: h,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _device.TagTextureCategory(_refractionParamsTex, GpuMemoryCategory.RenderTargets);
            }
            if (!_refractionTintTex.IsValid || sizeChanged)
            {
                ReleaseTexture(_refractionTintTex);
                _refractionTintTex = _device.CreateTexture(new PreviewTextureDesc(
                    Width: w,
                    Height: h,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _device.TagTextureCategory(_refractionTintTex, GpuMemoryCategory.RenderTargets);
            }
            if (!_refractionDepthTex.IsValid || sizeChanged || _refractionDepthHasStencil != needStencil)
            {
                ReleaseTexture(_refractionDepthTex);
                _refractionDepthTex = _device.CreateTexture(new PreviewTextureDesc(
                    Width: w,
                    Height: h,
                    Format: PreviewTextureFormat.Depth32Float,
                    Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination,
                    IncludeStencil: needStencil));
                _device.TagTextureCategory(_refractionDepthTex, GpuMemoryCategory.RenderTargets);
                _refractionDepthHasStencil = needStencil;
            }
            _refractionMaskWidth = w;
            _refractionMaskHeight = h;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ReflectionSurfaceCb
        {
            public Vec4 OpticalProperties;
            public Vec4 BaseST;
            public Vec4 NormalST;
            public Vec4 MaskST;
            public Vec4 MetallicSmoothnessRemap;
        }

        private GpuGraphicsPipelineHandle GetReflectionSurfacePipeline(
            ShaderPreviewCull cull, bool frontCounterClockwise, PreviewVertexLayoutKind layout, bool transmission)
        {
            var key = (cull, frontCounterClockwise, layout, transmission);
            if (_reflectionSurfacePipelines.TryGetValue(key, out var pipeline))
                return pipeline;

            pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: FallbackPbrVsStage,
                Fragment: SceneRendererBuiltinShaders.CreateStage(ReadSceneShaderBytecode("SceneReflectionSurface.dxbc")),
                State: AdaptStateForReversedZ(new ShaderPreviewState
                {
                    Cull = cull,
                    ZTest = transmission ? ShaderPreviewDepth.LEqual : ShaderPreviewDepth.Equal,
                    ZWrite = transmission,
                    Blend = false,
                    ColorMask = 15
                }),
                VertexAttributes: SceneRendererBuiltinShaders.FallbackPbrVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: layout,
                ColorTargetCount: 3,
                ColorTargetFormats: [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba16Float]));
            _reflectionSurfacePipelines.Add(key, pipeline);
            return pipeline;
        }

        internal static Vec4 ResolveTransmissionProperties(FallbackPbrMaterialData data, Vec3 localSize, in Mat4 world)
        {
            // Use the physical width of a mesh slab when its material has no thickness override.
            float sx = localSize.X * new Vec3(world.M11, world.M12, world.M13).Length();
            float sy = localSize.Y * new Vec3(world.M21, world.M22, world.M23).Length();
            float sz = localSize.Z * new Vec3(world.M31, world.M32, world.M33).Length();
            float thickness = data.HdrpLit is { Thickness: > 0f } hd ? hd.Thickness : MathF.Min(sx, MathF.Min(sy, sz));
            float dispersion = 0f;
            if (data.ReconstructedMaterial?.UnknownProperties is { Count: > 0 } properties)
            {
                for (int i = 0; i < properties.Count; i++)
                {
                    var p = properties[i];
                    if (p.NumericValues.Length == 0 || !float.IsFinite(p.NumericValues[0])) continue;
                    if (p.Name == "_Thickness") thickness = p.NumericValues[0];
                    if (p.Name == "_ChromaticDispersion") dispersion = p.NumericValues[0];
                }
            }
            float transmission = data.Transmission > 0f ? data.Transmission
                : data.HdrpLit is { TransmissionMask: > 0f } lit ? lit.TransmissionMask
                : 1f - data.BaseColorLinear.W;
            return new Vec4(MathF.Max(data.Ior, 1f), MathF.Max(thickness, 0f), MathF.Max(dispersion, 0f),
                Math.Clamp(transmission, 0f, 1f));
        }

        private bool RenderReflectionSurfaces(SceneFrameContext frameCtx, bool transmission, CancellationToken token)
        {
            _hasOpaqueReflectionSurface = false;
            if (!_depthTexture.IsValid) return false;
            EnsureFallbackPbrResources();
            EnsureRefractionMaskResources(frameCtx.Width, frameCtx.Height, _depthTargetHasStencil);
            _device.ClearBindings();
            _device.ClearColor(_reflectionNormalTex, new Vec4(0f, 0f, 0f, -1f));
            _device.ClearColor(_refractionParamsTex, Vec4.Zero);
            _device.ClearColor(_refractionTintTex, Vec4.Zero);
            _surfaceExtraTargets[0] = _refractionParamsTex;
            if (transmission)
                _device.CopyColor(_depthTexture, _refractionDepthTex, resolveMultisample: false);
            var viewCb = new SceneFrameCb { ViewProj = frameCtx.ViewProj };
            if (!_reflectionFrameBuffer.IsValid)
            {
                _reflectionFrameBuffer = _device.CreateBuffer<SceneFrameCb>([viewCb], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_reflectionFrameBuffer, GpuMemoryCategory.ConstantBuffers);
            }
            else
                _device.UpdateBuffer(_reflectionFrameBuffer, MemoryMarshal.CreateReadOnlySpan(ref viewCb, 1));
            if (!_reflectionSurfaceBuffer.IsValid)
            {
                _reflectionSurfaceBuffer = _device.CreateBuffer<ReflectionSurfaceCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_reflectionSurfaceBuffer, GpuMemoryCategory.ConstantBuffers);
            }
            var (vpX, vpY, vpW, vpH, _) = ResolveCameraViewport(frameCtx.SceneLighting, frameCtx.Width, frameCtx.Height);
            var bindState = default(PassBindState);
            bool drew = false;
            try
            {
                if (transmission)
                    DrawSurfaces(_transparentScratch);
                else
                {
                    DrawSurfaces(_opaqueLinearScratch);
                    DrawSurfaces(_opaqueGammaScratch);
                    DrawSurfaces(_opaqueDeferredScratch);
                    DrawSurfaces(_builtinDeferredScratch);
                }
            }
            finally
            {
                _device.ClearBindings();
            }
            _hasOpaqueReflectionSurface = !transmission && drew;
            return drew;

            void DrawSurfaces(List<Scene3DShaderDraw> draws)
            {
                foreach (ref readonly var draw in CollectionsMarshal.AsSpan(draws))
                {
                    token.ThrowIfCancellationRequested();
                    if (!TryGetMesh(draw.MeshKey, out var mesh) || mesh.Count == 0) continue;
                    var mirrored = IsMirroredTransform(draw.WorldUnity);
                    ShaderPreviewCull cull;
                    GpuTextureHandle baseMap, normalMap, maskMap;
                    GpuSamplerHandle baseSampler, normalSampler, maskSampler;
                    FallbackObjectCb obj;
                    var context = default(DrawContext);
                    var surface = new ReflectionSurfaceCb { MetallicSmoothnessRemap = new Vec4(0f, 1f, 0f, 1f) };
                    if (draw.IsFallbackPbr)
                    {
                        if (!TryGetFallbackMaterial(draw.MaterialKey, out var mat)
                            || (transmission && !IsRefractiveFallbackMaterial(mat))) continue;
                        cull = mat.PipelineStateKey.CullMode;
                        obj = BuildFallbackObjectCb(in draw, mat, frameCtx, in context, mirrored);
                        baseMap = mat.BaseMap.Image.IsValid ? mat.BaseMap.Image : _fallbackWhiteTex.Image;
                        normalMap = mat.NormalMap.Image.IsValid ? mat.NormalMap.Image : _fallbackNormalTex.Image;
                        maskMap = mat.MaskMap.Image.IsValid ? mat.MaskMap.Image : _fallbackWhiteTex.Image;
                        baseSampler = mat.MaterialSampler.IsValid ? mat.MaterialSampler : _fallbackLinearWrapSampler;
                        normalSampler = mat.NormalSampler.IsValid ? mat.NormalSampler : baseSampler;
                        maskSampler = mat.MaskSampler.IsValid ? mat.MaskSampler : baseSampler;
                        surface.NormalST = mat.Data.NormalUvScaleOffset;
                        surface.MaskST = mat.Data.MaskUvScaleOffset;
                        surface.MetallicSmoothnessRemap = new Vec4(mat.Data.MetallicRemap, mat.Data.SmoothnessRemap.X, mat.Data.SmoothnessRemap.Y);
                        if (transmission)
                            surface.OpticalProperties = ResolveTransmissionProperties(mat.Data, mesh.LocalMax - mesh.LocalMin, draw.WorldUnity);
                    }
                    else
                    {
                        // Native transparent shaders consume the unmodified camera textures themselves.
                        if (transmission || !TryGetMaterial(draw.MaterialKey, out var mat)) continue;
                        cull = mat.PrimaryCull;
                        obj = BuildRealMaterialDiagnosticObjectCb(in draw, mat, frameCtx, in context, mirrored,
                            out baseMap, out normalMap, out maskMap, out _, out baseSampler);
                        normalSampler = maskSampler = baseSampler;
                        surface.NormalST = mat.Scene.Values.GetValueOrDefault("_BumpMap_ST", obj.UvScaleOffset);
                        surface.MaskST = mat.Scene.Values.GetValueOrDefault("_MaskMap_ST", obj.UvScaleOffset);
                    }
                    surface.BaseST = obj.UvScaleOffset;
                    obj.LightmapST = obj.UvScaleOffset = new Vec4(1f, 1f, 0f, 0f);
                    var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                    var pipeline = GetReflectionSurfacePipeline(cull, !mirrored, layout, transmission);
                    if (!bindState.HasPipeline || bindState.LastPipeline != pipeline)
                    {
                        _device.SetRenderPass(new PreviewRenderPassDesc(_reflectionNormalTex,
                            transmission ? _refractionDepthTex : _depthTexture, pipeline, vpX, vpY, vpW, vpH,
                            SecondaryColorTarget: _refractionTintTex, AdditionalColorTargets: _surfaceExtraTargets));
                        bindState.HasPipeline = true;
                        bindState.LastPipeline = pipeline;
                        _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, SceneFrameCb.Slot, _reflectionFrameBuffer);
                    }
                    BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindState);
                    _device.UpdateBuffer(_fallbackObjectCb, MemoryMarshal.CreateReadOnlySpan(ref obj, 1));
                    _device.UpdateBuffer(_reflectionSurfaceBuffer, MemoryMarshal.CreateReadOnlySpan(ref surface, 1));
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, FallbackObjectCb.Slot, _fallbackObjectCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, FallbackObjectCb.Slot, _fallbackObjectCb);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 2, _reflectionSurfaceBuffer);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, baseMap);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, normalMap);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, maskMap);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, baseSampler);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, normalSampler);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, maskSampler);
                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                    drew = true;
                }
            }
        }

        private void EnsureRefractionResources(int width, int height)
        {
            EnsureFullscreenPostPipelines();
            if (!_refractionInitialized)
            {
                _refractionPipeline = CreateFullscreenEffectPipeline(ReadSceneShaderBytecode("SceneRefraction.dxbc"));
                _refractionCb = _device.CreateBuffer<SceneRefractionCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_refractionCb, GpuMemoryCategory.ConstantBuffers);
                _refractionInitialized = true;
            }

            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            if (!_refractionOutputTex.IsValid || _refractionOutputWidth != w || _refractionOutputHeight != h)
            {
                ReleaseTexture(_refractionOutputTex);
                _refractionOutputTex = _device.CreateTexture(new PreviewTextureDesc(
                    Width: w,
                    Height: h,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination));
                _device.TagTextureCategory(_refractionOutputTex, GpuMemoryCategory.RenderTargets);
                _refractionOutputWidth = w;
                _refractionOutputHeight = h;
            }
        }

        private void RenderScreenSpaceRefractionPass(SceneFrameContext frameCtx)
        {
            EnsureRefractionResources(frameCtx.Width, frameCtx.Height);
            _device.ClearBindings();
            // Sample the opaque result after SSR and planar composition. The earlier HDRP
            // pyramid predates these passes and would erase their contribution through glass.
            var colorPyramid = PopulateSharedColorPyramid(_target, frameCtx.Width, frameCtx.Height, frameCtx.FrameId, _targetColorMutationVersion, out int colorMipCount, needArray: false, callerIsSsr: false);
            var skyCube = frameCtx.HdrpSkyCube.IsValid ? frameCtx.HdrpSkyCube : frameCtx.DefaultSpecCube.Image;
            float maxSkyMip = frameCtx.HdrpSkyCube.IsValid
                ? MathF.Max(0f, SkyboxCubemapMips - 1)
                : MathF.Max(0f, frameCtx.HdrpDeferredIblMaxMip);
            float skyExposure = frameCtx.IsHdrpScene ? MathF.Max(0f, frameCtx.HdrpExposureMultiplier) : 1f;
            bool reversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            var cb = new SceneRefractionCb
            {
                View = frameCtx.View,
                Projection = frameCtx.RenderProjection,
                InvViewProj = frameCtx.InvViewProj,
                CameraPosAndOrtho = new Vec4(frameCtx.Eye, isOrtho ? 1f : 0f),
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                DepthAndMipFlags = new Vec4(reversedZ ? 1f : 0f, colorMipCount, frameCtx.Near, frameCtx.Far),
                SkyAndEdge = new Vec4(skyCube.IsValid ? 1f : 0f, maxSkyMip, skyExposure, 0.06f)
            };
            _device.UpdateBuffer<SceneRefractionCb>(_refractionCb, [cb]);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _refractionOutputTex,
                DepthTarget: default,
                Pipeline: _refractionPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneRefractionCb.Slot, _refractionCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, colorPyramid);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _reflectionNormalTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, _refractionParamsTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, _refractionTintTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, skyCube.IsValid ? skyCube : EnsureHdrpBlackCube());
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, _refractionDepthTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            _device.CopyColor(_refractionOutputTex, _target, resolveMultisample: false);
            MarkTargetColorMutated();
            LastFrameRefractionActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }

        internal void DisposeRefractionResources()
        {
            ReleaseTexture(_refractionOutputTex);
            ReleaseTexture(_refractionParamsTex);
            ReleaseTexture(_refractionTintTex);
            ReleaseTexture(_reflectionNormalTex);
            ReleaseBuffer(_reflectionFrameBuffer);
            ReleaseBuffer(_reflectionSurfaceBuffer);
            foreach (var pipeline in _reflectionSurfacePipelines.Values)
                ReleaseGraphicsPipeline(pipeline);
            _reflectionSurfacePipelines.Clear();
            _reflectionNormalTex = default;
            _reflectionFrameBuffer = default;
            _reflectionSurfaceBuffer = default;
            _surfaceExtraTargets[0] = default;
            _hasOpaqueReflectionSurface = false;
            ReleaseTexture(_refractionDepthTex);
            ReleaseBuffer(_refractionCb);
            ReleaseGraphicsPipeline(_refractionPipeline);
            _refractionOutputTex = default;
            _refractionParamsTex = default;
            _refractionTintTex = default;
            _refractionDepthTex = default;
            _refractionDepthHasStencil = false;
            _refractionMaskWidth = 0;
            _refractionMaskHeight = 0;
            _refractionCb = default;
            _refractionPipeline = default;
            _refractionOutputWidth = 0;
            _refractionOutputHeight = 0;
            _refractionInitialized = false;
            LastFrameRefractionActive = false;
        }
    }
}
