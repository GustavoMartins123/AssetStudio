using System;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Pipelines;
using Mat4 = System.Numerics.Matrix4x4;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        [StructLayout(LayoutKind.Sequential)]
        private struct LitSsrPassCb
        {
            public const int Slot = 0;
            public Mat4 InvViewProj;
            public Mat4 ViewProj;
            public Vec4 Camera;
            public Vec4 Screen;
            public Vec4 Trace;
            public Vec4 Limits;
            public Vec4 Clip;
            public Vec4 Flags;
            public Vec4 AmbientFallback;
        }

        private GpuTextureHandle[]? _litSsrTargets;
        private GpuTextureHandle[]? _subsurfaceSsrTargets;
        private GpuTextureHandle[]? _ssrDepthLevels;
        private GpuTextureHandle _ssrColorPyramid;
        private int _ssrColorPyramidWidth;
        private int _ssrColorPyramidHeight;
        private int _ssrColorPyramidMipCount;
        private int _ssrWidth;
        private int _ssrHeight;
        private GpuGraphicsPipelineHandle _litSsrPipeline;
        private GpuGraphicsPipelineHandle _ssrDepthPipeline;
        private GpuBufferHandle _litSsrCb;

        private static byte[] ReadSceneShaderBytecode(string resourceName)
        {
            using var stream = typeof(SceneRenderer).Assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidDataException($"Missing embedded scene shader resource '{resourceName}'.");
            byte[] bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            return bytes;
        }

        private GpuTextureHandle EnsureSsrColorPyramid(GpuTextureHandle source, int width, int height, out int mipCount)
        {
            int w = Math.Max(1, width);
            int h = Math.Max(1, height);
            if (!_ssrColorPyramid.IsValid || _ssrColorPyramidWidth != w || _ssrColorPyramidHeight != h)
            {
                ReleaseTexture(_ssrColorPyramid);
                _ssrColorPyramid = _device.CreateTexture(new PreviewTextureDesc(
                    Width: w,
                    Height: h,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource,
                    GenerateMips: true));
                _device.TagTextureCategory(_ssrColorPyramid, GpuMemoryCategory.ReflectionResources);
                _ssrColorPyramidWidth = w;
                _ssrColorPyramidHeight = h;
                _ssrColorPyramidMipCount = PreviewTextureFormatInfo.ComputeFullMipCount(w, h);
            }
            _device.CopySubresource(source, 0, 0, _ssrColorPyramid, 0, 0);
            _device.GenerateTextureMips(_ssrColorPyramid);
            mipCount = _ssrColorPyramidMipCount;
            return _ssrColorPyramid;
        }

        private void ReleaseSsrColorPyramid()
        {
            ReleaseTexture(_ssrColorPyramid);
            _ssrColorPyramid = default;
            _ssrColorPyramidWidth = 0;
            _ssrColorPyramidHeight = 0;
            _ssrColorPyramidMipCount = 0;
        }

        private bool IsRoughPlanarReceiver(in Scene3DShaderDraw draw, Vec3 low, Vec3 high, Scene3DPlanarReflectionProbe probe)
        {
            bool potentiallyRough;
            if (draw.IsFallbackPbr)
            {
                if (!TryGetFallbackMaterial(draw.MaterialKey, out var material))
                    return false;
                potentiallyRough = material.Data.Smoothness < 0.999f || material.MaskMap.Image.IsValid || material.HdrpLit != null;
            }
            else if (TryGetMaterial(draw.MaterialKey, out var sceneMat))
            {
                potentiallyRough = float.IsNaN(sceneMat.SmoothnessEstimate) || sceneMat.SmoothnessEstimate < 0.999f;
            }
            else
            {
                return false;
            }

            if (!potentiallyRough)
                return false;

            Vec3 center = (low + high) * 0.5f - probe.PlaneOriginUnity;
            Vec3 half = (high - low) * 0.5f;
            bool Intersects(Vec3 axis, float extent) =>
                MathF.Abs(Vec3.Dot(center, axis)) <= extent + Vec3.Dot(half, Vec3.Abs(axis));
            return Intersects(probe.PlaneNormalUnity, probe.PlaneThickness) &&
                Intersects(probe.PlaneRightUnity, probe.HalfExtents.X) &&
                Intersects(probe.PlaneForwardUnity, probe.HalfExtents.Y);
        }

        private void FilterPlanarReflection() =>
            FilterPlanarReflection(_planarReflColor, _planarReflDepth, _planarReflSize);

        private void FilterPlanarReflection(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size)
        {
            if (!_planarDepthPipeline.IsValid)
                _planarDepthPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(HdrpDeferredLighting.PlanarDepth.Value),
                    State: CreateFullscreenPassState() with { ColorMask = 8 },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
            // Store reflected depth in the existing alpha channel so filtering needs no second texture.
            _device.SetRenderPass(new PreviewRenderPassDesc(colorTarget, default, _planarDepthPipeline, 0, 0, size, size));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthTarget);
            _device.DrawVertices(3);
            _device.ClearBindings();
            _device.GenerateTextureMips(colorTarget);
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
                _litSsrCb = _device.CreateBuffer<LitSsrPassCb>([default], PreviewBufferKind.Constant, mutable: true);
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

            GpuTextureHandle colorPyramid;
            int colorMipCount;
            if (frame.HdrpColorPyramidReady && _hdrpColorPyramid.IsValid)
            {
                colorPyramid = _hdrpColorPyramid;
                colorMipCount = Math.Max(1, _hdrpColorPyramidMipCount);
            }
            else
            {
                colorPyramid = EnsureSsrColorPyramid(_target, frame.Width, frame.Height, out colorMipCount);
            }

            bool hasSkyCube = frame.HdrpSkyCube.IsValid;
            var skyCube = hasSkyCube ? frame.HdrpSkyCube : EnsureHdrpBlackCube();
            bool reversedZ = IsReversedZProjection(in frame.RenderProjection);
            bool ortho = PipelineUniformContext.IsOrthographic(frame.RenderProjection);
            float depthRange = MathF.Max(frame.Far - frame.Near, 1e-4f);
            float thickness = float.IsFinite(ssr.ObjectThickness) ? MathF.Max(0f, ssr.ObjectThickness) : 0f;
            float scale = ortho ? 1f : 1f / (1f + thickness);
            float bias = ortho
                ? -thickness / depthRange
                : -frame.Near / depthRange * (1f - scale);
            float skyIntensity = hasSkyCube ? MathF.Max(0f, frame.HdrpExposureMultiplier) : 0f;
            float maxSteps = float.IsFinite(ssr.MaxRaySteps) ? MathF.Max(0f, ssr.MaxRaySteps) : 0f;
            float maxDist = float.IsFinite(ssr.MaxRayDistance) ? MathF.Max(0f, ssr.MaxRayDistance) : 0f;
            float edgeFade = float.IsFinite(ssr.ScreenFadeDistance) ? MathF.Max(0f, ssr.ScreenFadeDistance) : 0f;
            float intensity = float.IsFinite(ssr.Intensity) ? MathF.Max(0f, ssr.Intensity) : 0f;

            var cb = new LitSsrPassCb
            {
                InvViewProj = frame.InvViewProj,
                ViewProj = frame.ViewProj,
                Camera = new Vec4(frame.Eye, ortho ? 1f : 0f),
                Screen = new Vec4(frame.Width, frame.Height, 1f / frame.Width, 1f / frame.Height),
                Trace = new Vec4(maxSteps, scale, ssr.MinSmoothness, ssr.SmoothnessFadeStart),
                Limits = new Vec4(edgeFade, maxDist, bias, intensity),
                Clip = new Vec4(ssr.ReflectSky ? 1f : 0f, frame.Near, frame.Far, colorMipCount),
                Flags = new Vec4(reversedZ ? 1f : -1f, hasSkyCube ? 1f : 0f, MathF.Max(0f, SkyboxCubemapMips - 1), skyIntensity),
                AmbientFallback = new Vec4(frame.AmbientSkyLinear, 0f)
            };
            _device.UpdateBuffer<LitSsrPassCb>(_litSsrCb, [cb]);

            int width = frame.Width, height = frame.Height;
            var depth = _depthTexture;
            _device.ClearBindings();
            for (int level = 0; level < levels.Length; level++)
            {
                width = (width + 1) / 2;
                height = (height + 1) / 2;
                _device.SetRenderPass(new PreviewRenderPassDesc(levels[level], default, _ssrDepthPipeline, 0, 0, width, height));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, LitSsrPassCb.Slot, _litSsrCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depth);
                _device.DrawVertices(3);
                _device.ClearBindings();
                depth = levels[level];
            }

            _device.SetRenderPass(new PreviewRenderPassDesc(_opaqueCopy.Image, default, _litSsrPipeline, 0, 0, frame.Width, frame.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, LitSsrPassCb.Slot, _litSsrCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, colorPyramid);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthTexture);
            _device.SetTextures(ShaderPreviewProgramKind.Pixel, 2, targets);
            _device.SetTextures(ShaderPreviewProgramKind.Pixel, 5, levels);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 9, skyCube);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // The camera color and the opaque copy have identical descriptors. Keep the result in place.
            var source = _target;
            _target = _opaqueCopy.Image;
            _opaqueCopy = _opaqueCopy with { Image = source };
            _opaqueCopyVersion++;
            LastSsrSceneInputs = new ScreenSpaceReflectionSceneInputs(
                targets[0], true, 0f, true, _depthTexture, new(frame.Width, frame.Height, levels.Length + 1, reversedZ),
                default, false, 0f, _motionTracker.ActiveCamera.PreviousViewProj);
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
            ReleaseSsrColorPyramid();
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
