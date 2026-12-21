#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class D3D11ShaderPreviewRenderer
{
    internal sealed partial class SceneRenderer
    {
        internal readonly record struct SharedTextureKey(
            string? AssetCacheKey,
            int Width,
            int Height,
            int MipCount,
            PreviewTextureFormat Format,
            int BytesPerBlock,
            bool BlockCompressed,
            int Filter,
            int Wrap,
            int WrapV,
            int WrapW,
            int Anisotropy,
            int MipBiasBits,
            int ArraySize,
            bool Comparison,
            int VolumeDepth,
            ShaderPreviewTextureDimension Dimension,
            bool Srgb,
            bool GenerateMips,
            int PixelByteLength,
            ulong ContentHash0,
            ulong ContentHash1,
            ulong ContentHash2,
            ulong ContentHash3)
        {
            public static SharedTextureKey Create(ShaderPreviewTexture texture, bool generateMips = false)
            {
                string? assetCacheKey = string.IsNullOrEmpty(texture.AssetCacheKey) ? null : texture.AssetCacheKey;
                ulong h0 = 0, h1 = 0, h2 = 0, h3 = 0;
                if (assetCacheKey == null)
                {
                    Span<byte> digest = stackalloc byte[32];
                    SHA256.TryHashData(texture.Pixels, digest, out _);
                    h0 = BinaryPrimitives.ReadUInt64LittleEndian(digest[0..8]);
                    h1 = BinaryPrimitives.ReadUInt64LittleEndian(digest[8..16]);
                    h2 = BinaryPrimitives.ReadUInt64LittleEndian(digest[16..24]);
                    h3 = BinaryPrimitives.ReadUInt64LittleEndian(digest[24..32]);
                }

                return new SharedTextureKey(
                    AssetCacheKey: assetCacheKey,
                    Width: texture.Width,
                    Height: texture.Height,
                    MipCount: texture.MipCount,
                    Format: texture.Format,
                    BytesPerBlock: texture.BytesPerBlock,
                    BlockCompressed: texture.BlockCompressed,
                    Filter: texture.Filter,
                    Wrap: texture.Wrap,
                    WrapV: texture.EffectiveWrapV,
                    WrapW: texture.EffectiveWrapW,
                    Anisotropy: texture.Anisotropy,
                    MipBiasBits: BitConverter.SingleToInt32Bits(texture.MipBias),
                    ArraySize: texture.ArraySize,
                    Comparison: texture.Comparison,
                    VolumeDepth: texture.VolumeDepth,
                    Dimension: texture.Dimension,
                    Srgb: texture.Srgb,
                    GenerateMips: generateMips,
                    PixelByteLength: texture.EffectivePixelByteLength,
                    ContentHash0: h0,
                    ContentHash1: h1,
                    ContentHash2: h2,
                    ContentHash3: h3);
            }
        }

        public ShaderPreviewTexture? TryGetUploadedTextureStub(
            string assetCacheKey,
            bool srgb,
            ShaderPreviewTextureDimension? dimension)
        {
            if (_disposed || string.IsNullOrEmpty(assetCacheKey))
            {
                return null;
            }

            if (dimension.HasValue)
            {
                if (_residentTextureStubs.TryGetValue((assetCacheKey, srgb, dimension.Value), out var stub) && !_disposed)
                {
                    return stub;
                }
                return null;
            }

            for (int i = 0; i < ResidentStubProbeDimensions.Length; i++)
            {
                if (_residentTextureStubs.TryGetValue((assetCacheKey, srgb, ResidentStubProbeDimensions[i]), out var stub) && !_disposed)
                {
                    return stub;
                }
            }

            return null;
        }

        private static ShaderPreviewScene StripUploadedTexturePixels(ShaderPreviewScene scene)
        {
            if (scene.Textures.Count == 0)
            {
                return scene;
            }

            bool anyPixels = false;
            foreach (var tex in scene.Textures.Values)
            {
                if (tex.Pixels.Length > 0)
                {
                    anyPixels = true;
                    break;
                }
            }
            if (!anyPixels)
            {
                return scene;
            }

            var stripped = new Dictionary<string, ShaderPreviewTexture>(scene.Textures.Count, StringComparer.Ordinal);
            foreach (var (name, tex) in scene.Textures)
            {
                stripped[name] = tex.Pixels.Length > 0 ? tex.ToGpuResidentStub() : tex;
            }
            return scene with { Textures = stripped };
        }

        private Dictionary<SharedTextureKey, (ShaderPreviewRenderer.GpuTexture Array, int Layer)>? _terrainLayers;

        private ShaderPreviewDraw PrepareTerrainLayerTextures(OpenGlPreviewDevice gl, ShaderPreviewScene scene,
            ShaderPreviewDraw draw, HashSet<string> grabTextures, Dictionary<string, ShaderPreviewRenderer.GpuTexture> materialTextures)
        {
            if (!gl.ContextCapabilities.SupportsGl43 || !draw.Pass.Fragment.Bytecode.AsSpan().StartsWith("DXBC"u8))
                return HdrpTerrainLit.ShareLayerTextures(draw, scene.Textures);

            var candidates = HdrpTerrainLit.GetArrayCandidates(draw, scene, grabTextures);
            var groups = candidates
                .Where(map => !materialTextures.ContainsKey(map.Name) && gl.CanUploadLayerArray(map.Texture))
                .Select(map => (Map: map, Key: SharedTextureKey.Create(map.Texture)))
                .GroupBy(entry => (entry.Map.Family, entry.Map.Sampler, Layout: entry.Key with { AssetCacheKey = null }));
            Dictionary<int, (int Source, int Layer)>? slots = null;
            foreach (var group in groups)
            {
                var pending = group.Where(entry => entry.Map.Texture.Pixels.Length > 0
                        && !_sharedTextures.ContainsKey(entry.Key) && _terrainLayers?.ContainsKey(entry.Key) != true)
                    .DistinctBy(entry => entry.Key).ToArray();
                if (pending.Length > 1)
                {
                    var layers = pending.Select(entry => entry.Map.Texture).ToArray();
                    var array = CreateTerrainTexture(gl, layers[0], gl.UploadLayerArray(layers));
                    _terrainLayers ??= new();
                    for (int i = 0; i < layers.Length; i++)
                    {
                        var texture = layers[i];
                        _terrainLayers.Add(pending[i].Key, (array, i));
                        _residentTextureStubs.TryAdd((texture.AssetCacheKey!, texture.Srgb, texture.Dimension),
                            texture.ToGpuResidentStub());
                    }
                }

                if (_terrainLayers == null) continue;
                var sources = new Dictionary<GpuTextureHandle, int>();
                foreach (var (map, key) in group)
                {
                    if (!_terrainLayers.TryGetValue(key, out var layer)) continue;
                    sources.TryAdd(layer.Array.Image, map.Slot);
                    (slots ??= []).Add(map.Slot, (sources[layer.Array.Image], layer.Layer));
                    materialTextures[map.Name] = layer.Array;
                }
            }
            return HdrpTerrainLit.ShareLayerTextures(draw, scene.Textures, slots);
        }

        private static ShaderPreviewRenderer.GpuTexture CreateTerrainTexture(OpenGlPreviewDevice gl,
            ShaderPreviewTexture texture, GpuTextureHandle image)
        {
            try
            {
                return new(image, gl.CreateSampler(new PreviewSamplerDesc(texture.Filter, texture.Wrap,
                    texture.Anisotropy, texture.MipBias, WrapV: texture.WrapV, WrapW: texture.WrapW)));
            }
            catch
            {
                gl.DestroyTexture(image);
                throw;
            }
        }

        private ShaderPreviewRenderer.GpuTexture GetOrUploadSharedTexture(
            ShaderPreviewTexture texture,
            string name,
            bool generateMips = false,
            bool retainReferenceCache = true)
        {
            bool effectiveGenMips = generateMips
                && texture.Dimension == ShaderPreviewTextureDimension.Texture2D
                && texture.MipCount == 1
                && !texture.BlockCompressed
                && texture.Width > 1
                && texture.Height > 1;
            UploadedTextureRefEntry? refEntry = null;
            if (retainReferenceCache && _texturesByReference.TryGetValue(texture, out refEntry))
            {
                if (effectiveGenMips && refEntry.HasGenerateMips)
                {
                    return refEntry.GenerateMips;
                }
                if (!effectiveGenMips && refEntry.HasDirect)
                {
                    return refEntry.Direct;
                }
            }

            var key = SharedTextureKey.Create(texture, effectiveGenMips);
            if (!_sharedTextures.TryGetValue(key, out var gpu))
            {
                if (_terrainLayers != null && _terrainLayers.TryGetValue(key, out var layer))
                {
                    var gl = (OpenGlPreviewDevice)_device;
                    gpu = CreateTerrainTexture(gl, texture, gl.CreateLayerView(layer.Array.Image, layer.Layer));
                }
                else if (texture.IsGpuResidentStub)
                {
                    throw new InvalidOperationException(
                        $"GPU-resident texture stub '{texture.AssetCacheKey}' ('{name}') was not found in the active renderer's shared texture cache.");
                }
                else
                {
                    gpu = ShaderPreviewRenderer.UploadTexture(_device, texture, name, mutable: false, generateMips: effectiveGenMips);
                }
                _sharedTextures.Add(key, gpu);
            }

            if (!generateMips
                && !effectiveGenMips
                && retainReferenceCache
                && !string.IsNullOrEmpty(texture.AssetCacheKey)
                && !_disposed)
            {
                var stubKey = (texture.AssetCacheKey, texture.Srgb, texture.Dimension);
                if (!_residentTextureStubs.ContainsKey(stubKey))
                {
                    _residentTextureStubs.TryAdd(stubKey, texture.ToGpuResidentStub());
                }
            }

            if (retainReferenceCache)
            {
                refEntry ??= _texturesByReference.GetOrCreateValue(texture);
                if (effectiveGenMips)
                {
                    refEntry.GenerateMips = gpu;
                    refEntry.HasGenerateMips = true;
                }
                else
                {
                    refEntry.Direct = gpu;
                    refEntry.HasDirect = true;
                }
            }
            return gpu;
        }

        private GpuBufferHandle GetOrCreateNamedStructuredBuffer(string name, ShaderPreviewStructuredBufferData data, int declaredStride)
        {
            int stride = declaredStride > 0 ? declaredStride : Math.Max(4, data.Stride);
            string key = $"{name}@{stride}";
            if (!_namedStructuredBuffers.TryGetValue(key, out var handle))
            {
                byte[] payload = data.Data;
                if (payload.Length == 0 || payload.Length % stride != 0)
                {
                    int alignedBytes = Math.Max(stride, ((payload.Length + stride - 1) / stride) * stride);
                    var padded = new byte[alignedBytes];
                    payload.AsSpan(0, Math.Min(payload.Length, alignedBytes)).CopyTo(padded);
                    payload = padded;
                }
                handle = _device.CreateBuffer(payload, PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: stride);
                _namedStructuredBuffers.Add(key, handle);
            }
            return handle;
        }

        private GpuBufferHandle GetOrCreateDefaultStructuredBuffer(int stride)
        {
            int normalizedStride = Math.Max(4, (stride + 3) & ~3);
            if (!_defaultStructuredBuffers.TryGetValue(normalizedStride, out var handle))
            {
                handle = _device.CreateBuffer(new byte[checked(64 * normalizedStride)], PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: normalizedStride);
                _defaultStructuredBuffers.Add(normalizedStride, handle);
            }
            return handle;
        }
    }
}
