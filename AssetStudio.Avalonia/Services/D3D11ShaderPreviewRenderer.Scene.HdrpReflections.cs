using System;
using AssetStudio.Avalonia.Services.Pipelines;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private GpuTextureHandle[]? _litSsrTargets;
        private GpuTextureHandle[]? _subsurfaceSsrTargets;
        private GpuTextureHandle[]? _ssrDepthLevels;
        private int _ssrWidth;
        private int _ssrHeight;
        private GpuGraphicsPipelineHandle _litSsrPipeline;
        private GpuGraphicsPipelineHandle _ssrDepthPipeline;
        private GpuBufferHandle _litSsrCb;

        private bool IsRoughPlanarReceiver(in Scene3DShaderDraw draw, Vec3 low, Vec3 high, Scene3DPlanarReflectionProbe probe)
        {
            if (!draw.IsFallbackPbr || !TryGetFallbackMaterial(draw.MaterialKey, out var material) || !material.IsLit ||
                (material.Data.Smoothness >= 1f && !material.MaskMap.Image.IsValid && material.HdrpLit == null))
                return false;
            Vec3 center = (low + high) * 0.5f - probe.PlaneOriginUnity;
            Vec3 half = (high - low) * 0.5f;
            bool Intersects(Vec3 axis, float extent) =>
                MathF.Abs(Vec3.Dot(center, axis)) <= extent + Vec3.Dot(half, Vec3.Abs(axis));
            return Intersects(probe.PlaneNormalUnity, probe.PlaneThickness) &&
                Intersects(probe.PlaneRightUnity, probe.HalfExtents.X) &&
                Intersects(probe.PlaneForwardUnity, probe.HalfExtents.Y);
        }

        private void FilterPlanarReflection()
        {
            if (!_planarDepthPipeline.IsValid)
                _planarDepthPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(HdrpDeferredLighting.PlanarDepth.Value),
                    State: CreateFullscreenPassState() with { ColorMask = 8 },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
            // Store reflected depth in the existing alpha channel so filtering needs no second texture.
            _device.SetRenderPass(new PreviewRenderPassDesc(_planarReflColor, default, _planarDepthPipeline, 0, 0, _planarReflSize, _planarReflSize));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _planarReflDepth);
            _device.DrawVertices(3);
            _device.ClearBindings();
            _device.GenerateTextureMips(_planarReflColor);
            LastFrameAdvancedPostFxPassCount++;
        }

        private void PrepareLitSsr(SceneFrameContext frame)
        {
            if (!_litSsrPipeline.IsValid)
            {
                _litSsrPipeline = CreateFullscreenEffectPipeline(HdrpDeferredLighting.LitSsr.Value);
                _ssrDepthPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(HdrpDeferredLighting.SsrDepth.Value),
                    State: CreateFullscreenPassState(),
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0,
                    ColorTargetFormats: [PreviewTextureFormat.R32Float]));
                _litSsrCb = _device.CreateBuffer<AdvancedSsrCb>([default], PreviewBufferKind.Constant, mutable: true);
                _device.TagBufferCategory(_litSsrCb, GpuMemoryCategory.ConstantBuffers);
            }
            if (_litSsrTargets == null || _ssrWidth != frame.Width || _ssrHeight != frame.Height)
            {
                ReleaseLitSsrTargets();
                _ssrWidth = frame.Width;
                _ssrHeight = frame.Height;
                const PreviewTextureUsage usage = PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource;
                _litSsrTargets = new GpuTextureHandle[LitSsrFormats.Length - 1];
                for (int i = 0; i < _litSsrTargets.Length; i++)
                {
                    _litSsrTargets[i] = _device.CreateTexture(new PreviewTextureDesc(
                        _ssrWidth, _ssrHeight, LitSsrFormats[i + 1], usage));
                    _device.TagTextureCategory(_litSsrTargets[i], GpuMemoryCategory.ReflectionResources);
                }

                // The finest level is the current depth attachment. Each reduction keeps the nearest surface.
                _ssrDepthLevels = new GpuTextureHandle[4];
                int w = _ssrWidth, h = _ssrHeight;
                for (int i = 0; i < _ssrDepthLevels.Length; i++)
                {
                    w = (w + 1) / 2;
                    h = (h + 1) / 2;
                    _ssrDepthLevels[i] = _device.CreateTexture(new PreviewTextureDesc(w, h, PreviewTextureFormat.R32Float, usage));
                    _device.TagTextureCategory(_ssrDepthLevels[i], GpuMemoryCategory.ReflectionResources);
                }
            }
            // A zero smoothness marks pixels outside Lit geometry. Other attachments are read only for valid receivers.
            _device.ClearColor(_litSsrTargets[0], Vec4.Zero);
        }

        private void RenderLitSsr(SceneFrameContext frame)
        {
            var ssr = frame.AdvancedPostFx.ScreenSpaceReflection;
            var targets = _litSsrTargets!;
            var levels = _ssrDepthLevels!;
            int width = frame.Width, height = frame.Height;
            var depth = _depthTexture;
            _device.ClearBindings();
            for (int level = 0; level < levels.Length; level++)
            {
                width = (width + 1) / 2;
                height = (height + 1) / 2;
                _device.SetRenderPass(new PreviewRenderPassDesc(levels[level], default, _ssrDepthPipeline, 0, 0, width, height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depth);
                _device.DrawVertices(3);
                _device.ClearBindings();
                depth = levels[level];
            }

            bool ortho = PipelineUniformContext.IsOrthographic(frame.RenderProjection);
            float depthRange = MathF.Max(frame.Far - frame.Near, 1e-4f);
            float scale = ortho ? 1f : 1f / (1f + ssr.ObjectThickness);
            float bias = ortho
                ? -ssr.ObjectThickness / depthRange
                : -frame.Near / depthRange * (1f - scale);
            var cb = new AdvancedSsrCb
            {
                InvViewProj = frame.InvViewProj,
                ViewProj = frame.ViewProj,
                CameraPos = new Vec4(frame.Eye, ortho ? 1f : 0f),
                ScreenSize = new Vec4(frame.Width, frame.Height, 1f / frame.Width, 1f / frame.Height),
                Params0 = new Vec4(ssr.MaxRaySteps, scale, ssr.MinSmoothness, ssr.SmoothnessFadeStart),
                Params1 = new Vec4(ssr.ScreenFadeDistance, ssr.MaxRayDistance, bias, ssr.Intensity),
                SkyAndDefault = new Vec4(ssr.ReflectSky ? 1f : 0f, frame.Near, frame.Far, 0f)
            };
            _device.UpdateBuffer<AdvancedSsrCb>(_litSsrCb, [cb]);
            _device.SetRenderPass(new PreviewRenderPassDesc(_opaqueCopy.Image, default, _litSsrPipeline, 0, 0, frame.Width, frame.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, AdvancedSsrCb.Slot, _litSsrCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _target);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthTexture);
            _device.SetTextures(ShaderPreviewProgramKind.Pixel, 2, targets);
            _device.SetTextures(ShaderPreviewProgramKind.Pixel, 5, levels);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // The camera color and the opaque copy have identical descriptors. Keep the result in place.
            var source = _target;
            _target = _opaqueCopy.Image;
            _opaqueCopy = _opaqueCopy with { Image = source };
            _opaqueCopyVersion++;
            LastSsrSceneInputs = new ScreenSpaceReflectionSceneInputs(
                targets[0], true, 0f, true, _depthTexture, new(frame.Width, frame.Height, levels.Length + 1, true),
                default, false, 0f, default);
            LastFrameSsrActive = true;
            LastFrameAdvancedPostFxPassCount += levels.Length + 1;
        }

        private void ReleaseLitSsrTargets()
        {
            LastSsrSceneInputs = default;
            if (_litSsrTargets != null)
                foreach (var target in _litSsrTargets)
                    ReleaseTexture(target);
            if (_ssrDepthLevels != null)
                foreach (var target in _ssrDepthLevels)
                    ReleaseTexture(target);
            _litSsrTargets = null;
            _subsurfaceSsrTargets = null;
            _ssrDepthLevels = null;
            _ssrWidth = _ssrHeight = 0;
        }

        private void DisposeLitSsr()
        {
            ReleaseLitSsrTargets();
            ReleaseBuffer(_litSsrCb);
            _litSsrCb = default;
            ReleaseGraphicsPipeline(_litSsrPipeline);
            ReleaseGraphicsPipeline(_ssrDepthPipeline);
            _litSsrPipeline = _ssrDepthPipeline = default;
        }
    }
}
