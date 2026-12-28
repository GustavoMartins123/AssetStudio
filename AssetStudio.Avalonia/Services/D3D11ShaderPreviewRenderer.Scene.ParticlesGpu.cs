#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Scene3D;
using SkiaSharp;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        private readonly record struct ParticlePipelineKey(
            ParticleBlendMode BlendMode,
            bool IsDistortion,
            PreviewTextureFormat DepthFormat,
            bool ReversedZ,
            PreviewTextureFormat ColorFormat);

        private static readonly PreviewVertexAttribute[] ParticleVertexAttributes =
        [
            new("POSITION", 0, 0, 3, PreviewVertexAttributeFormat.Float, 0),
            new("NORMAL", 0, 12, 3, PreviewVertexAttributeFormat.Float, 0),
            new("COLOR", 0, 24, 4, PreviewVertexAttributeFormat.Float, 0),
            new("TEXCOORD", 0, 40, 2, PreviewVertexAttributeFormat.Float, 0),
            new("TEXCOORD", 1, 48, 2, PreviewVertexAttributeFormat.Float, 0),
            new("TEXCOORD", 2, 56, 4, PreviewVertexAttributeFormat.Float, 0)
        ];

        private static readonly int ParticleVertexStride = Unsafe.SizeOf<Scene3DParticleGpuVertex>();
        private static readonly Lazy<byte[]> ParticleVsBytecode = new(() => ReadEmbeddedShaderBytecode(Scene3DSceneVfxIntegrator.ParticleVertexShaderResourceName));
        private static readonly Lazy<byte[]> ParticlePsBytecode = new(() => ReadEmbeddedShaderBytecode(Scene3DSceneVfxIntegrator.ParticlePixelShaderResourceName));

        private Scene3DGpuParticleBatchSet? _gpuParticleBatches;
        private readonly Dictionary<string, SKBitmap> _particleBitmapSources = new(StringComparer.Ordinal);
        private readonly Dictionary<(string Key, bool Srgb), GpuTextureHandle> _particleUploadedTextures = new();
        private readonly HashSet<string> _particleDirtyTextureKeys = new(StringComparer.Ordinal);
        private readonly Dictionary<ParticlePipelineKey, GpuGraphicsPipelineHandle> _particlePipelines = new();

        private GpuBufferHandle _particleVertexBuffer;
        private int _particleVertexCapacityBytes;
        private GpuBufferHandle _particleIndexBuffer;
        private int _particleIndexCapacityBytes;
        private GpuBufferHandle _particleConstantBuffer;
        private GpuSamplerHandle _particleLinearClampSampler;
        private GpuSamplerHandle _particleLinearWrapSampler;
        private GpuTextureHandle _particleWhiteTexture;
        private GpuTextureHandle _particleFlatNormalTexture;
        private GpuTextureHandle _particleDepthFallbackTexture;
        private bool _particleResourcesInitialized;
        private bool _particleBuffersUploadedThisFrame;
        private int _particleUploadedVertexCount;
        private int _particleUploadedIndexCount;

        public void SetGpuParticleBatches(Scene3DGpuParticleBatchSet? batches)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _gpuParticleBatches = batches;
            _particleBuffersUploadedThisFrame = false;
        }

        public void SetGpuParticleTexture(string textureKey, SKBitmap? bitmap)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (string.IsNullOrEmpty(textureKey))
            {
                return;
            }

            if (bitmap == null)
            {
                _particleBitmapSources.Remove(textureKey);
                ReleaseParticleUploadedTextureKeys(textureKey);
                _particleDirtyTextureKeys.Remove(textureKey);
                return;
            }

            _particleBitmapSources[textureKey] = bitmap;
            _particleDirtyTextureKeys.Add(textureKey);
        }

        private void ReleaseParticleUploadedTextureKeys(string textureKey)
        {
            bool removedLinear = _particleUploadedTextures.Remove((textureKey, false), out var linearHandle);
            bool removedSrgb = _particleUploadedTextures.Remove((textureKey, true), out var srgbHandle);
            if (!removedLinear && !removedSrgb)
            {
                return;
            }

            using (_device.EnterContextScope())
            {
                if (removedLinear) ReleaseTexture(linearHandle);
                if (removedSrgb) ReleaseTexture(srgbHandle);
            }
        }

        public void ClearGpuParticleTextures()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _particleBitmapSources.Clear();
            _particleDirtyTextureKeys.Clear();
            if (_particleUploadedTextures.Count == 0)
            {
                return;
            }

            using (_device.EnterContextScope())
            {
                foreach (var handle in _particleUploadedTextures.Values)
                {
                    ReleaseTexture(handle);
                }
            }
            _particleUploadedTextures.Clear();
        }

        private Scene3DGpuParticleBatchSet? ResolveActiveGpuParticleBatches() =>
            _gpuParticleBatches ?? _sceneVfxIntegrator.ActiveGpuParticleBatches;

        private bool HasActiveGpuParticleBatches()
        {
            var set = ResolveActiveGpuParticleBatches();
            return set != null && set.Batches.Count > 0 && set.Vertices.Count > 0 && set.Indices.Count >= 3;
        }

        private bool HasActiveGpuParticleDistortionOrSoftParticles()
        {
            var set = ResolveActiveGpuParticleBatches();
            if (set == null || set.Batches.Count == 0)
            {
                return false;
            }

            for (int i = 0; i < set.Batches.Count; i++)
            {
                var b = set.Batches[i];
                if (b.HasSoftParticles || b.HasDistortion)
                {
                    return true;
                }
            }
            return false;
        }

        private void EnsureParticleCommonResources()
        {
            if (_particleResourcesInitialized)
            {
                return;
            }

            _particleConstantBuffer = _device.CreateBuffer<Scene3DParticleConstants>(
                [default],
                PreviewBufferKind.Constant,
                mutable: true);
            _device.TagBufferCategory(_particleConstantBuffer, GpuMemoryCategory.ConstantBuffers);

            _particleLinearClampSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 1));
            _particleLinearWrapSampler = _device.CreateSampler(new PreviewSamplerDesc(FilterMode: 1, WrapMode: 0));

            ReadOnlySpan<byte> whitePx = [255, 255, 255, 255];
            _particleWhiteTexture = _device.CreateTexture(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                whitePx,
                [new PreviewTextureSubresource(0, 4, 4, 4)]);
            _device.TagTextureCategory(_particleWhiteTexture, GpuMemoryCategory.Textures);

            ReadOnlySpan<byte> flatNormalPx = [128, 128, 255, 255];
            _particleFlatNormalTexture = _device.CreateTexture(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
                flatNormalPx,
                [new PreviewTextureSubresource(0, 4, 4, 4)]);
            _device.TagTextureCategory(_particleFlatNormalTexture, GpuMemoryCategory.Textures);

            Span<byte> depthFallbackPx = stackalloc byte[4];
            BitConverter.TryWriteBytes(depthFallbackPx, 1f);
            _particleDepthFallbackTexture = _device.CreateTexture(
                new PreviewTextureDesc(1, 1, PreviewTextureFormat.R32Float, PreviewTextureUsage.ShaderResource),
                depthFallbackPx,
                [new PreviewTextureSubresource(0, 4, 4, 4)]);
            _device.TagTextureCategory(_particleDepthFallbackTexture, GpuMemoryCategory.Textures);

            _particleResourcesInitialized = true;
        }

        private void PrepareGpuParticleFrameBuffers()
        {
            _particleBuffersUploadedThisFrame = false;
            var batchSet = ResolveActiveGpuParticleBatches();
            if (batchSet == null || batchSet.Batches.Count == 0 || batchSet.Vertices.Count == 0 || batchSet.Indices.Count < 3)
            {
                _particleUploadedVertexCount = 0;
                _particleUploadedIndexCount = 0;
                return;
            }

            EnsureParticleCommonResources();

            var vertSpan = CollectionsMarshal.AsSpan(batchSet.Vertices);
            var idxSpan = CollectionsMarshal.AsSpan(batchSet.Indices);
            int reqVertBytes = checked(vertSpan.Length * ParticleVertexStride);
            int reqIdxBytes = checked(idxSpan.Length * sizeof(int));

            if (!_particleVertexBuffer.IsValid || reqVertBytes > _particleVertexCapacityBytes)
            {
                ReleaseBuffer(_particleVertexBuffer);
                int newCap = Math.Max(reqVertBytes, Math.Max(_particleVertexCapacityBytes * 2, ParticleVertexStride * 1024));
                byte[] initial = new byte[newCap];
                MemoryMarshal.AsBytes(vertSpan).CopyTo(initial);
                _particleVertexBuffer = _device.CreateBuffer(initial, PreviewBufferKind.Vertex, mutable: true);
                _device.TagBufferCategory(_particleVertexBuffer, GpuMemoryCategory.VertexBuffers);
                _particleVertexCapacityBytes = newCap;
            }
            else
            {
                _device.UpdateBuffer(_particleVertexBuffer, MemoryMarshal.AsBytes(vertSpan));
            }

            if (!_particleIndexBuffer.IsValid || reqIdxBytes > _particleIndexCapacityBytes)
            {
                ReleaseBuffer(_particleIndexBuffer);
                int newCap = Math.Max(reqIdxBytes, Math.Max(_particleIndexCapacityBytes * 2, sizeof(int) * 1536));
                byte[] initial = new byte[newCap];
                MemoryMarshal.AsBytes(idxSpan).CopyTo(initial);
                _particleIndexBuffer = _device.CreateBuffer(initial, PreviewBufferKind.Index, mutable: true);
                _device.TagBufferCategory(_particleIndexBuffer, GpuMemoryCategory.IndexBuffers);
                _particleIndexCapacityBytes = newCap;
            }
            else
            {
                _device.UpdateBuffer(_particleIndexBuffer, MemoryMarshal.AsBytes(idxSpan));
            }

            if (_particleDirtyTextureKeys.Count > 0)
            {
                foreach (var dirtyKey in _particleDirtyTextureKeys)
                {
                    if (_particleUploadedTextures.Remove((dirtyKey, false), out var staleLinear))
                    {
                        ReleaseTexture(staleLinear);
                    }
                    if (_particleUploadedTextures.Remove((dirtyKey, true), out var staleSrgb))
                    {
                        ReleaseTexture(staleSrgb);
                    }
                }
                _particleDirtyTextureKeys.Clear();
            }

            _particleUploadedVertexCount = vertSpan.Length;
            _particleUploadedIndexCount = idxSpan.Length;
            _particleBuffersUploadedThisFrame = true;
        }

        private GpuTextureHandle ResolveParticleTexture(string? key, bool isNormalMap, bool srgb)
        {
            bool effectiveSrgb = srgb && !isNormalMap;
            if (!string.IsNullOrEmpty(key))
            {
                var cacheKey = (key, effectiveSrgb);
                if (_particleUploadedTextures.TryGetValue(cacheKey, out var uploaded) && uploaded.IsValid)
                {
                    return uploaded;
                }
                if (_particleBitmapSources.TryGetValue(key, out var bmp) && bmp != null)
                {
                    var created = UploadParticleSkBitmap(bmp, effectiveSrgb);
                    _particleUploadedTextures[cacheKey] = created;
                    return created;
                }
            }

            return isNormalMap ? _particleFlatNormalTexture : _particleWhiteTexture;
        }

        private GpuTextureHandle UploadParticleSkBitmap(SKBitmap bitmap, bool srgb)
        {
            byte[] rgba = ConvertSkBitmapToRgba8(bitmap, out int width, out int height);
            int rowPitch = checked(width * 4);
            var tex = _device.CreateTexture(
                new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource, Srgb: srgb),
                rgba,
                [new PreviewTextureSubresource(0, rgba.Length, rowPitch, rgba.Length)]);
            _device.TagTextureCategory(tex, GpuMemoryCategory.Textures);
            return tex;
        }

        private GpuGraphicsPipelineHandle GetOrCreateParticlePipeline(ParticlePipelineKey key)
        {
            if (_particlePipelines.TryGetValue(key, out var cached))
            {
                return cached;
            }

            var (srcBlend, dstBlend, srcAlpha, dstAlpha) = ResolveParticleBlendFactors(key.BlendMode, key.IsDistortion);
            var state = new ShaderPreviewState
            {
                Cull = ShaderPreviewCull.Off,
                ZTest = key.ReversedZ ? ShaderPreviewDepth.GEqual : ShaderPreviewDepth.LEqual,
                ZWrite = false,
                ZClip = true,
                Blend = true,
                Source = srcBlend,
                Destination = dstBlend,
                SourceAlpha = srcAlpha,
                DestinationAlpha = dstAlpha,
                Operation = ShaderPreviewBlendOp.Add,
                AlphaOperation = ShaderPreviewBlendOp.Add,
                ColorMask = 15
            };

            var pipeline = _device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(
                Vertex: SceneRendererBuiltinShaders.CreateStage(ParticleVsBytecode.Value),
                Fragment: SceneRendererBuiltinShaders.CreateStage(ParticlePsBytecode.Value),
                State: state,
                VertexAttributes: ParticleVertexAttributes,
                VertexStride: ParticleVertexStride,
                DepthOnly: false,
                ColorTargetCount: 1,
                ColorTargetFormats: [key.ColorFormat],
                FrontCounterClockwise: true));
            _particlePipelines[key] = pipeline;
            return pipeline;
        }

        private static (ShaderPreviewBlend Src, ShaderPreviewBlend Dst, ShaderPreviewBlend SrcAlpha, ShaderPreviewBlend DstAlpha)
            ResolveParticleBlendFactors(ParticleBlendMode mode, bool isDistortion)
        {
            if (isDistortion)
            {
                return (
                    ShaderPreviewBlend.SrcAlpha,
                    ShaderPreviewBlend.OneMinusSrcAlpha,
                    ShaderPreviewBlend.One,
                    ShaderPreviewBlend.OneMinusSrcAlpha);
            }

            return mode switch
            {
                ParticleBlendMode.Additive => (
                    ShaderPreviewBlend.SrcAlpha,
                    ShaderPreviewBlend.One,
                    ShaderPreviewBlend.One,
                    ShaderPreviewBlend.One),
                ParticleBlendMode.Multiply => (
                    ShaderPreviewBlend.DstColor,
                    ShaderPreviewBlend.Zero,
                    ShaderPreviewBlend.DstAlpha,
                    ShaderPreviewBlend.Zero),
                ParticleBlendMode.PremultipliedAlpha => (
                    ShaderPreviewBlend.One,
                    ShaderPreviewBlend.OneMinusSrcAlpha,
                    ShaderPreviewBlend.One,
                    ShaderPreviewBlend.OneMinusSrcAlpha),
                _ => (
                    ShaderPreviewBlend.SrcAlpha,
                    ShaderPreviewBlend.OneMinusSrcAlpha,
                    ShaderPreviewBlend.One,
                    ShaderPreviewBlend.OneMinusSrcAlpha)
            };
        }

        private void DrawGpuParticleBatch(
            Scene3DGpuParticleBatch batch,
            GpuTextureHandle colorTarget,
            PreviewTextureFormat colorFormat,
            SceneFrameContext frameCtx,
            int vpX,
            int vpY,
            int vpW,
            int vpH)
        {
            if (!_particleBuffersUploadedThisFrame
                || batch.IndexCount < 3
                || batch.StartIndex < 0
                || batch.StartIndex + batch.IndexCount > _particleUploadedIndexCount
                || _particleUploadedVertexCount == 0
                || !_particleVertexBuffer.IsValid
                || !_particleIndexBuffer.IsValid
                || !colorTarget.IsValid
                || !_depthTexture.IsValid)
            {
                return;
            }

            bool reversedZ = IsReversedZProjection(in frameCtx.RenderProjection);
            var effectiveBlend = batch.BlendMode == ParticleBlendMode.Auto ? ParticleBlendMode.AlphaBlend : batch.BlendMode;

            bool depthCopyValid = _depthCopy.Image.IsValid && _depthCopy.Image != _depthTexture;
            bool colorCopyValid = _opaqueCopy.Image.IsValid && _opaqueCopy.Image != colorTarget;
            bool enableSoft = batch.HasSoftParticles && depthCopyValid;
            bool enableDistortion = batch.HasDistortion && colorCopyValid;

            var fogEnv = frameCtx.SceneLighting?.Environment;
            float fogDensity = 0f;
            if (frameCtx.ActiveFogMode != 0 && fogEnv is { FogEnabled: true })
            {
                if (frameCtx.ActiveFogMode is 2 or 3 && float.IsFinite(fogEnv.FogDensity) && fogEnv.FogDensity > 0f)
                {
                    fogDensity = fogEnv.FogDensity;
                }
                else if (frameCtx.ActiveFogMode == 1
                    && float.IsFinite(fogEnv.LinearFogStart)
                    && float.IsFinite(fogEnv.LinearFogEnd)
                    && fogEnv.LinearFogEnd > fogEnv.LinearFogStart)
                {
                    fogDensity = 2f / MathF.Max(1e-3f, fogEnv.LinearFogEnd - fogEnv.LinearFogStart);
                }
            }
            var fogColor = new NumericsVector3(frameCtx.FogColorLinear.X, frameCtx.FogColorLinear.Y, frameCtx.FogColorLinear.Z);

            var constants = Scene3DGpuParticleBatchBuilder.BuildConstants(
                in frameCtx.View,
                in frameCtx.RenderProjection,
                frameCtx.Eye,
                frameCtx.Near,
                frameCtx.Far,
                Math.Max(1, vpW),
                Math.Max(1, vpH),
                reversedZ,
                enableSoft,
                enableDistortion,
                batch.DistortionStrength,
                batch.DistortionBlend,
                batch.BumpScale,
                batch.IsLit,
                frameCtx.MainLightDirLH,
                frameCtx.MainLightColorLinear,
                frameCtx.AmbientSkyLinear,
                frameCtx.AmbientGroundLinear,
                effectiveBlend,
                fogColor,
                fogDensity);

            _device.UpdateBuffer(_particleConstantBuffer, MemoryMarshal.CreateReadOnlySpan(in constants, 1));

            var pipe = GetOrCreateParticlePipeline(new ParticlePipelineKey(
                effectiveBlend,
                enableDistortion,
                PreviewTextureFormat.Depth32Float,
                reversedZ,
                colorFormat));

            bool useSrgbColor = colorFormat == PreviewTextureFormat.Rgba16Float;
            var mainTex = ResolveParticleTexture(batch.TextureKey, isNormalMap: false, srgb: useSrgbColor);
            var bumpTex = ResolveParticleTexture(batch.BumpTextureKey, isNormalMap: true, srgb: false);
            var depthSrv = depthCopyValid ? _depthCopy.Image : _particleDepthFallbackTexture;
            var colorSrv = colorCopyValid ? _opaqueCopy.Image : _particleWhiteTexture;

            _device.SetRenderPass(new PreviewRenderPassDesc(
                ColorTarget: colorTarget,
                DepthTarget: _depthTexture,
                Pipeline: pipe,
                ViewportX: vpX,
                ViewportY: vpY,
                ViewportWidth: vpW,
                ViewportHeight: vpH));
            _device.SetGeometry(_particleVertexBuffer, _particleIndexBuffer, ParticleVertexStride, PreviewPrimitiveTopology.TriangleList);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Vertex, 0, _particleConstantBuffer);
            _device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, _particleConstantBuffer);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, mainTex);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 1, depthSrv);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 2, colorSrv);
            _device.SetTexture(ShaderPreviewProgramKind.Pixel, 3, bumpTex);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, _particleLinearClampSampler);
            _device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, _particleLinearWrapSampler);
            _device.DrawIndexed(batch.IndexCount, batch.StartIndex);
            LastFrameDrawCallCount++;
        }

        private void CollectParticleProtectedTextureIds(HashSet<int> ids)
        {
            AddTextureId(ids, _particleWhiteTexture);
            AddTextureId(ids, _particleFlatNormalTexture);
            AddTextureId(ids, _particleDepthFallbackTexture);
            foreach (var tex in _particleUploadedTextures.Values)
            {
                AddTextureId(ids, tex);
            }
        }

        private void ResetParticleGpuResources(bool releasePipelines)
        {
            foreach (var tex in _particleUploadedTextures.Values)
            {
                ReleaseTexture(tex);
            }
            _particleUploadedTextures.Clear();
            _particleBitmapSources.Clear();
            _particleDirtyTextureKeys.Clear();
            _gpuParticleBatches = null;
            _sceneVfxIntegrator.SetGpuParticleBatches(null);
            _particleBuffersUploadedThisFrame = false;
            _particleUploadedVertexCount = 0;
            _particleUploadedIndexCount = 0;

            if (!releasePipelines)
            {
                return;
            }

            foreach (var pipe in _particlePipelines.Values)
            {
                ReleaseGraphicsPipeline(pipe);
            }
            _particlePipelines.Clear();
            ReleaseBuffer(_particleVertexBuffer);
            ReleaseBuffer(_particleIndexBuffer);
            ReleaseBuffer(_particleConstantBuffer);
            ReleaseSampler(_particleLinearClampSampler);
            ReleaseSampler(_particleLinearWrapSampler);
            ReleaseTexture(_particleWhiteTexture);
            ReleaseTexture(_particleFlatNormalTexture);
            ReleaseTexture(_particleDepthFallbackTexture);
            _particleVertexBuffer = default;
            _particleVertexCapacityBytes = 0;
            _particleIndexBuffer = default;
            _particleIndexCapacityBytes = 0;
            _particleConstantBuffer = default;
            _particleLinearClampSampler = default;
            _particleLinearWrapSampler = default;
            _particleWhiteTexture = default;
            _particleFlatNormalTexture = default;
            _particleDepthFallbackTexture = default;
            _particleResourcesInitialized = false;
            _particleBitmapSources.Clear();
            _particleDirtyTextureKeys.Clear();
        }

        private static byte[] ReadEmbeddedShaderBytecode(string resourceName)
        {
            using var stream = typeof(SceneRenderer).Assembly.GetManifestResourceStream(resourceName)
                ?? throw new InvalidOperationException($"Missing embedded shader resource '{resourceName}'.");
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            return ms.ToArray();
        }

        private static byte[] ConvertSkBitmapToRgba8(SKBitmap bitmap, out int width, out int height)
        {
            width = Math.Max(1, bitmap.Width);
            height = Math.Max(1, bitmap.Height);
            int pixelCount = checked(width * height);
            byte[] rgba = new byte[checked(pixelCount * 4)];

            if (bitmap.ColorType == SKColorType.Rgba8888)
            {
                var src = bitmap.GetPixelSpan();
                int rowBytes = bitmap.RowBytes;
                int copyRow = width * 4;
                if (rowBytes == copyRow && src.Length >= rgba.Length)
                {
                    src.Slice(0, rgba.Length).CopyTo(rgba);
                }
                else
                {
                    for (int y = 0; y < height; y++)
                    {
                        src.Slice(y * rowBytes, copyRow).CopyTo(rgba.AsSpan(y * copyRow, copyRow));
                    }
                }
                if (bitmap.AlphaType == SKAlphaType.Premul)
                {
                    UnpremultiplyRgba(rgba);
                }
                return rgba;
            }

            if (bitmap.ColorType == SKColorType.Bgra8888)
            {
                var src = bitmap.GetPixelSpan();
                int rowBytes = bitmap.RowBytes;
                for (int y = 0; y < height; y++)
                {
                    int srcRow = y * rowBytes;
                    int dstRow = y * width * 4;
                    for (int x = 0; x < width; x++)
                    {
                        int si = srcRow + x * 4;
                        int di = dstRow + x * 4;
                        rgba[di] = src[si + 2];
                        rgba[di + 1] = src[si + 1];
                        rgba[di + 2] = src[si];
                        rgba[di + 3] = src[si + 3];
                    }
                }
                if (bitmap.AlphaType == SKAlphaType.Premul)
                {
                    UnpremultiplyRgba(rgba);
                }
                return rgba;
            }

            if (bitmap.ColorType == SKColorType.Alpha8)
            {
                var src = bitmap.GetPixelSpan();
                int rowBytes = bitmap.RowBytes;
                for (int y = 0; y < height; y++)
                {
                    int srcRow = y * rowBytes;
                    int dstRow = y * width * 4;
                    for (int x = 0; x < width; x++)
                    {
                        byte a = src[srcRow + x];
                        int di = dstRow + x * 4;
                        rgba[di] = a;
                        rgba[di + 1] = a;
                        rgba[di + 2] = a;
                        rgba[di + 3] = a;
                    }
                }
                return rgba;
            }

            using var converted = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, bitmap.AlphaType == SKAlphaType.Opaque ? SKAlphaType.Opaque : SKAlphaType.Unpremul));
            if (bitmap.CopyTo(converted, SKColorType.Rgba8888))
            {
                var src = converted.GetPixelSpan();
                int copyRow = width * 4;
                int rowBytes = converted.RowBytes;
                for (int y = 0; y < height; y++)
                {
                    src.Slice(y * rowBytes, copyRow).CopyTo(rgba.AsSpan(y * copyRow, copyRow));
                }
                if (converted.AlphaType == SKAlphaType.Premul)
                {
                    UnpremultiplyRgba(rgba);
                }
                return rgba;
            }

            for (int i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = 255;
                rgba[i + 1] = 255;
                rgba[i + 2] = 255;
                rgba[i + 3] = 255;
            }
            return rgba;
        }

        private static void UnpremultiplyRgba(byte[] rgba)
        {
            for (int i = 0; i < rgba.Length; i += 4)
            {
                byte a = rgba[i + 3];
                if (a is > 0 and < 255)
                {
                    int half = a >> 1;
                    rgba[i] = (byte)Math.Min(255, (rgba[i] * 255 + half) / a);
                    rgba[i + 1] = (byte)Math.Min(255, (rgba[i + 1] * 255 + half) / a);
                    rgba[i + 2] = (byte)Math.Min(255, (rgba[i + 2] * 255 + half) / a);
                }
            }
        }
    }
}
