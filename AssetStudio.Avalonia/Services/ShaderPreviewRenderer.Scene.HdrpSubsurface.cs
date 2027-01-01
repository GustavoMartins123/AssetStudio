using System;
using AssetStudio.Avalonia.Services.Pipelines;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private static readonly PreviewTextureFormat[] HdrpSubsurfaceFormats =
            [PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba16Float, PreviewTextureFormat.Rgba8Unorm];
        private GpuTextureHandle[]? _subsurfaceTargets;
        private GpuGraphicsPipelineHandle _subsurfacePipeline;
        private GpuBufferHandle _subsurfaceCamera;
        private int _subsurfaceWidth;
        private int _subsurfaceHeight;
        private int _subsurfaceIdleFrames;

        private static bool UsesSubsurfaceTargets(PbrPass pass) => pass is
            PbrPass.HdrpLitSubsurface or PbrPass.HdrpLitSubsurfaceScreen or
            PbrPass.HdrpLitSubsurfaceApv or PbrPass.HdrpLitSubsurfaceScreenApv;

        private void BeginHdrpSubsurface(SceneFrameContext frame)
        {
            if (_subsurfaceTargets == null || _subsurfaceWidth != frame.Width || _subsurfaceHeight != frame.Height)
            {
                ReleaseSubsurfaceTargets();
                _subsurfaceTargets = new GpuTextureHandle[2];
                for (int i = 0; i < _subsurfaceTargets.Length; i++)
                    _subsurfaceTargets[i] = _device.CreateTexture(new PreviewTextureDesc(
                        Width: frame.Width, Height: frame.Height, Format: HdrpSubsurfaceFormats[i + 1],
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
                _subsurfaceWidth = frame.Width;
                _subsurfaceHeight = frame.Height;
            }
            // A zero material tag invalidates the corresponding light pixel.
            _subsurfaceIdleFrames = 0;
            _device.ClearColor(_subsurfaceTargets[1], Vec4.Zero);
            frame.HdrpSubsurfaceActive = true;
        }

        private void TickSubsurfaceIdleRetention()
        {
            if (_subsurfaceTargets == null)
            {
                _subsurfaceIdleFrames = 0;
                return;
            }
            _subsurfaceIdleFrames++;
            if (GpuBufferGrowthPolicy.ShouldShrinkOversized(1L, 0L, _subsurfaceIdleFrames))
            {
                ReleaseSubsurfaceTargets();
            }
        }

        private void RenderHdrpSubsurface(SceneFrameContext frame)
        {
            if (!_subsurfacePipeline.IsValid)
                _subsurfacePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(HdrpDeferredLighting.Subsurface.Value),
                    State: CreateFullscreenPassState() with
                    {
                        Blend = true, Source = ShaderPreviewBlend.One, Destination = ShaderPreviewBlend.One,
                        SourceAlpha = ShaderPreviewBlend.Zero, DestinationAlpha = ShaderPreviewBlend.One,
                        Operation = ShaderPreviewBlendOp.Add, AlphaOperation = ShaderPreviewBlendOp.Add
                    },
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes, VertexStride: 0));
            if (!_subsurfaceCamera.IsValid)
                _subsurfaceCamera = _device.CreateBuffer<Vec4>([default, default, default], PreviewBufferKind.Constant, mutable: true);

            var p = frame.RenderProjection;
            _device.UpdateBuffer<Vec4>(_subsurfaceCamera,
                [new(frame.Width, frame.Height, .5f * frame.Height * MathF.Abs(p.M22), MathF.Abs(p.M34)),
                 new(p.M33, p.M43, p.M34, p.M44), new(frame.HdrpSubsurfaceSamples, 0, 0, 0)]);
            _device.ClearBindings();
            _device.SetRenderPass(new PreviewRenderPassDesc(_target, default, _subsurfacePipeline, 0, 0, frame.Width, frame.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _subsurfaceCamera);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, _hdrpDiffusionProfilesCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _subsurfaceTargets![0]);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _subsurfaceTargets[1]);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _depthTexture);
            _device.DrawVertices(3);
            _device.ClearBindings();
            MarkTargetColorMutated();
        }

        private void ReleaseSubsurfaceTargets()
        {
            if (_subsurfaceTargets == null) return;
            foreach (var target in _subsurfaceTargets)
                ReleaseTexture(target);
            _subsurfaceTargets = null;
            _subsurfaceSsrTargets = null;
            _subsurfaceWidth = _subsurfaceHeight = 0;
            _subsurfaceIdleFrames = 0;
        }

        private void DisposeHdrpSubsurface()
        {
            ReleaseSubsurfaceTargets();
            ReleaseBuffer(_subsurfaceCamera);
            _subsurfaceCamera = default;
            ReleaseGraphicsPipeline(_subsurfacePipeline);
            _subsurfacePipeline = default;
        }
    }
}
