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

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        // On-demand 2D Light Cookie Atlas (1024x1024, 6 mips, up to 16 256x256 tiles; 0 GPU cost if unused)
        private const int HdrpCookieAtlasSize = 1024;
        private const int HdrpCookieTileSize = 256;
        private const int HdrpCookieGridDim = HdrpCookieAtlasSize / HdrpCookieTileSize;
        private const int HdrpMaxCookies = HdrpCookieGridDim * HdrpCookieGridDim;
        private const int HdrpCookieMipCount = 6;
        private readonly Dictionary<string, Vec4> _hdrpCookieTiles = new(StringComparer.OrdinalIgnoreCase);
        private int _hdrpCookieNextSlot;
        private long _hdrpCookieAtlasVersion;
        private GpuTextureHandle _hdrpCookieAtlas;
        private GpuTextureHandle _hdrpCookieScratchA;
        private GpuTextureHandle _hdrpCookieScratchB;
        private GpuTextureHandle _hdrpWhite2D;
        private GpuGraphicsPipelineHandle _hdrpCookieBlit2DPipeline;
        private GpuGraphicsPipelineHandle _hdrpCookieBlitCubeOctPipeline;
        private GpuGraphicsPipelineHandle _hdrpCookieDownsamplePipeline;
        private GpuBufferHandle _hdrpCookieCb;
        private bool _hdrpCookieResourcesInitialized;

        public void SetHdrpLightCookies(IReadOnlyDictionary<string, ShaderPreviewTexture>? cookies)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            using (_device.EnterContextScope())
            {
                _hdrpCookieTiles.Clear();
                _hdrpCookieNextSlot = 0;

                if (cookies is { Count: > 0 })
                {
                    foreach (var (key, texture) in cookies)
                    {
                        if (string.IsNullOrWhiteSpace(key) || texture == null) continue;
                        AddHdrpLightCookieLocked(key, texture);
                    }
                }

                _hdrpCookieAtlasVersion++;
            }
        }

        public void AddHdrpLightCookie(string assetUniqueId, ShaderPreviewTexture texture)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrWhiteSpace(assetUniqueId) || texture == null)
            {
                return;
            }

            using (_device.EnterContextScope())
            {
                if (AddHdrpLightCookieLocked(assetUniqueId, texture))
                {
                    _hdrpCookieAtlasVersion++;
                }
            }
        }

        private bool AddHdrpLightCookieLocked(string key, ShaderPreviewTexture texture)
        {
            if (_hdrpCookieTiles.ContainsKey(key) || _hdrpCookieNextSlot >= HdrpMaxCookies)
            {
                return false;
            }
            if (texture.Dimension is not (ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Cube))
            {
                return false;
            }

            EnsureHdrpCookieResources();
            var srcGpu = GetOrUploadSharedTexture(texture, $"__hdrp_cookie_{key}");
            if (!srcGpu.Image.IsValid)
            {
                return false;
            }

            int slot = _hdrpCookieNextSlot++;
            int tileX = (slot % HdrpCookieGridDim) * HdrpCookieTileSize;
            int tileY = (slot / HdrpCookieGridDim) * HdrpCookieTileSize;
            bool alphaOnly = texture.Format == PreviewTextureFormat.A8Unorm;
            bool isCube = texture.Dimension == ShaderPreviewTextureDimension.Cube;

            _device.ClearBindings();

            // 1. Decode/project source cookie into 256x256 scratchA.
            var blitParams = new Vec4(alphaOnly ? 1f : 0f, 1f, 1f, 0f);
            _device.UpdateBuffer<Vec4>(_hdrpCookieCb, [blitParams]);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpCookieScratchA,
                DepthTarget: default,
                Pipeline: isCube ? _hdrpCookieBlitCubeOctPipeline : _hdrpCookieBlit2DPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: HdrpCookieTileSize,
                ViewportHeight: HdrpCookieTileSize));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, srcGpu.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // 2. Copy scratchA -> cookie atlas mip 0 at tile rect.
            var copyParams = new Vec4(0f, 1f, 1f, 0f);
            _device.UpdateBuffer<Vec4>(_hdrpCookieCb, [copyParams]);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: _hdrpCookieAtlas,
                DepthTarget: default,
                Pipeline: _hdrpCookieBlit2DPipeline,
                ViewportX: tileX,
                ViewportY: tileY,
                ViewportWidth: HdrpCookieTileSize,
                ViewportHeight: HdrpCookieTileSize,
                RenderTargetArraySlice: -1,
                RenderTargetMipSlice: 0));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieScratchA);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // 3. Ping-pong tile-clamped 4-tap downsample into mips 1..5 (zero cross-tile bleed, zero SRV/RTV hazard).
            GpuTextureHandle srcTex = _hdrpCookieScratchA;
            int srcTexDim = HdrpCookieTileSize;
            GpuTextureHandle dstTex = _hdrpCookieScratchB;
            int dstTexDim = HdrpCookieTileSize >> 1;
            int activeDim = HdrpCookieTileSize;

            for (int mip = 1; mip < HdrpCookieMipCount; mip++)
            {
                int nextDim = Math.Max(1, HdrpCookieTileSize >> mip);
                float maxU = activeDim / (float)srcTexDim;
                float halfTexel = 0.5f / srcTexDim;
                var downParams = new Vec4(maxU, maxU, halfTexel, halfTexel);
                _device.UpdateBuffer<Vec4>(_hdrpCookieCb, [downParams]);

                // Write atlas mip directly from srcTex.
                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: _hdrpCookieAtlas,
                    DepthTarget: default,
                    Pipeline: _hdrpCookieDownsamplePipeline,
                    ViewportX: tileX >> mip,
                    ViewportY: tileY >> mip,
                    ViewportWidth: nextDim,
                    ViewportHeight: nextDim,
                    RenderTargetArraySlice: -1,
                    RenderTargetMipSlice: mip));
                _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
                _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, srcTex);
                _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                _device.DrawVertices(3);
                _device.ClearBindings();

                if (mip + 1 < HdrpCookieMipCount)
                {
                    // Also populate dstTex so next mip reads it cleanly.
                    _device.SetRenderPass(new PreviewRenderPassDesc(
                        ColorTarget: dstTex,
                        DepthTarget: default,
                        Pipeline: _hdrpCookieDownsamplePipeline,
                        ViewportX: 0,
                        ViewportY: 0,
                        ViewportWidth: nextDim,
                        ViewportHeight: nextDim));
                    _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                    _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
                    _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, srcTex);
                    _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
                    _device.DrawVertices(3);
                    _device.ClearBindings();

                    (srcTex, dstTex) = (dstTex, srcTex);
                    (srcTexDim, dstTexDim) = (dstTexDim, srcTexDim);
                    activeDim = nextDim;
                }
            }

            const float invAtlas = 1f / HdrpCookieAtlasSize;
            float tileScale = HdrpCookieTileSize * invAtlas;
            _hdrpCookieTiles[key] = new Vec4(tileScale, tileScale, tileX * invAtlas, tileY * invAtlas);
            return true;
        }

        private void EnsureHdrpCookieResources()
        {
            EnsureCubemapBakeResources();
            if (_hdrpCookieResourcesInitialized)
            {
                return;
            }

            _hdrpCookieAtlas = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpCookieAtlasSize,
                Height: HdrpCookieAtlasSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                MipLevels: HdrpCookieMipCount,
                ArraySize: 1));
            _hdrpCookieScratchA = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpCookieTileSize,
                Height: HdrpCookieTileSize,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                MipLevels: 1,
                ArraySize: 1));
            _hdrpCookieScratchB = _device.CreateTexture(new PreviewTextureDesc(
                Width: HdrpCookieTileSize >> 1,
                Height: HdrpCookieTileSize >> 1,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                MipLevels: 1,
                ArraySize: 1));

            var fsState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false };
            var fsVs = SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs);
            _hdrpCookieBlit2DPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: HdrpDeferredLighting.CookieBlit2DFragment.Value,
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpCookieBlitCubeOctPipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: HdrpDeferredLighting.CookieBlitCubeOctFragment.Value,
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpCookieDownsamplePipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: fsVs,
                Fragment: HdrpDeferredLighting.CookieDownsampleFragment.Value,
                State: fsState,
                VertexAttributes: SceneRendererBuiltinShaders.FullscreenVertexAttributes,
                VertexStride: 0));
            _hdrpCookieCb = _device.CreateBuffer<Vec4>([default], PreviewBufferKind.Constant, mutable: true);
            _hdrpCookieResourcesInitialized = true;
        }

        private GpuTextureHandle EnsureHdrpWhite2D()
        {
            if (_hdrpWhite2D.IsValid)
            {
                return _hdrpWhite2D;
            }

            var white = SoftUniformDefaults.CreateSolid2D([255, 255, 255, 255]);
            _hdrpWhite2D = GetOrUploadSharedTexture(white, "__hdrp_white_2d").Image;
            return _hdrpWhite2D;
        }

        private bool TryResolveHdrpCookieRect(Scene3DAssetRef? maybeRef, out Vec4 scaleOffset)
        {
            if (maybeRef is { IsValid: true } cookieRef && _hdrpCookieTiles.Count > 0)
            {
                if (_hdrpCookieTiles.TryGetValue(cookieRef.EffectiveUniqueId, out scaleOffset))
                {
                    return true;
                }
                string fallbackKey = $"{cookieRef.SourceFileName}#{cookieRef.PathId}";
                if (_hdrpCookieTiles.TryGetValue(fallbackKey, out scaleOffset))
                {
                    return true;
                }
            }

            scaleOffset = default;
            return false;
        }
    }
}
