using System;
using System.Collections.Generic;
using System.IO;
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
        private GpuGraphicsPipelineHandle _advSsrPipeline;
        private GpuBufferHandle _advSsrCb;
        private bool _advSsrInitialized;

        private GpuGraphicsPipelineHandle _advApvApplyPipeline;
        private GpuGraphicsPipelineHandle _advApvApplyMaskedPipeline;
        private GpuGraphicsPipelineHandle _apvStencilClearPipeline;
        private GpuBufferHandle _apvStencilMarkCb;
        private readonly Dictionary<(PreviewVertexLayoutKind Layout, ShaderPreviewCull Cull, bool FrontCcw), GpuGraphicsPipelineHandle> _apvStencilMarkPipelines = new();
        private readonly List<(Scene3DShaderDraw Draw, PreviewVertexLayoutKind Layout, ShaderPreviewCull Cull, bool FrontCcw, CbRingSlice Slice)> _apvStencilMarkDrawsScratch = new();
        private GpuBufferHandle _advApvApplyCb;
        private GpuBufferHandle _hdrpLitApvCb;
        private GpuTextureHandle _apvShL0Tex;
        private GpuTextureHandle _apvShL1XTex;
        private GpuTextureHandle _apvShL1YTex;
        private GpuTextureHandle _apvShL1ZTex;
        private GpuTextureHandle _apvResL0L1RxTex;
        private GpuTextureHandle _apvResL1GL1RyTex;
        private GpuTextureHandle _apvResL1BL1RzTex;
        private GpuTextureHandle _apvValidityTex;
        private GpuTextureHandle _apvSkyOcclusionTex;
        private GpuTextureHandle _apvFallbackIndex3DTex;
        private GpuTextureHandle _apvFallbackCellIndices2DTex;
        private GpuTextureHandle _apvFallbackColor3DTex;
        private GpuTextureHandle _apvFallbackValidity3DTex;
        private long _apvUploadedGeneration = -1;
        private bool _advApvInitialized;

        // --- 5B. Adaptive Probe Volume (APV) Spatial 3D SH Brick Pass ---

        private void PrepareHdrpLitApv(AdaptiveProbeVolumeData apv, float exposure)
        {
            EnsureAdaptiveProbeVolumeResources(apv);
            var size = apv.WorldMaxUnity - apv.WorldMinUnity;
            ReadOnlySpan<Vec4> cb =
            [
                new Vec4(apv.WorldMinUnity, apv.Intensity * exposure),
                new Vec4(Vec3.One / size, 0f),
                new Vec4(0.5f / apv.GridX, 0.5f / apv.GridY, 0.5f / apv.GridZ, 0f)
            ];
            if (!_hdrpLitApvCb.IsValid)
                _hdrpLitApvCb = _device.CreateBuffer<Vec4>(cb, PreviewBufferKind.Constant, mutable: true);
            else
                _device.UpdateBuffer<Vec4>(_hdrpLitApvCb, cb);
        }

        private void BindHdrpLitApv()
        {
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 5, _hdrpLitApvCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 16, _apvShL0Tex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 17, _apvShL1XTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 18, _apvShL1YTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 19, _apvShL1ZTex);
            LastFrameApvActive = true;
        }

        private void ReleaseAdaptiveProbeVolumeExtraTextures()
        {
            ReleaseTexture(_apvResL0L1RxTex);
            ReleaseTexture(_apvResL1GL1RyTex);
            ReleaseTexture(_apvResL1BL1RzTex);
            ReleaseTexture(_apvValidityTex);
            ReleaseTexture(_apvSkyOcclusionTex);
            ReleaseTexture(_apvFallbackIndex3DTex);
            ReleaseTexture(_apvFallbackCellIndices2DTex);
            ReleaseTexture(_apvFallbackColor3DTex);
            ReleaseTexture(_apvFallbackValidity3DTex);
            _apvResL0L1RxTex = default;
            _apvResL1GL1RyTex = default;
            _apvResL1BL1RzTex = default;
            _apvValidityTex = default;
            _apvSkyOcclusionTex = default;
            _apvFallbackIndex3DTex = default;
            _apvFallbackCellIndices2DTex = default;
            _apvFallbackColor3DTex = default;
            _apvFallbackValidity3DTex = default;
        }

        private GpuTextureHandle EnsureApvFallbackColor3D()
        {
            if (_apvFallbackColor3DTex.IsValid)
            {
                return _apvFallbackColor3DTex;
            }
            ReadOnlySpan<byte> zero = [0, 0, 0, 0, 0, 0, 0, 0];
            var sub = new PreviewTextureSubresource(Offset: 0, Length: 8, RowPitch: 8, SlicePitch: 8);
            _apvFallbackColor3DTex = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: 1),
                zero,
                [sub]);
            return _apvFallbackColor3DTex;
        }

        private GpuTextureHandle EnsureApvFallbackValidity3D()
        {
            if (_apvFallbackValidity3DTex.IsValid)
            {
                return _apvFallbackValidity3DTex;
            }
            ReadOnlySpan<byte> white = [255, 255, 255, 255];
            var sub = new PreviewTextureSubresource(Offset: 0, Length: 4, RowPitch: 4, SlicePitch: 4);
            _apvFallbackValidity3DTex = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: 1),
                white,
                [sub]);
            return _apvFallbackValidity3DTex;
        }

        private GpuTextureHandle EnsureApvFallbackIndex3D()
        {
            if (_apvFallbackIndex3DTex.IsValid)
            {
                return _apvFallbackIndex3DTex;
            }
            ReadOnlySpan<byte> zero = [0, 0, 0, 0];
            var sub = new PreviewTextureSubresource(Offset: 0, Length: 4, RowPitch: 4, SlicePitch: 4);
            _apvFallbackIndex3DTex = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: 1),
                zero,
                [sub]);
            return _apvFallbackIndex3DTex;
        }

        private GpuTextureHandle EnsureApvFallbackCellIndices2D()
        {
            if (_apvFallbackCellIndices2DTex.IsValid)
            {
                return _apvFallbackCellIndices2DTex;
            }
            ReadOnlySpan<byte> zero = [0, 0, 0, 0];
            var sub = new PreviewTextureSubresource(Offset: 0, Length: 4, RowPitch: 4, SlicePitch: 4);
            _apvFallbackCellIndices2DTex = _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: 1,
                    Height: 1,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1),
                zero,
                [sub]);
            return _apvFallbackCellIndices2DTex;
        }

        private GpuTextureHandle CreateApvPackedTexture3D(AdaptiveProbeVolumeData apv, Vec3[] rgbSource, Vec3[] alphaSource, int alphaComponent)
        {
            int count = rgbSource.Length;
            var packed = new Half[checked(count * 4)];
            for (int i = 0; i < count; i++)
            {
                int o = i * 4;
                var rgb = rgbSource[i];
                var aSrc = alphaSource[i];
                float a = alphaComponent switch
                {
                    0 => aSrc.X,
                    1 => aSrc.Y,
                    _ => aSrc.Z
                };
                packed[o + 0] = (Half)Math.Clamp(rgb.X, (float)Half.MinValue, (float)Half.MaxValue);
                packed[o + 1] = (Half)Math.Clamp(rgb.Y, (float)Half.MinValue, (float)Half.MaxValue);
                packed[o + 2] = (Half)Math.Clamp(rgb.Z, (float)Half.MinValue, (float)Half.MaxValue);
                packed[o + 3] = (Half)Math.Clamp(a, (float)Half.MinValue, (float)Half.MaxValue);
            }
            var bytes = MemoryMarshal.AsBytes(packed.AsSpan());
            int rowPitch = checked(apv.GridX * 8);
            int slicePitch = checked(rowPitch * apv.GridY);
            var sub = new PreviewTextureSubresource(Offset: 0, Length: bytes.Length, RowPitch: rowPitch, SlicePitch: slicePitch);
            return _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: apv.GridX,
                    Height: apv.GridY,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: apv.GridZ),
                bytes,
                [sub]);
        }

        private GpuTextureHandle CreateApvPackedL1ChannelTexture3D(AdaptiveProbeVolumeData apv, int rgbChannel, Vec3[] alphaSource)
        {
            var l1x = apv.L1X;
            var l1y = apv.L1Y;
            var l1z = apv.L1Z;
            int count = l1x.Length;
            var packed = new Half[checked(count * 4)];
            for (int i = 0; i < count; i++)
            {
                int o = i * 4;
                float r = rgbChannel == 1 ? l1x[i].Y : l1x[i].Z;
                float g = rgbChannel == 1 ? l1y[i].Y : l1y[i].Z;
                float b = rgbChannel == 1 ? l1z[i].Y : l1z[i].Z;
                float a = alphaSource[i].X;
                packed[o + 0] = (Half)Math.Clamp(r, (float)Half.MinValue, (float)Half.MaxValue);
                packed[o + 1] = (Half)Math.Clamp(g, (float)Half.MinValue, (float)Half.MaxValue);
                packed[o + 2] = (Half)Math.Clamp(b, (float)Half.MinValue, (float)Half.MaxValue);
                packed[o + 3] = (Half)Math.Clamp(a, (float)Half.MinValue, (float)Half.MaxValue);
            }
            var bytes = MemoryMarshal.AsBytes(packed.AsSpan());
            int rowPitch = checked(apv.GridX * 8);
            int slicePitch = checked(rowPitch * apv.GridY);
            var sub = new PreviewTextureSubresource(Offset: 0, Length: bytes.Length, RowPitch: rowPitch, SlicePitch: slicePitch);
            return _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: apv.GridX,
                    Height: apv.GridY,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: apv.GridZ),
                bytes,
                [sub]);
        }

        private void DisposeApvStencilResources()
        {
            foreach (var pipeline in _apvStencilMarkPipelines.Values)
            {
                ReleaseGraphicsPipeline(pipeline);
            }
            _apvStencilMarkPipelines.Clear();
            ReleaseGraphicsPipeline(_advApvApplyMaskedPipeline);
            ReleaseGraphicsPipeline(_apvStencilClearPipeline);
            ReleaseBuffer(_apvStencilMarkCb);
            _advApvApplyMaskedPipeline = default;
            _apvStencilClearPipeline = default;
            _apvStencilMarkCb = default;
        }

        private void EnsureAdaptiveProbeVolumeResources(AdaptiveProbeVolumeData apv)
        {
            if (_apvUploadedGeneration == _adaptiveProbeVolumeGeneration && _apvShL0Tex.IsValid)
            {
                return;
            }

            ReleaseTexture(_apvShL0Tex);
            ReleaseTexture(_apvShL1XTex);
            ReleaseTexture(_apvShL1YTex);
            ReleaseTexture(_apvShL1ZTex);
            ReleaseAdaptiveProbeVolumeExtraTextures();

            _apvShL0Tex = CreateApvBandTexture3D(apv, apv.L0);
            _apvShL1XTex = CreateApvBandTexture3D(apv, apv.L1X);
            _apvShL1YTex = CreateApvBandTexture3D(apv, apv.L1Y);
            _apvShL1ZTex = CreateApvBandTexture3D(apv, apv.L1Z);
            _apvResL0L1RxTex = CreateApvPackedTexture3D(apv, apv.L0, apv.L1X, alphaComponent: 0);
            _apvResL1GL1RyTex = CreateApvPackedL1ChannelTexture3D(apv, rgbChannel: 1, apv.L1Y);
            _apvResL1BL1RzTex = CreateApvPackedL1ChannelTexture3D(apv, rgbChannel: 2, apv.L1Z);
            EnsureApvFallbackIndex3D();
            EnsureApvFallbackCellIndices2D();
            if (apv.HasValidity)
            {
                _apvValidityTex = CreateApvValidityTexture3D(apv);
            }
            if (apv.HasSkyOcclusion)
            {
                _apvSkyOcclusionTex = CreateApvSkyOcclusionTexture3D(apv);
            }
            _apvUploadedGeneration = _adaptiveProbeVolumeGeneration;
        }

        private GpuTextureHandle CreateApvValidityTexture3D(AdaptiveProbeVolumeData apv)
        {
            var bytes = apv.PackValidityAsRgba8();
            int rowPitch = checked(apv.GridX * 4);
            int slicePitch = checked(rowPitch * apv.GridY);
            var sub = new PreviewTextureSubresource(Offset: 0, Length: bytes.Length, RowPitch: rowPitch, SlicePitch: slicePitch);
            return _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: apv.GridX,
                    Height: apv.GridY,
                    Format: PreviewTextureFormat.Rgba8Unorm,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: apv.GridZ),
                bytes,
                [sub]);
        }

        private GpuTextureHandle CreateApvSkyOcclusionTexture3D(AdaptiveProbeVolumeData apv)
        {
            var packed = apv.PackSkyOcclusionAsRgba16F();
            var bytes = MemoryMarshal.AsBytes(packed.AsSpan());
            int rowPitch = checked(apv.GridX * 8);
            int slicePitch = checked(rowPitch * apv.GridY);
            var sub = new PreviewTextureSubresource(Offset: 0, Length: bytes.Length, RowPitch: rowPitch, SlicePitch: slicePitch);
            return _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: apv.GridX,
                    Height: apv.GridY,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: apv.GridZ),
                bytes,
                [sub]);
        }

        private void CountOpaqueLightmappedDraws(out int lightmappedCount, out int totalOpaqueCount)
        {
            lightmappedCount = 0;
            totalOpaqueCount = 0;
            AccumulateList(_opaqueLinearScratch, ref lightmappedCount, ref totalOpaqueCount);
            AccumulateList(_opaqueDeferredScratch, ref lightmappedCount, ref totalOpaqueCount);
            AccumulateList(_builtinDeferredScratch, ref lightmappedCount, ref totalOpaqueCount);
            AccumulateList(_hdrpDeferredScratch, ref lightmappedCount, ref totalOpaqueCount);
            AccumulateList(_opaqueGammaScratch, ref lightmappedCount, ref totalOpaqueCount);

            void AccumulateList(List<Scene3DShaderDraw> list, ref int lmCount, ref int totCount)
            {
                var span = CollectionsMarshal.AsSpan(list);
                for (int i = 0; i < span.Length; i++)
                {
                    totCount++;
                    int lmIdx = span[i].LightmapIndex;
                    if (lmIdx >= 0 && _lightmaps.ContainsKey(lmIdx))
                    {
                        lmCount++;
                    }
                }
            }
        }

        private bool HasUnlightmappedOpaqueDraws()
        {
            CountOpaqueLightmappedDraws(out int lightmappedCount, out int totalOpaqueCount);
            return totalOpaqueCount > 0 && lightmappedCount < totalOpaqueCount;
        }

        private void EnsureApvStencilPipelines()
        {
            const byte apvMaskBit = 0x80;
            if (!_advApvApplyMaskedPipeline.IsValid)
            {
                var testFace = new ShaderPreviewStencilFace(
                    ShaderPreviewDepth.NotEqual,
                    ShaderPreviewStencilOp.Keep,
                    ShaderPreviewStencilOp.Keep,
                    ShaderPreviewStencilOp.Keep);
                var maskedState = CreateFullscreenPassState() with
                {
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Stencil = new ShaderPreviewStencil(apvMaskBit, apvMaskBit, 0, testFace, testFace)
                };
                _advApvApplyMaskedPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(AdvancedPostFxShaders.AdaptiveProbeVolumeApplyPsBytecode),
                    State: maskedState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0));
            }
            if (!_apvStencilClearPipeline.IsValid)
            {
                var clearFace = new ShaderPreviewStencilFace(
                    ShaderPreviewDepth.Always,
                    ShaderPreviewStencilOp.Replace,
                    ShaderPreviewStencilOp.Keep,
                    ShaderPreviewStencilOp.Keep);
                var clearState = new ShaderPreviewState
                {
                    Cull = ShaderPreviewCull.Off,
                    ZTest = ShaderPreviewDepth.Always,
                    ZWrite = false,
                    Blend = false,
                    ColorMask = 0,
                    Stencil = new ShaderPreviewStencil(0, apvMaskBit, apvMaskBit, clearFace, clearFace)
                };
                _apvStencilClearPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                    Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
                    Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaquePs),
                    State: clearState,
                    VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                    VertexStride: 0,
                    DepthOnly: true));
            }
            if (!_apvStencilMarkCb.IsValid)
            {
                _apvStencilMarkCb = _device.CreateBuffer<ShadowCasterCb>([ShadowCasterCb.CreateDefault()], PreviewBufferKind.Constant, mutable: true);
            }
        }

        private GpuGraphicsPipelineHandle GetOrCreateApvStencilMarkPipeline(
            PreviewVertexLayoutKind layout,
            ShaderPreviewCull cull,
            bool frontCounterClockwise)
        {
            var key = (layout, cull, frontCounterClockwise);
            if (_apvStencilMarkPipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            const byte apvMaskBit = 0x80;
            var markFace = new ShaderPreviewStencilFace(
                ShaderPreviewDepth.Always,
                ShaderPreviewStencilOp.Replace,
                ShaderPreviewStencilOp.Keep,
                ShaderPreviewStencilOp.Keep);
            var state = new ShaderPreviewState
            {
                Cull = cull,
                ZTest = ShaderPreviewDepth.GEqual,
                ZWrite = false,
                Blend = false,
                ColorMask = 0,
                Stencil = new ShaderPreviewStencil(apvMaskBit, apvMaskBit, apvMaskBit, markFace, markFace)
            };
            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaqueVs),
                Fragment: SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.ShadowCasterOpaquePs),
                State: state,
                VertexAttributes: SceneRendererBuiltinShaders.ShadowCasterVertexAttributes,
                VertexStride: ShaderPreviewRenderer.VertexStride,
                DepthOnly: true,
                FrontCounterClockwise: frontCounterClockwise,
                VertexLayout: layout));
            _apvStencilMarkPipelines.Add(key, pipeline);
            return pipeline;
        }

        private bool TryResolveApvStencilDrawState(
            in Scene3DShaderDraw draw,
            in SceneMesh mesh,
            out PreviewVertexLayoutKind layout,
            out ShaderPreviewCull cull,
            out bool frontCcw)
        {
            layout = default;
            cull = ShaderPreviewCull.Back;
            frontCcw = true;
            if (mesh.Count <= 0 || mesh.IsMutableVertexStreams)
            {
                return false;
            }
            if (draw.IsFallbackPbr)
            {
                if (!TryGetFallbackMaterial(draw.MaterialKey, out var fbMat))
                {
                    return false;
                }
                if (fbMat.Data.AlphaMode == 1 || fbMat.Data.AutoAlphaClip)
                {
                    return false;
                }
                cull = fbMat.Data.CullMode ?? (fbMat.Data.IsDoubleSided ? ShaderPreviewCull.Off : ShaderPreviewCull.Back);
            }
            else
            {
                if (!TryGetMaterial(draw.MaterialKey, out var mat))
                {
                    return false;
                }
                if (mat.HasAlphaTestShadowFallback
                    || mat.IsDepthPrepassAlphaTested
                    || mat.Passes.Length == 0
                    || mat.Passes[0].Operation.Pass.Hull != null
                    || mat.Passes[0].Operation.Pass.Domain != null)
                {
                    return false;
                }
                cull = mat.PrimaryCull;
            }

            layout = ResolveMeshVertexLayout(in mesh, depthOrShadowPass: true, canUseSplitDepth20: false);
            frontCcw = !IsMirroredTransform(draw.WorldUnity);
            return true;
        }

        private void MarkLightmappedOpaqueStencil(SceneFrameContext frameCtx, bool clearBitOnly)
        {
            const byte apvMaskBit = 0x80;
            if (clearBitOnly)
            {
                _device.ClearBindings();
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: default,
                    DepthTarget: _depthTexture,
                    Pipeline: _apvStencilClearPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: 0));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.DrawVertices(3);
                _device.ClearBindings();
                return;
            }

            _apvStencilMarkDrawsScratch.Clear();
            CollectList(_opaqueLinearScratch);
            CollectList(_opaqueDeferredScratch);
            CollectList(_builtinDeferredScratch);
            CollectList(_hdrpDeferredScratch);
            CollectList(_opaqueGammaScratch);
            if (_apvStencilMarkDrawsScratch.Count == 0)
            {
                return;
            }

            try
            {
                if (EnsureCbRingBuffer())
                {
                    int alignedCbSize = AlignCbRingSize(System.Runtime.CompilerServices.Unsafe.SizeOf<ShadowCasterCb>());
                    long totalBytes = (long)_apvStencilMarkDrawsScratch.Count * alignedCbSize;
                    if (totalBytes > 0 && totalBytes <= int.MaxValue)
                    {
                        var span = CollectionsMarshal.AsSpan(_apvStencilMarkDrawsScratch);
                        nint mapped = BeginCbRingChunkMap((int)totalBytes, out int startOffset);
                        int writeOffset = startOffset;
                        try
                        {
                            for (int i = 0; i < span.Length; i++)
                            {
                                var cb = new ShadowCasterCb
                                {
                                    LightViewProj = frameCtx.ViewProj,
                                    ObjectToWorld = span[i].Draw.WorldUnity,
                                    ShadowBias = Vec4.Zero,
                                    LightDir = Vec4.UnitY,
                                    UvScaleOffset = new Vec4(1f, 1f, 0f, 0f),
                                    Cutoff = Vec4.Zero
                                };
                                span[i] = span[i] with { Slice = PackStructToRing(mapped, ref writeOffset, in cb) };
                            }
                        }
                        finally
                        {
                            _device.UnmapDynamicBuffer(_cbRingBuffer);
                            _cbRingOffset = writeOffset;
                        }

                        var bindState = default(PassBindState);
                        for (int i = 0; i < span.Length; i++)
                        {
                            ref readonly var entry = ref span[i];
                            ref readonly var mesh = ref GetMeshByKey(entry.Draw.MeshKey);
                            var pipeline = GetOrCreateApvStencilMarkPipeline(entry.Layout, entry.Cull, entry.FrontCcw);
                            if (!bindState.HasPipeline || bindState.LastPipeline != pipeline)
                            {
                                _device.SetRenderPass(new PreviewRenderPassDesc(
                                    ColorTarget: default,
                                    DepthTarget: _depthTexture,
                                    Pipeline: pipeline,
                                    ViewportX: 0,
                                    ViewportY: 0,
                                    ViewportWidth: frameCtx.Width,
                                    ViewportHeight: frameCtx.Height,
                                    StencilReference: apvMaskBit));
                                bindState.HasPipeline = true;
                                bindState.LastPipeline = pipeline;
                                bindState.InvalidateConstantBuffers();
                            }
                            SetConstantBufferRangeTracked(
                                ref bindState,
                                trackBindState: true,
                                ShaderPreviewProgramKind.Vertex,
                                ShadowCasterCb.Slot,
                                _cbRingBuffer,
                                entry.Slice.ByteOffset,
                                entry.Slice.ByteSize);
                            BindMeshGeometry(in mesh, entry.Layout, PreviewPrimitiveTopology.TriangleList, ref bindState);
                            _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                        }
                        _device.ClearBindings();
                        return;
                    }
                }

                // Fallback path for backends without dynamic CB offset ranges: upload outside the render pass per draw.
                var fallbackSpan = CollectionsMarshal.AsSpan(_apvStencilMarkDrawsScratch);
                for (int i = 0; i < fallbackSpan.Length; i++)
                {
                    ref readonly var entry = ref fallbackSpan[i];
                    ref readonly var mesh = ref GetMeshByKey(entry.Draw.MeshKey);
                    var pipeline = GetOrCreateApvStencilMarkPipeline(entry.Layout, entry.Cull, entry.FrontCcw);
                    var cb = new ShadowCasterCb
                    {
                        LightViewProj = frameCtx.ViewProj,
                        ObjectToWorld = entry.Draw.WorldUnity,
                        ShadowBias = Vec4.Zero,
                        LightDir = Vec4.UnitY,
                        UvScaleOffset = new Vec4(1f, 1f, 0f, 0f),
                        Cutoff = Vec4.Zero
                    };
                    _device.ClearBindings();
                    _device.UpdateBuffer(_apvStencilMarkCb, MemoryMarshal.CreateReadOnlySpan(ref cb, 1));
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: default,
                        DepthTarget: _depthTexture,
                        Pipeline: pipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: frameCtx.Width,
                        ViewportHeight: frameCtx.Height,
                        StencilReference: apvMaskBit));
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, ShadowCasterCb.Slot, _apvStencilMarkCb);
                    var bindState = default(PassBindState);
                    BindMeshGeometry(in mesh, entry.Layout, PreviewPrimitiveTopology.TriangleList, ref bindState);
                    _device.DrawIndexed(mesh.Count, ResolveDrawStartIndex(in mesh));
                }
                _device.ClearBindings();
            }
            finally
            {
                _apvStencilMarkDrawsScratch.Clear();
            }

            void CollectList(List<Scene3DShaderDraw> list)
            {
                var span = CollectionsMarshal.AsSpan(list);
                for (int i = 0; i < span.Length; i++)
                {
                    ref readonly var draw = ref span[i];
                    if (draw.LightmapIndex < 0 || !_lightmaps.ContainsKey(draw.LightmapIndex))
                    {
                        continue;
                    }
                    if (!TryGetMeshSlot(draw.MeshKey, out _))
                    {
                        continue;
                    }
                    ref readonly var mesh = ref GetMeshByKey(draw.MeshKey);
                    if (!TryResolveApvStencilDrawState(in draw, in mesh, out var layout, out var cull, out bool frontCcw))
                    {
                        continue;
                    }
                    _apvStencilMarkDrawsScratch.Add((draw, layout, cull, frontCcw, default));
                }
            }
        }

        private GpuTextureHandle CreateApvBandTexture3D(AdaptiveProbeVolumeData apv, Vec3[] band)
        {
            var packed = apv.PackBandAsRgba16F(band);
            var bytes = MemoryMarshal.AsBytes(packed.AsSpan());
            int rowPitch = checked(apv.GridX * 8);
            int slicePitch = checked(rowPitch * apv.GridY);
            var sub = new PreviewTextureSubresource(Offset: 0, Length: bytes.Length, RowPitch: rowPitch, SlicePitch: slicePitch);
            return _device.CreateTexture(
                new PreviewTextureDesc(
                    Width: apv.GridX,
                    Height: apv.GridY,
                    Format: PreviewTextureFormat.Rgba16Float,
                    Usage: PreviewTextureUsage.ShaderResource,
                    MipLevels: 1,
                    ArraySize: 1,
                    Dimension: ShaderPreviewTextureDimension.Texture3D,
                    Depth: apv.GridZ),
                bytes,
                [sub]);
        }

        private void RenderAdaptiveProbeVolumePass(SceneFrameContext frameCtx)
        {
            if (!frameCtx.ApvActive || _adaptiveProbeVolume is not { IsValid: true, HasSpatialVariation: true } apv)
            {
                return;
            }

            CountOpaqueLightmappedDraws(out int lightmappedCount, out int totalOpaqueCount);
            if (!frameCtx.HdrpLitApv && (totalOpaqueCount == 0 || lightmappedCount == totalOpaqueCount))
            {
                return;
            }

            bool maskLightmapped = lightmappedCount > 0 && _depthTargetHasStencil && _depthTexture.IsValid;

            EnsureFullscreenPostPipelines();
            if (!_advApvInitialized)
            {
                _advApvApplyPipeline = CreateFullscreenEffectPipeline(AdvancedPostFxShaders.AdaptiveProbeVolumeApplyPsBytecode);
                _advApvApplyCb = _device.CreateBuffer<ApvApplyCb>([default], PreviewBufferKind.Constant, mutable: true);
                _advApvInitialized = true;
            }
            if (maskLightmapped)
            {
                EnsureApvStencilPipelines();
            }
            EnsureAdaptiveProbeVolumeResources(apv);
            _device.ClearBindings();
            CopyTargetToOpaqueCopy();

            if (maskLightmapped)
            {
                MarkLightmappedOpaqueStencil(frameCtx, clearBitOnly: false);
            }

            try
            {
                var size = apv.WorldMaxUnity - apv.WorldMinUnity;
                var invSize = new Vec3(
                    1f / MathF.Max(size.X, 1e-4f),
                    1f / MathF.Max(size.Y, 1e-4f),
                    1f / MathF.Max(size.Z, 1e-4f));
                float exposureScale = frameCtx.IsHdrpScene ? frameCtx.HdrpExposureMultiplier : 1f;

                var cb = new ApvApplyCb
                {
                    InvViewProj = frameCtx.InvViewProj,
                    VolumeMinAndStrength = new Vec4(apv.WorldMinUnity, apv.Intensity),
                    VolumeInvSizeAndExposure = new Vec4(invSize, exposureScale),
                    BaseShAr = frameCtx.ApvBaseSh.ShAr,
                    BaseShAg = frameCtx.ApvBaseSh.ShAg,
                    BaseShAb = frameCtx.ApvBaseSh.ShAb,
                    CameraPos = new Vec4(frameCtx.Eye, 0f),
                    ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height)
                };
                _device.UpdateBuffer<ApvApplyCb>(_advApvApplyCb, [cb]);

                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _target,
                    DepthTarget: maskLightmapped ? _depthTexture : default,
                    Pipeline: maskLightmapped ? _advApvApplyMaskedPipeline : _advApvApplyPipeline,
                    ViewportX: 0,
                    ViewportY: 0,
                    ViewportWidth: frameCtx.Width,
                    ViewportHeight: frameCtx.Height,
                    StencilReference: maskLightmapped ? (byte)0x80 : (byte)0));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, ApvApplyCb.Slot, _advApvApplyCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _opaqueCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Image);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, _apvShL0Tex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, _apvShL1XTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, _apvShL1YTex);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, _apvShL1ZTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _depthCopy.Sampler);
                _device.DrawVertices(3);
                _device.ClearBindings();
                LastFrameApvActive = true;
                LastFrameAdvancedPostFxPassCount++;
            }
            finally
            {
                if (maskLightmapped)
                {
                    MarkLightmappedOpaqueStencil(frameCtx, clearBitOnly: true);
                }
            }
        }

        // --- 5C. Screen-Space Reflections (SSR) ---

        [StructLayout(LayoutKind.Sequential)]
        private struct SceneSsrCb
        {
            public const int Slot = 0;
            public Mat4 InvViewProj;
            public Mat4 ViewProj;
            public Mat4 PrevViewProj;
            public Vec4 CameraPosAndOrtho;
            public Vec4 ScreenSize;
            public Vec4 TraceParams;
            public Vec4 LimitParams;
            public Vec4 SkyAndDefault;
            public Vec4 Flags;
            public Vec4 EnvParams;
            public Vec4 ClipPlanes;
            public Vec4 HdrpParams;
        }

        private void EnsureAdvancedSsrResources()
        {
            EnsureFullscreenPostPipelines();
            if (_advSsrInitialized)
            {
                return;
            }
            _advSsrPipeline = CreateFullscreenEffectPipeline(ReadSceneShaderBytecode("SceneSsr.dxbc"));
            _advSsrCb = _device.CreateBuffer<SceneSsrCb>([default], PreviewBufferKind.Constant, mutable: true);
            _device.TagBufferCategory(_advSsrCb, GpuMemoryCategory.ConstantBuffers);
            _advSsrInitialized = true;
        }

        internal void DisposeAdvancedSsrResources()
        {
            ReleaseBuffer(_advSsrCb);
            ReleaseGraphicsPipeline(_advSsrPipeline);
            ReleaseSsrColorPyramid();
            _advSsrCb = default;
            _advSsrPipeline = default;
            _advSsrInitialized = false;
        }

        private void RenderAdvancedSsrPass(SceneFrameContext frameCtx)
        {
            var ssr = frameCtx.AdvancedPostFx.ScreenSpaceReflection;
            if (!ssr.IsActive)
            {
                _ssrHistoryValid = false;
                return;
            }

            EnsureAdvancedSsrResources();
            var ssrInputs = ResolveSsrSceneInputs(frameCtx, ssr.MinSmoothness);
            _device.ClearBindings();

            GpuTextureHandle colorPyramid;
            int colorMipCount;
            if (frameCtx.HdrpColorPyramidReady && _hdrpColorPyramid.IsValid)
            {
                colorPyramid = _hdrpColorPyramid;
                colorMipCount = Math.Max(1, _hdrpColorPyramidMipCount);
            }
            else
            {
                colorPyramid = EnsureSsrColorPyramid(_target, frameCtx.Width, frameCtx.Height, out colorMipCount);
            }

            bool reversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            bool isOrtho = PipelineUniformContext.IsOrthographic(frameCtx.RenderProjection);
            float defaultSmoothness = ssrInputs.ResolvedDefaultSmoothness;
            float maxSteps = float.IsFinite(ssr.MaxRaySteps) ? MathF.Max(0f, ssr.MaxRaySteps) : 0f;
            float thickness = float.IsFinite(ssr.ObjectThickness) ? MathF.Max(0f, ssr.ObjectThickness) : 0f;
            float minSmooth = float.IsFinite(ssr.MinSmoothness) ? Math.Clamp(ssr.MinSmoothness, 0f, 1f) : 0f;
            float fadeStart = float.IsFinite(ssr.SmoothnessFadeStart) ? Math.Clamp(ssr.SmoothnessFadeStart, minSmooth, 1f) : minSmooth;
            float edgeFade = float.IsFinite(ssr.ScreenFadeDistance) ? MathF.Max(0f, ssr.ScreenFadeDistance) : 0f;
            float maxDist = float.IsFinite(ssr.MaxRayDistance) ? MathF.Max(0f, ssr.MaxRayDistance) : 0f;
            float intensity = float.IsFinite(ssr.Intensity) ? MathF.Max(0f, ssr.Intensity) : 0f;

            bool isHdrpGBuffer = ssrInputs.HasSceneNormalRoughness && frameCtx.IsHdrpScene && _gbuffer1.IsValid;
            bool isBuiltInUnormGBuffer = ssrInputs.HasSceneNormalRoughness && !isHdrpGBuffer
                && !(frameCtx.UrpDepthNormalsReady && _urpCameraNormalsTexture.IsValid)
                && frameCtx.UseBuiltInStandard;
            float gbufferLayout = !ssrInputs.HasSceneNormalRoughness ? 0f : (isHdrpGBuffer ? 1f : (isBuiltInUnormGBuffer ? 3f : 2f));
            bool hasAlbedoOrG0 = _hasOpaqueReflectionSurface || (frameCtx.IsHdrpScene && _gbuffer0.IsValid);
            var albedoOrG0Tex = _hasOpaqueReflectionSurface ? _refractionTintTex : hasAlbedoOrG0 ? _gbuffer0 : EnsureHdrpBlack2D();
            if (_hasOpaqueReflectionSurface) gbufferLayout = 2f;
            bool hasSpecularOrG2 = isHdrpGBuffer && _gbuffer2.IsValid;
            var specularOrG2Tex = hasSpecularOrG2 ? _gbuffer2 : EnsureHdrpBlack2D();
            bool hasBakedIbl = frameCtx.HasHdrpLightingIbl || frameCtx.DefaultSpecCube.Image.IsValid;
            int hdrpGen = frameCtx.IsHdrpScene ? ResolveHdrpGeneration(frameCtx) : 14;
            bool hasSkyCube = frameCtx.HdrpSkyCube.IsValid || frameCtx.DefaultSpecCube.Image.IsValid;
            var skyCube = frameCtx.HdrpSkyCube.IsValid
                ? frameCtx.HdrpSkyCube
                : (frameCtx.DefaultSpecCube.Image.IsValid ? frameCtx.DefaultSpecCube.Image : EnsureHdrpBlackCube());
            float maxSkyMip = frameCtx.HdrpSkyCube.IsValid
                ? MathF.Max(0f, SkyboxCubemapMips - 1)
                : MathF.Max(0f, frameCtx.HdrpDeferredIblMaxMip);
            float skyExposure = frameCtx.IsHdrpScene ? MathF.Max(0f, frameCtx.HdrpExposureMultiplier) : 1f;
            var historyTex = ssrInputs.HasTemporalHistory && ssrInputs.TemporalHistoryTexture.IsValid
                ? ssrInputs.TemporalHistoryTexture
                : EnsureHdrpBlack2D();

            var cb = new SceneSsrCb
            {
                InvViewProj = frameCtx.InvViewProj,
                ViewProj = frameCtx.ViewProj,
                PrevViewProj = ssrInputs.PreviousViewProj,
                CameraPosAndOrtho = new Vec4(frameCtx.Eye, isOrtho ? 1f : 0f),
                ScreenSize = new Vec4(frameCtx.Width, frameCtx.Height, 1f / frameCtx.Width, 1f / frameCtx.Height),
                TraceParams = new Vec4(maxSteps, thickness, minSmooth, fadeStart),
                LimitParams = new Vec4(edgeFade, maxDist, ssrInputs.TemporalStabilityWeight, intensity),
                SkyAndDefault = new Vec4(frameCtx.AmbientSkyLinear, defaultSmoothness),
                Flags = new Vec4(reversedZ ? 1f : 0f, ssrInputs.HasSceneNormalRoughness ? 1f : 0f, hasSkyCube ? 1f : 0f, colorMipCount),
                EnvParams = new Vec4(maxSkyMip, skyExposure, ssr.ReflectSky ? 1f : 0f, ssrInputs.HasTemporalHistory ? 1f : 0f),
                ClipPlanes = new Vec4(frameCtx.Near, frameCtx.Far, gbufferLayout, hasBakedIbl ? 1f : 0f),
                HdrpParams = new Vec4(hdrpGen, hasAlbedoOrG0 ? 1f : 0f, hasSpecularOrG2 ? 1f : 0f, 0f)
            };
            _device.UpdateBuffer<SceneSsrCb>(_advSsrCb, [cb]);

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _target,
                DepthTarget: default,
                Pipeline: _advSsrPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: frameCtx.Width,
                ViewportHeight: frameCtx.Height));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, SceneSsrCb.Slot, _advSsrCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, colorPyramid);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, ssrInputs.HiZDepthTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, ssrInputs.NormalRoughnessTexture);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, albedoOrG0Tex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 4, skyCube);
            var prevDepthTex = ssrInputs.HasTemporalHistory && ssrInputs.PrevDepthTexture.IsValid
                ? ssrInputs.PrevDepthTexture
                : EnsureHdrpBlack2D();
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 5, historyTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 6, specularOrG2Tex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, prevDepthTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _fallbackLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();
            if (ssrInputs.TemporalHistoryTexture.IsValid)
            {
                _device.CopyColor(_target, ssrInputs.TemporalHistoryTexture, resolveMultisample: false);
                if (ssrInputs.PrevDepthTexture.IsValid && _depthTexture.IsValid)
                {
                    _device.CopyColor(_depthTexture, ssrInputs.PrevDepthTexture, resolveMultisample: false);
                }
                _ssrHistoryValid = true;
            }
            LastFrameSsrActive = true;
            LastFrameAdvancedPostFxPassCount++;
        }
    }
}
