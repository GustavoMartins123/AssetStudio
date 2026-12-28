using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Pipelines;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        // The HDRP area-light shader samples levels 0 through 5. Align tile origins at every sampled mip.
        private const int HdrpCookieMipCount = 6;
        private const int CookieTileAlignment = 1 << (HdrpCookieMipCount - 1);

        private readonly record struct CookieTile(
            ShaderPreviewRenderer.GpuTexture Source,
            ShaderPreviewTextureDimension Dimension,
            bool AlphaOnly);

        private int _hdrpCookieAtlasSize;
        private int _hdrpCookieTileSize;
        private int _hdrpCookieGridDim;
        private int HdrpCookieAtlasSize => _hdrpCookieAtlasSize;

        private readonly List<CookieTile> _hdrpCookieTiles = new();
        private readonly Dictionary<string, int> _hdrpCookieSlotByKey = new(StringComparer.OrdinalIgnoreCase);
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
                _hdrpCookieSlotByKey.Clear();
                _hdrpCookieNextSlot = 0;

                if (cookies is { Count: > 0 })
                {
                    int targetGrid = (int)Math.Ceiling(Math.Sqrt(cookies.Count));
                    int maxDim = _device.Capabilities.MaxTexture2DDimension;
                    int largestSource = 0;
                    foreach (var texture in cookies.Values)
                    {
                        if (texture is { Dimension: ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Cube })
                        {
                            largestSource = Math.Max(largestSource, Math.Max(texture.Width, texture.Height));
                        }
                    }
                    if (largestSource > 0 && largestSource <= maxDim
                        && AlignedCookieSize(largestSource) <= maxDim / targetGrid)
                    {
                        EnsureHdrpCookieAtlasCapacity(targetGrid, AlignedCookieSize(largestSource));
                    }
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

        internal void SetLightCookie(Scene3DAssetRef cookieRef, ShaderPreviewTexture texture)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (!cookieRef.IsValid || texture == null)
            {
                return;
            }

            string primaryKey = cookieRef.EffectiveUniqueId;
            if (string.IsNullOrWhiteSpace(primaryKey))
            {
                return;
            }

            using (_device.EnterContextScope())
            {
                if (AddHdrpLightCookieLocked(primaryKey, texture))
                {
                    string sourceKey = $"{cookieRef.SourceFileName}#{cookieRef.PathId}";
                    int slot = _hdrpCookieSlotByKey[primaryKey];
                    if (_hdrpCookieSlotByKey.TryGetValue(sourceKey, out int previousSlot) && previousSlot != slot)
                    {
                        // A file name and path ID may be shared by distinct bundles.
                        _hdrpCookieSlotByKey[sourceKey] = -1;
                    }
                    else
                    {
                        _hdrpCookieSlotByKey[sourceKey] = slot;
                    }
                    _hdrpCookieAtlasVersion++;
                }
            }
        }

        private bool AddHdrpLightCookieLocked(string key, ShaderPreviewTexture texture)
        {
            if (texture.Dimension is not (ShaderPreviewTextureDimension.Texture2D or ShaderPreviewTextureDimension.Cube))
            {
                return false;
            }

            bool update = _hdrpCookieSlotByKey.TryGetValue(key, out int slot);
            if (update && slot < 0)
            {
                Logger.Warning($"Ambiguous light cookie reference '{key}'.");
                return false;
            }
            if (!update)
            {
                slot = _hdrpCookieNextSlot;
            }

            int maxDimension = _device.Capabilities.MaxTexture2DDimension;
            int sourceSize = Math.Max(texture.Width, texture.Height);
            if (texture.Width <= 0 || texture.Height <= 0 || sourceSize > maxDimension)
            {
                Logger.Warning($"Cannot upload light cookie '{key}' ({texture.Width}x{texture.Height}), device maximum is {maxDimension}.");
                return false;
            }
            int tileSize = Math.Max(_hdrpCookieNextSlot == 0 ? 0 : _hdrpCookieTileSize, AlignedCookieSize(sourceSize));
            int neededGrid = (int)Math.Ceiling(Math.Sqrt(Math.Max(_hdrpCookieNextSlot, slot + 1)));
            int maxGrid = maxDimension / tileSize;
            if (neededGrid > maxGrid)
            {
                Logger.Warning($"Light cookie '{key}' requires a {neededGrid}x{neededGrid} atlas of {tileSize}px tiles, beyond the device maximum of {maxDimension}px.");
                return false;
            }

            if (!_hdrpCookieAtlas.IsValid || neededGrid > _hdrpCookieGridDim || tileSize > _hdrpCookieTileSize)
            {
                int desiredGrid = neededGrid > _hdrpCookieGridDim
                    ? Math.Max(neededGrid, _hdrpCookieGridDim * 2)
                    : _hdrpCookieGridDim;
                EnsureHdrpCookieAtlasCapacity(Math.Min(maxGrid, desiredGrid), tileSize);
            }
            var srcGpu = GetOrUploadSharedTexture(texture, $"__hdrp_cookie_{key}");
            if (!srcGpu.Image.IsValid)
            {
                Logger.Warning($"The GPU did not accept light cookie '{key}'.");
                return false;
            }
            var tile = new CookieTile(srcGpu, texture.Dimension, texture.Format == PreviewTextureFormat.A8Unorm);
            if (update && _hdrpCookieTiles[slot] == tile)
            {
                return true;
            }
            BlitHdrpCookie(in tile, slot, _hdrpCookieAtlas, _hdrpCookieScratchA, _hdrpCookieScratchB, _hdrpCookieGridDim, _hdrpCookieTileSize);
            if (update)
            {
                _hdrpCookieTiles[slot] = tile;
            }
            else
            {
                _hdrpCookieSlotByKey[key] = slot;
                _hdrpCookieTiles.Add(tile);
                _hdrpCookieNextSlot++;
            }
            return true;
        }

        private static int AlignedCookieSize(int size) => checked((size + CookieTileAlignment - 1) & -CookieTileAlignment);

        private void BlitHdrpCookie(
            in CookieTile tile, int slot, GpuTextureHandle atlas, GpuTextureHandle scratchA, GpuTextureHandle scratchB,
            int gridDim, int tileSize)
        {
            int tileX = (slot % gridDim) * tileSize;
            int tileY = (slot / gridDim) * tileSize;
            bool alphaOnly = tile.AlphaOnly;
            bool isCube = tile.Dimension == ShaderPreviewTextureDimension.Cube;

            _device.ClearBindings();

            // Decode/project source cookie into scratchA at active tile resolution.
            var blitParams = new Vec4(alphaOnly ? 1f : 0f, 1f, 1f, 0f);
            _device.UpdateBuffer<Vec4>(_hdrpCookieCb, [blitParams]);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: scratchA,
                DepthTarget: default,
                Pipeline: isCube ? _hdrpCookieBlitCubeOctPipeline : _hdrpCookieBlit2DPipeline,
                ViewportX: 0,
                ViewportY: 0,
                ViewportWidth: tileSize,
                ViewportHeight: tileSize));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tile.Source.Image);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // Copy scratchA -> cookie atlas mip 0 at tile rect.
            var copyParams = new Vec4(0f, 1f, 1f, 0f);
            _device.UpdateBuffer<Vec4>(_hdrpCookieCb, [copyParams]);
            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: atlas,
                DepthTarget: default,
                Pipeline: _hdrpCookieBlit2DPipeline,
                ViewportX: tileX,
                ViewportY: tileY,
                ViewportWidth: tileSize,
                ViewportHeight: tileSize,
                RenderTargetArraySlice: -1,
                RenderTargetMipSlice: 0));
            _device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _hdrpCookieCb);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, scratchA);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _cubemapLinearClampSampler);
            _device.DrawVertices(3);
            _device.ClearBindings();

            // Ping-pong tile-clamped 4-tap downsample into remaining mips (zero cross-tile bleed, zero SRV/RTV hazard).
            GpuTextureHandle srcTex = scratchA;
            int srcTexDim = tileSize;
            GpuTextureHandle dstTex = scratchB;
            int dstTexDim = Math.Max(1, tileSize >> 1);
            int activeDim = tileSize;

            for (int mip = 1; mip < HdrpCookieMipCount; mip++)
            {
                int nextDim = Math.Max(1, tileSize >> mip);
                float maxU = activeDim / (float)srcTexDim;
                float halfTexel = 0.5f / srcTexDim;
                var downParams = new Vec4(maxU, maxU, halfTexel, halfTexel);
                _device.UpdateBuffer<Vec4>(_hdrpCookieCb, [downParams]);

                _device.SetRenderPass(new PreviewRenderPassDesc(
                    ColorTarget: atlas,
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
        }

        private void EnsureHdrpCookieAtlasCapacity(int gridDim, int tileSize)
        {
            EnsureHdrpCookieResources();
            if (_hdrpCookieAtlas.IsValid && gridDim == _hdrpCookieGridDim && tileSize == _hdrpCookieTileSize)
            {
                return;
            }

            int atlasSize = checked(gridDim * tileSize);
            bool resizeScratch = !_hdrpCookieScratchA.IsValid || tileSize != _hdrpCookieTileSize;
            GpuTextureHandle atlas = default;
            GpuTextureHandle scratchA = default;
            GpuTextureHandle scratchB = default;
            try
            {
                atlas = CreateTarget(atlasSize, HdrpCookieMipCount);
                scratchA = resizeScratch ? CreateTarget(tileSize, 1) : _hdrpCookieScratchA;
                scratchB = resizeScratch ? CreateTarget(tileSize >> 1, 1) : _hdrpCookieScratchB;
                for (int slot = 0; slot < _hdrpCookieTiles.Count; slot++)
                {
                    BlitHdrpCookie(_hdrpCookieTiles[slot], slot, atlas, scratchA, scratchB, gridDim, tileSize);
                }
            }
            catch
            {
                ReleaseTexture(atlas);
                if (resizeScratch)
                {
                    ReleaseTexture(scratchA);
                    ReleaseTexture(scratchB);
                }
                throw;
            }

            ReleaseTexture(_hdrpCookieAtlas);
            if (resizeScratch)
            {
                ReleaseTexture(_hdrpCookieScratchA);
                ReleaseTexture(_hdrpCookieScratchB);
            }
            _hdrpCookieAtlas = atlas;
            _hdrpCookieScratchA = scratchA;
            _hdrpCookieScratchB = scratchB;
            _hdrpCookieAtlasSize = atlasSize;
            _hdrpCookieGridDim = gridDim;
            _hdrpCookieTileSize = tileSize;
            _hdrpCookieAtlasVersion++;

            GpuTextureHandle CreateTarget(int size, int mipCount) => _device.CreateTexture(new PreviewTextureDesc(
                Width: size,
                Height: size,
                Format: PreviewTextureFormat.Rgba16Float,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource,
                MipLevels: mipCount,
                ArraySize: 1));
        }

        private void EnsureHdrpCookieResources()
        {
            EnsureCubemapBakeResources();
            if (_hdrpCookieResourcesInitialized)
            {
                return;
            }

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

        private void ResetHdrpCookieAtlasResources()
        {
            ReleaseTexture(_hdrpCookieAtlas);
            ReleaseTexture(_hdrpCookieScratchA);
            ReleaseTexture(_hdrpCookieScratchB);
            ReleaseBuffer(_hdrpCookieCb);
            _hdrpCookieAtlas = default;
            _hdrpCookieScratchA = default;
            _hdrpCookieScratchB = default;
            _hdrpWhite2D = default;
            ReleaseGraphicsPipeline(_hdrpCookieBlit2DPipeline);
            ReleaseGraphicsPipeline(_hdrpCookieBlitCubeOctPipeline);
            ReleaseGraphicsPipeline(_hdrpCookieDownsamplePipeline);
            _hdrpCookieBlit2DPipeline = default;
            _hdrpCookieBlitCubeOctPipeline = default;
            _hdrpCookieDownsamplePipeline = default;
            _hdrpCookieCb = default;
            _hdrpCookieResourcesInitialized = false;
            _hdrpCookieAtlasSize = 0;
            _hdrpCookieTileSize = 0;
            _hdrpCookieGridDim = 0;
            _hdrpCookieTiles.Clear();
            _hdrpCookieSlotByKey.Clear();
            _hdrpCookieNextSlot = 0;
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
            if (maybeRef is { IsValid: true } cookieRef
                && _hdrpCookieSlotByKey.Count > 0
                && _hdrpCookieAtlasSize > 0
                && _hdrpCookieGridDim > 0)
            {
                if (_hdrpCookieSlotByKey.TryGetValue(cookieRef.EffectiveUniqueId, out int slot) && slot >= 0)
                {
                    int tileSize = _hdrpCookieTileSize;
                    int gridDim = _hdrpCookieGridDim;
                    float invAtlas = 1f / _hdrpCookieAtlasSize;
                    float tileScale = tileSize * invAtlas;
                    int tileX = (slot % gridDim) * tileSize;
                    int tileY = (slot / gridDim) * tileSize;
                    scaleOffset = new Vec4(tileScale, tileScale, tileX * invAtlas, tileY * invAtlas);
                    return true;
                }
            }

            scaleOffset = default;
            return false;
        }

        internal bool TryGetLightCookieTexture(Scene3DAssetRef? maybeRef, out ShaderPreviewRenderer.GpuTexture texture) =>
            TryGetLightCookieTexture(maybeRef, requiredDimension: null, out texture);

        internal bool TryGetLightCookieTexture(
            Scene3DAssetRef? maybeRef,
            ShaderPreviewTextureDimension? requiredDimension,
            out ShaderPreviewRenderer.GpuTexture texture)
        {
            if (maybeRef is { IsValid: true } cookieRef
                && _hdrpCookieSlotByKey.TryGetValue(cookieRef.EffectiveUniqueId, out int slot)
                && slot >= 0)
            {
                var tile = _hdrpCookieTiles[slot];
                if (tile.Source.Image.IsValid && (!requiredDimension.HasValue || tile.Dimension == requiredDimension.Value))
                {
                    texture = tile.Source;
                    return true;
                }
            }

            texture = default;
            return false;
        }
    }
}
