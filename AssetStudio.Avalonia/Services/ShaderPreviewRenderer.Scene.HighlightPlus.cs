using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using Vec2 = System.Numerics.Vector2;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly Dictionary<Scene3DHighlightEffectInfo, int> _highlightGroups = new(ReferenceEqualityComparer.Instance);
        private readonly List<List<(List<Scene3DShaderDraw> List, int Index)>> _highlightDraws = new();
        private GpuTextureHandle _highlightMask;
        private int _highlightWidth, _highlightHeight;
        private int _highlightIdleFrames;
        private GpuBufferHandle _highlightObjectCb, _highlightCompositeCb;
        private GpuGraphicsPipelineHandle _highlightAlpha, _highlightAdditive;

        private void TickHighlightIdleRetention()
        {
            if (!_highlightMask.IsValid)
            {
                _highlightIdleFrames = 0;
                return;
            }
            _highlightIdleFrames++;
            if (GpuBufferGrowthPolicy.ShouldShrinkOversized(1L, 0L, _highlightIdleFrames))
            {
                ReleaseHighlightPlusResources();
            }
        }

        private void ReleaseHighlightPlusResources()
        {
            ReleaseTexture(_highlightMask);
            ReleaseBuffer(_highlightObjectCb);
            ReleaseBuffer(_highlightCompositeCb);
            ReleaseGraphicsPipeline(_highlightAlpha);
            ReleaseGraphicsPipeline(_highlightAdditive);
            _highlightMask = default;
            _highlightObjectCb = _highlightCompositeCb = default;
            _highlightAlpha = _highlightAdditive = default;
            _highlightWidth = _highlightHeight = 0;
            _highlightIdleFrames = 0;
            _highlightDraws.Clear();
            _highlightGroups.Clear();
        }

        private void RenderHighlightPlus(SceneFrameContext frame,
            IReadOnlyDictionary<int, Scene3DHighlightEffectInfo> highlights, CancellationToken token)
        {
            // Multiple renderers and submeshes of one component share a single silhouette.
            // Keep references to draws so neither the geometry nor its transforms are copied.
            try
            {
                Collect(_opaqueLinearScratch);
                Collect(_opaqueDeferredScratch);
                Collect(_builtinDeferredScratch);
                Collect(_hdrpDeferredScratch);
                Collect(_opaqueGammaScratch);
                Collect(_transparentScratch);
                if (_highlightGroups.Count == 0)
                    return;

                _highlightIdleFrames = 0;
                _device.ClearBindings();
                if (!_highlightMask.IsValid || _highlightWidth != frame.Width || _highlightHeight != frame.Height)
                {
                    ReleaseTexture(_highlightMask);
                    _highlightMask = default;
                    _highlightMask = _device.CreateTexture(new PreviewTextureDesc(
                        Width: frame.Width, Height: frame.Height, Format: PreviewTextureFormat.Depth32Float,
                        Usage: PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource));
                    _device.TagTextureCategory(_highlightMask, GpuMemoryCategory.RenderTargets);
                    _highlightWidth = frame.Width;
                    _highlightHeight = frame.Height;
                }
                foreach (var (effect, index) in _highlightGroups)
                {
                    token.ThrowIfCancellationRequested();
                    RenderHighlightGroup(frame, effect, _highlightDraws[index], token);
                }
            }
            finally
            {
                if (_highlightGroups.Count != 0)
                {
                    foreach (int index in _highlightGroups.Values)
                        _highlightDraws[index].Clear();
                    _highlightGroups.Clear();
                    _device.ClearBindings();
                }
            }

            void Collect(List<Scene3DShaderDraw> list)
            {
                var draws = CollectionsMarshal.AsSpan(list);
                for (int i = 0; i < draws.Length; i++)
                {
                    ref readonly var draw = ref draws[i];
                    if (draw.ShadowPassOnly || draw.CastShadows == Renderer.ShadowCastingModeShadowsOnly
                        || !highlights.TryGetValue(draw.ItemIndex, out var effect))
                        continue;
                    if (!_highlightGroups.TryGetValue(effect, out int index))
                    {
                        index = _highlightGroups.Count;
                        if (index == _highlightDraws.Count)
                            _highlightDraws.Add(new());
                        _highlightGroups.Add(effect, index);
                    }
                    _highlightDraws[index].Add((list, i));
                }
            }
        }

        private void RenderHighlightGroup(SceneFrameContext frame, Scene3DHighlightEffectInfo effect,
            List<(List<Scene3DShaderDraw> List, int Index)> draws, CancellationToken token)
        {
            var (x, y, width, height, _) = ResolveCameraViewport(frame.SceneLighting, frame.Width, frame.Height);
            var bindings = default(PassBindState);
            var min = new Vec2(float.PositiveInfinity);
            var max = new Vec2(float.NegativeInfinity);
            float minW = float.PositiveInfinity, maxW = float.NegativeInfinity;
            _device.ClearBindings();
            _device.ClearDepth(_highlightMask, 0f, clearStencil: false);
            foreach (var (list, index) in draws)
            {
                token.ThrowIfCancellationRequested();
                ref readonly var item = ref CollectionsMarshal.AsSpan(list)[index];
                ref readonly var mesh = ref GetMeshByKey(item.MeshKey);
                ResolveFallbackShadowCasterMaterial(in item, !effect.CullBackFaces, out bool alphaClip,
                    out var texture, out var uv, out float cutoff, out float alpha, out _, out bool evicted);
                if (evicted)
                    continue;
                var sampler = texture.Sampler;
                if (effect.AlphaCutOff > 0f && !alphaClip)
                {
                    if (item.IsFallbackPbr)
                    {
                        var material = GetFallbackMaterialByKey(item.MaterialKey);
                        texture = material.BaseMap;
                        sampler = material.MaterialSampler;
                        uv = material.Data.UvScaleOffset;
                        alpha = material.Data.BaseColorLinear.W;
                    }
                    else
                    {
                        var material = GetMaterialByKey(item.MaterialKey);
                        texture = FindMaterialTexture(material, DiagBaseMapKeys);
                        sampler = texture.Sampler;
                        uv = FindMaterialVector(material.Scene.Values, DiagUvStKeys, new Vec4(1f, 1f, 0f, 0f));
                        alpha = FindMaterialVector(material.Scene.Values, DiagBaseColorKeys, Vec4.One).W;
                    }
                    alphaClip = texture.Image.IsValid;
                }
                if (effect.AlphaCutOff > 0f)
                    cutoff = effect.AlphaCutOff;

                var layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: false, canUseSplitDepth20: false);
                var pipeline = GetFallbackShadowCasterPipeline(alphaClip,
                    effect.CullBackFaces ? ShaderPreviewCull.Back : ShaderPreviewCull.Off,
                    !IsMirroredTransform(item.WorldUnity), layout, cameraDepth: true);
                if (!bindings.HasPipeline || bindings.LastPipeline != pipeline)
                {
                    _device.SetRenderPass(new PreviewRenderPassDesc(default, _highlightMask, pipeline, x, y, width, height));
                    bindings.HasPipeline = true;
                    bindings.LastPipeline = pipeline;
                }
                BindMeshGeometry(in mesh, layout, PreviewPrimitiveTopology.TriangleList, ref bindings);
                var data = new ShadowCasterCb
                {
                    LightViewProj = frame.ViewProj,
                    ObjectToWorld = item.WorldUnity,
                    UvScaleOffset = uv,
                    Cutoff = new Vec4(cutoff, alpha, 0f, 0f)
                };
                if (!_highlightObjectCb.IsValid)
                {
                    _highlightObjectCb = _device.CreateBuffer<ShadowCasterCb>([data], PreviewBufferKind.Constant, mutable: true);
                    _device.TagBufferCategory(_highlightObjectCb, GpuMemoryCategory.ConstantBuffers);
                }
                else
                    _device.UpdateBuffer<ShadowCasterCb>(_highlightObjectCb, [data]);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _highlightObjectCb);
                if (alphaClip)
                {
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ShadowCasterCb.Slot, _highlightObjectCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterBaseMapSlot, texture.Image);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, SceneRendererBuiltinShaders.ShadowCasterLinearSamplerSlot,
                        sampler.IsValid ? sampler : EnsureFallbackLinearWrapSampler());
                }
                _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));

                // Limit composition to the projected bounds plus each pass's own displacement.
                var mvp = item.WorldUnity * frame.ViewProj;
                for (int c = 0; c < 8; c++)
                {
                    var clip = Vec4.Transform(new Vec4(
                        (c & 1) == 0 ? mesh.LocalMin.X : mesh.LocalMax.X,
                        (c & 2) == 0 ? mesh.LocalMin.Y : mesh.LocalMax.Y,
                        (c & 4) == 0 ? mesh.LocalMin.Z : mesh.LocalMax.Z, 1f), mvp);
                    minW = MathF.Min(minW, clip.W);
                    maxW = MathF.Max(maxW, clip.W);
                    if (clip.W <= 0f)
                        continue;
                    var pixel = new Vec2(x + (1f + clip.X / clip.W) * width * 0.5f,
                        y + (1f - clip.Y / clip.W) * height * 0.5f);
                    min = Vec2.Min(min, pixel);
                    max = Vec2.Max(max, pixel);
                }
            }
            if (maxW <= 0f)
                return;
            if (minW <= 0f)
            {
                // The bounds cross the eye plane and project to an unbounded rectangle.
                min = new Vec2(x, y);
                max = new Vec2(x + width, y + height);
            }
            _device.ClearBindings();

            // Highlight Plus offsets are percentages of clip space. The aspect correction
            // on the vertical offset makes the displacement isotropic in pixel space.
            float widthScale = width / 200f;
            if (!effect.ConstantWidth)
                widthScale /= (MathF.Max(0f, minW) + maxW) * 0.5f;

            if (effect.Glow > 0f && effect.GlowWidth > 0f)
            {
                bool additive = effect.GlowBlendMode == 0;
                if (effect.GlowQuality == 2)
                    Composite(HighlightLayer.Glow, effect.GlowColor, effect.Glow, effect.GlowWidth,
                        effect.GlowVisibility, effect.GlowQuality, additive);
                else
                    for (int i = 0; i < effect.GlowPasses.Count; i++)
                    {
                        var pass = effect.GlowPasses[i];
                        Composite(HighlightLayer.Glow, pass.Color, effect.Glow * pass.Alpha,
                            pass.Offset * effect.GlowWidth, effect.GlowVisibility, effect.GlowQuality, additive);
                    }
            }
            Composite(HighlightLayer.Outline, effect.OutlineColor, effect.Outline, effect.OutlineWidth,
                effect.OutlineVisibility, effect.OutlineQuality);
            Composite(HighlightLayer.Overlay, effect.OverlayColor, effect.Overlay, 0f, 0, 0);
            Composite(HighlightLayer.InnerGlow, effect.InnerGlowColor, effect.InnerGlow, effect.InnerGlowWidth, 0, 1);

            void Composite(HighlightLayer layer, Vec4 color, float intensity, float size,
                int visibility, int quality, bool additive = false)
            {
                if (intensity <= 0f || color.W <= 0f || (size <= 0f && layer != HighlightLayer.Overlay))
                    return;
                token.ThrowIfCancellationRequested();
                float radius = size * widthScale;
                float padding = MathF.Ceiling(radius);
                int left = (int)Math.Clamp(MathF.Floor(min.X - padding), x, x + width);
                int top = (int)Math.Clamp(MathF.Floor(min.Y - padding), y, y + height);
                int right = (int)Math.Clamp(MathF.Ceiling(max.X + padding), x, x + width);
                int bottom = (int)Math.Clamp(MathF.Ceiling(max.Y + padding), y, y + height);
                if (left >= right || top >= bottom)
                    return;
                var pipeline = GetHighlightPipeline(additive);
                color.W *= intensity;
                Span<Vec4> constants = stackalloc Vec4[]
                {
                    color, new(radius, visibility, (float)layer, quality), new(x, y, x + width, y + height)
                };
                if (!_highlightCompositeCb.IsValid)
                {
                    _highlightCompositeCb = _device.CreateBuffer<Vec4>(constants, PreviewBufferKind.Constant, mutable: true);
                    _device.TagBufferCategory(_highlightCompositeCb, GpuMemoryCategory.ConstantBuffers);
                }
                else
                    _device.UpdateBuffer<Vec4>(_highlightCompositeCb, constants);
                _device.SetRenderPass(new PreviewRenderPassDesc(_target, default, pipeline, left, top, right - left, bottom - top));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _highlightCompositeCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _highlightMask);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthTexture);
                _device.DrawVertices(3);
            }
        }

        private enum HighlightLayer { Overlay, InnerGlow, Outline, Glow }

        private GpuGraphicsPipelineHandle GetHighlightPipeline(bool additive)
        {
            ref var pipeline = ref (additive ? ref _highlightAdditive : ref _highlightAlpha);
            if (pipeline.IsValid)
                return pipeline;
            const string resource = "HighlightPlusComposite.dxbc";
            using var stream = typeof(ShaderPreviewRenderer).Assembly.GetManifestResourceStream(resource)
                ?? throw new InvalidDataException($"Missing Highlight Plus shader {resource}.");
            byte[] bytes = new byte[checked((int)stream.Length)];
            stream.ReadExactly(bytes);
            pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(bytes),
                State: CreateFullscreenPassState() with
                {
                    Blend = true, Source = ShaderPreviewBlend.One,
                    Destination = additive ? ShaderPreviewBlend.One : ShaderPreviewBlend.OneMinusSrcAlpha,
                    SourceAlpha = ShaderPreviewBlend.Zero, DestinationAlpha = ShaderPreviewBlend.One,
                    Operation = ShaderPreviewBlendOp.Add, AlphaOperation = ShaderPreviewBlendOp.Add
                },
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes, VertexStride: 0));
            return pipeline;
        }
    }
}
