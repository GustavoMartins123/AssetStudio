#nullable enable
using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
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
                gl.TagTextureCategory(image, GpuMemoryCategory.Textures);
                return new(image, gl.CreateSampler(new PreviewSamplerDesc(texture.Filter, texture.Wrap,
                    texture.Anisotropy, texture.MipBias, WrapV: texture.WrapV, WrapW: texture.WrapW)));
            }
            catch
            {
                gl.DestroyTexture(image);
                throw;
            }
        }

        private sealed class RefKeyEntry
        {
            public bool HasDirect;
            public SharedTextureKey DirectKey;
            public bool HasGenerateMips;
            public SharedTextureKey GenerateMipsKey;
        }

        private sealed class TextureResidencyRecord
        {
            public required SharedTextureKey Key { get; init; }
            public required string ResidencyKey { get; init; }
            public required long EstimatedBytes { get; init; }
            public required bool ProtectedInternal { get; set; }
            public bool PinnedBySceneRef { get; set; }
            public WeakReference<ShaderPreviewTexture>? PrimarySourceRef { get; set; }
            public List<WeakReference<ShaderPreviewTexture>>? ExtraSourceRefs { get; set; }
            public GpuResidencySignals Signals { get; set; }

            public void TrackSourceRef(ShaderPreviewTexture texture)
            {
                if (PrimarySourceRef == null)
                {
                    PrimarySourceRef = new WeakReference<ShaderPreviewTexture>(texture);
                    return;
                }
                if (PrimarySourceRef.TryGetTarget(out var primary) && ReferenceEquals(primary, texture))
                {
                    return;
                }
                if (!PrimarySourceRef.TryGetTarget(out _))
                {
                    PrimarySourceRef.SetTarget(texture);
                    return;
                }

                if (ExtraSourceRefs != null)
                {
                    for (int i = ExtraSourceRefs.Count - 1; i >= 0; i--)
                    {
                        if (!ExtraSourceRefs[i].TryGetTarget(out var existing))
                        {
                            ExtraSourceRefs.RemoveAt(i);
                            continue;
                        }
                        if (ReferenceEquals(existing, texture))
                        {
                            return;
                        }
                    }
                }
                else
                {
                    ExtraSourceRefs = new List<WeakReference<ShaderPreviewTexture>>(2);
                }

                ExtraSourceRefs.Add(new WeakReference<ShaderPreviewTexture>(texture));
            }
        }

        private readonly ConditionalWeakTable<ShaderPreviewTexture, RefKeyEntry> _textureRefKeys = new();
        private readonly Dictionary<SharedTextureKey, TextureResidencyRecord> _textureResidencyRecords = new();
        private readonly HashSet<int> _activeTextureIdsScratch = new();

        private static void AddTextureId(HashSet<int> ids, GpuTextureHandle handle)
        {
            if (handle.IsValid)
            {
                ids.Add(handle.Id);
            }
        }

        private static void CollectCompiledStageTextureIds(CompiledStage? stage, HashSet<int> ids)
        {
            if (stage == null)
            {
                return;
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                AddTextureId(ids, textures[i].StaticTexture.Image);
            }
        }

        private static void CollectCompiledPassTextureIds(CompiledPass? pass, HashSet<int> ids, bool includeInstanced = true)
        {
            if (pass == null)
            {
                return;
            }

            CollectCompiledStageTextureIds(pass.Vertex, ids);
            CollectCompiledStageTextureIds(pass.Fragment, ids);
            CollectCompiledStageTextureIds(pass.Geometry, ids);
            CollectCompiledStageTextureIds(pass.Hull, ids);
            CollectCompiledStageTextureIds(pass.Domain, ids);
            if (includeInstanced && pass.InstancedPass != null && !ReferenceEquals(pass.InstancedPass, pass))
            {
                CollectCompiledPassTextureIds(pass.InstancedPass, ids, includeInstanced: false);
            }
        }

        private void CollectActiveReferencedTextureIds(HashSet<int> ids)
        {
            ids.Clear();

            for (int s = 0; s < _materialSlotHighWater; s++)
            {
                if (_denseMaterials[s] is not { } mat)
                {
                    continue;
                }

                AddTextureId(ids, mat.AlphaTestShadowBaseMap.Image);
                for (int p = 0; p < mat.Passes.Length; p++)
                {
                    CollectCompiledPassTextureIds(mat.Passes[p], ids);
                }
                CollectCompiledPassTextureIds(mat.ShadowCasterPass, ids);
                CollectCompiledPassTextureIds(mat.ForwardAddPass, ids);
            }

            for (int s = 0; s < _fallbackSlotHighWater; s++)
            {
                if (_denseFallbackMaterials[s] is not { } fb)
                {
                    continue;
                }

                AddTextureId(ids, fb.BaseMap.Image);
                AddTextureId(ids, fb.NormalMap.Image);
                AddTextureId(ids, fb.MaskMap.Image);
                AddTextureId(ids, fb.EmissionMap.Image);
                if (fb.HdrpLit is { } hdrpLit)
                {
                    for (int t = 0; t < hdrpLit.Textures.Length; t++)
                    {
                        AddTextureId(ids, hdrpLit.Textures[t]);
                    }
                }
            }

            foreach (var tex in _fallbackSceneTextures.Values)
            {
                AddTextureId(ids, tex.Image);
            }

            if (_skyboxMaterial != null)
            {
                for (int p = 0; p < _skyboxMaterial.Passes.Length; p++)
                {
                    CollectCompiledPassTextureIds(_skyboxMaterial.Passes[p], ids);
                }
            }

            foreach (var lm in _lightmaps.Values)
            {
                AddTextureId(ids, lm.Color.Image);
                AddTextureId(ids, lm.Dir.Image);
                AddTextureId(ids, lm.ShadowMask.Image);
            }

            for (int i = 0; i < _reflectionProbes.Count; i++)
            {
                var probe = _reflectionProbes[i];
                AddTextureId(ids, probe.Cubemap.Image);
                AddTextureId(ids, probe.HdrpProjection);
            }

            if (_customEnvReflection is { } customEnv)
            {
                AddTextureId(ids, customEnv.Cubemap.Image);
            }

            foreach (var skyTex in _hdrpSkyCubemaps.Values)
            {
                AddTextureId(ids, skyTex.Image);
            }

            AddTextureId(ids, _defaultEnvSpecCube.Image);
            AddTextureId(ids, _hdrpFgdLutImage);
            AddTextureId(ids, _hdrpLtcLutImage);
            AddTextureId(ids, _hdrpWhite2D);
            AddTextureId(ids, _hdrpBlack2D);
            AddTextureId(ids, _hdrpBlack2DArray);
            AddTextureId(ids, _hdrpBlackCube);
            AddTextureId(ids, _hdrpBlackCubeArray);
            AddTextureId(ids, _fallbackWhiteTex.Image);
            AddTextureId(ids, _fallbackNormalTex.Image);
            AddTextureId(ids, _fallbackDirLightmapTex.Image);
            AddTextureId(ids, _shadowFallbackWhiteTex.Image);
        }

        private void SyncActiveTexturePins(GpuResidencyManager manager)
        {
            CollectActiveReferencedTextureIds(_activeTextureIdsScratch);
            foreach (var record in _textureResidencyRecords.Values)
            {
                if (record.ProtectedInternal)
                {
                    continue;
                }

                bool isActive = _sharedTextures.TryGetValue(record.Key, out var gpu)
                    && _activeTextureIdsScratch.Contains(gpu.Image.Id);
                if (isActive && !record.PinnedBySceneRef)
                {
                    manager.BeginActiveOperation(record.ResidencyKey);
                    record.PinnedBySceneRef = true;
                }
                else if (!isActive && record.PinnedBySceneRef)
                {
                    manager.EndActiveOperation(record.ResidencyKey);
                    record.PinnedBySceneRef = false;
                }
            }
        }

        private List<string>? PinCurrentFrameUploadedTextures(GpuResidencyManager manager)
        {
            List<string>? pinned = null;
            foreach (var record in _textureResidencyRecords.Values)
            {
                if (record.ProtectedInternal || record.PinnedBySceneRef)
                {
                    continue;
                }

                if (record.Signals.LastUsedFrame == _residencyFrameCounter)
                {
                    manager.BeginActiveOperation(record.ResidencyKey);
                    (pinned ??= new List<string>(8)).Add(record.ResidencyKey);
                }
            }
            return pinned;
        }

        private static void ReleaseTemporaryPins(GpuResidencyManager manager, List<string> pinnedKeys)
        {
            for (int i = 0; i < pinnedKeys.Count; i++)
            {
                manager.EndActiveOperation(pinnedKeys[i]);
            }
        }

        private bool IsTextureReferencedByActiveScene(GpuTextureHandle handle)
        {
            if (!handle.IsValid)
            {
                return false;
            }

            CollectActiveReferencedTextureIds(_activeTextureIdsScratch);
            return _activeTextureIdsScratch.Contains(handle.Id);
        }

        private bool HasOtherResidentStubVariant(in SharedTextureKey evictedKey)
        {
            if (string.IsNullOrEmpty(evictedKey.AssetCacheKey))
            {
                return false;
            }

            foreach (var existingKey in _sharedTextures.Keys)
            {
                if (string.Equals(existingKey.AssetCacheKey, evictedKey.AssetCacheKey, StringComparison.Ordinal)
                    && existingKey.Srgb == evictedKey.Srgb
                    && existingKey.Dimension == evictedKey.Dimension)
                {
                    return true;
                }
            }

            return false;
        }

        private static string BuildTextureResidencyKey(in SharedTextureKey key) =>
            !string.IsNullOrEmpty(key.AssetCacheKey)
                ? $"tex:{key.AssetCacheKey}:srgb={(key.Srgb ? 1 : 0)}:dim={(int)key.Dimension}:mips={(key.GenerateMips ? 1 : 0)}"
                : $"texh:{key.ContentHash0:x16}{key.ContentHash1:x16}{key.ContentHash2:x16}{key.ContentHash3:x16}:{key.Width}x{key.Height}:{key.Format}:srgb={(key.Srgb ? 1 : 0)}:mips={(key.GenerateMips ? 1 : 0)}";

        private static long EstimateSharedTextureBytes(ShaderPreviewTexture texture, bool generateMips) =>
            PreviewMemoryMetrics.EstimateTextureBytes(new PreviewTextureDesc(
                Width: Math.Max(1, texture.Width),
                Height: Math.Max(1, texture.Height),
                Format: texture.Format,
                Usage: PreviewTextureUsage.ShaderResource,
                Dimension: texture.Dimension,
                MipLevels: generateMips
                    ? PreviewTextureFormatInfo.ComputeFullMipCount(Math.Max(1, texture.Width), Math.Max(1, texture.Height))
                    : Math.Max(1, texture.MipCount),
                ArraySize: Math.Max(1, texture.ArraySize),
                Depth: Math.Max(1, texture.VolumeDepth),
                Srgb: texture.Srgb,
                GenerateMips: generateMips));

        private void TrackSharedTextureResidency(
            in SharedTextureKey key,
            ShaderPreviewTexture texture,
            bool generateMips,
            bool protectedInternal)
        {
            var manager = EnsureResidencyManager();
            long nowTicks = Stopwatch.GetTimestamp();
            if (_textureResidencyRecords.TryGetValue(key, out var existing))
            {
                bool upgradedProtection = protectedInternal && !existing.ProtectedInternal;
                if (upgradedProtection)
                {
                    existing.ProtectedInternal = true;
                }
                bool effectiveProtected = existing.ProtectedInternal;
                var touched = existing.Signals with
                {
                    LastUsedFrame = _residencyFrameCounter,
                    LastUsedTicks = nowTicks,
                    ActiveOperationCount = effectiveProtected ? Math.Max(1, existing.Signals.ActiveOperationCount) : existing.Signals.ActiveOperationCount,
                    IsCurrentlyVisible = effectiveProtected || existing.Signals.IsCurrentlyVisible,
                    IsNeededForNextFrame = effectiveProtected || existing.Signals.IsNeededForNextFrame
                };
                existing.Signals = touched;
                if (texture.Pixels.Length > 0)
                {
                    existing.TrackSourceRef(texture);
                }
                if (upgradedProtection)
                {
                    manager.RegisterOrUpdate(
                        existing.ResidencyKey,
                        GpuMemoryCategory.Textures,
                        existing.EstimatedBytes,
                        in touched,
                        evictCallback: null);
                }
                else
                {
                    manager.Touch(existing.ResidencyKey, in touched);
                }
                return;
            }

            long estimatedBytes = EstimateSharedTextureBytes(texture, generateMips);
            string residencyKey = BuildTextureResidencyKey(in key);
            var signals = new GpuResidencySignals(
                IsCurrentlyVisible: protectedInternal,
                IsUsedBySelectedObject: false,
                IsNeededForNextFrame: protectedInternal,
                ActiveOperationCount: protectedInternal ? 1 : 0,
                CameraDistanceSq: protectedInternal ? 0f : float.PositiveInfinity,
                LastUsedFrame: _residencyFrameCounter,
                LastUsedTicks: nowTicks);
            var record = new TextureResidencyRecord
            {
                Key = key,
                ResidencyKey = residencyKey,
                EstimatedBytes = estimatedBytes,
                ProtectedInternal = protectedInternal,
                PrimarySourceRef = texture.Pixels.Length > 0 ? new WeakReference<ShaderPreviewTexture>(texture) : null,
                Signals = signals
            };
            _textureResidencyRecords[key] = record;
            var capturedKey = key;
            manager.RegisterOrUpdate(
                residencyKey,
                GpuMemoryCategory.Textures,
                estimatedBytes,
                in signals,
                protectedInternal ? null : () => EvictSharedTextureEntry(capturedKey));
        }

        internal void UpdateTextureResidencySignals(in SharedTextureKey key, in GpuResidencySignals signals)
        {
            if (!_textureResidencyRecords.TryGetValue(key, out var record))
            {
                return;
            }

            var effective = record.ProtectedInternal
                ? signals with
                {
                    IsCurrentlyVisible = true,
                    IsNeededForNextFrame = true,
                    ActiveOperationCount = Math.Max(1, signals.ActiveOperationCount)
                }
                : signals;
            record.Signals = effective;
            EnsureResidencyManager().Touch(record.ResidencyKey, in effective);
        }

        internal bool UpdateTextureResidencySignals(
            string assetCacheKey,
            bool srgb,
            ShaderPreviewTextureDimension dimension,
            in GpuResidencySignals signals)
        {
            if (string.IsNullOrEmpty(assetCacheKey))
            {
                return false;
            }

            bool updated = false;
            foreach (var kv in _textureResidencyRecords)
            {
                if (string.Equals(kv.Key.AssetCacheKey, assetCacheKey, StringComparison.Ordinal)
                    && kv.Key.Srgb == srgb
                    && kv.Key.Dimension == dimension)
                {
                    var key = kv.Key;
                    UpdateTextureResidencySignals(in key, in signals);
                    updated = true;
                }
            }
            return updated;
        }

        internal void RegisterSharedTextureResidency(
            in SharedTextureKey key,
            long estimatedBytes,
            in GpuResidencySignals signals,
            ShaderPreviewTexture? sourceRef = null)
        {
            var manager = EnsureResidencyManager();
            if (_textureResidencyRecords.TryGetValue(key, out var existing))
            {
                bool keepProtected = existing.ProtectedInternal;
                var effective = keepProtected
                    ? signals with
                    {
                        IsCurrentlyVisible = true,
                        IsNeededForNextFrame = true,
                        ActiveOperationCount = Math.Max(1, signals.ActiveOperationCount)
                    }
                    : signals;
                existing.Signals = effective;
                if (sourceRef != null)
                {
                    existing.TrackSourceRef(sourceRef);
                }
                var existingKey = key;
                manager.RegisterOrUpdate(
                    existing.ResidencyKey,
                    GpuMemoryCategory.Textures,
                    Math.Max(0L, estimatedBytes),
                    in effective,
                    keepProtected ? null : () => EvictSharedTextureEntry(existingKey));
                return;
            }

            string residencyKey = BuildTextureResidencyKey(in key);
            var record = new TextureResidencyRecord
            {
                Key = key,
                ResidencyKey = residencyKey,
                EstimatedBytes = Math.Max(0L, estimatedBytes),
                ProtectedInternal = false,
                PrimarySourceRef = sourceRef != null ? new WeakReference<ShaderPreviewTexture>(sourceRef) : null,
                Signals = signals
            };
            _textureResidencyRecords[key] = record;
            var capturedKey = key;
            manager.RegisterOrUpdate(
                residencyKey,
                GpuMemoryCategory.Textures,
                Math.Max(0L, estimatedBytes),
                in signals,
                () => EvictSharedTextureEntry(capturedKey));
        }

        private long EvictSharedTextureEntry(SharedTextureKey key)
        {
            if (_disposed)
            {
                return 0L;
            }

            if (!_textureResidencyRecords.TryGetValue(key, out var record)
                || record.ProtectedInternal
                || record.PinnedBySceneRef)
            {
                return 0L;
            }

            if (!_sharedTextures.TryGetValue(key, out var gpu))
            {
                _textureResidencyRecords.Remove(key);
                return 0L;
            }

            if (IsTextureReferencedByActiveScene(gpu.Image))
            {
                EnsureResidencyManager().BeginActiveOperation(record.ResidencyKey);
                record.PinnedBySceneRef = true;
                return 0L;
            }

            _sharedTextures.Remove(key);
            _textureResidencyRecords.Remove(key);
            if (record.PrimarySourceRef != null && record.PrimarySourceRef.TryGetTarget(out var srcTex))
            {
                _texturesByReference.Remove(srcTex);
                _textureRefKeys.Remove(srcTex);
            }
            if (record.ExtraSourceRefs != null)
            {
                for (int i = 0; i < record.ExtraSourceRefs.Count; i++)
                {
                    if (record.ExtraSourceRefs[i].TryGetTarget(out var extraTex))
                    {
                        _texturesByReference.Remove(extraTex);
                        _textureRefKeys.Remove(extraTex);
                    }
                }
            }
            if (!string.IsNullOrEmpty(key.AssetCacheKey) && !HasOtherResidentStubVariant(in key))
            {
                _residentTextureStubs.TryRemove((key.AssetCacheKey, key.Srgb, key.Dimension), out _);
            }

            using (_device.EnterContextScope())
            {
                ReleaseTexture(gpu.Image);
                ReleaseSampler(gpu.Sampler);
            }

            return record.EstimatedBytes;
        }

        private ShaderPreviewRenderer.GpuTexture GetOrUploadSharedTexture(
            ShaderPreviewTexture texture,
            string name,
            bool generateMips = false,
            bool retainReferenceCache = true)
        {
            EnsureResidencyManager();
            bool effectiveGenMips = generateMips
                && texture.Dimension == ShaderPreviewTextureDimension.Texture2D
                && texture.MipCount == 1
                && !texture.BlockCompressed
                && texture.Width > 1
                && texture.Height > 1;
            bool protectedInternal = !retainReferenceCache || string.IsNullOrEmpty(texture.AssetCacheKey);
            UploadedTextureRefEntry? refEntry = null;
            if (retainReferenceCache && _texturesByReference.TryGetValue(texture, out refEntry))
            {
                if (effectiveGenMips && refEntry.HasGenerateMips)
                {
                    if (_textureRefKeys.TryGetValue(texture, out var refKeys) && refKeys.HasGenerateMips)
                    {
                        var hitKey = refKeys.GenerateMipsKey;
                        TrackSharedTextureResidency(in hitKey, texture, true, protectedInternal);
                    }
                    return refEntry.GenerateMips;
                }
                if (!effectiveGenMips && refEntry.HasDirect)
                {
                    if (_textureRefKeys.TryGetValue(texture, out var refKeys) && refKeys.HasDirect)
                    {
                        var hitKey = refKeys.DirectKey;
                        TrackSharedTextureResidency(in hitKey, texture, false, protectedInternal);
                    }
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
                    _device.TagTextureCategory(gpu.Image, GpuMemoryCategory.Textures);
                }
                _sharedTextures.Add(key, gpu);
            }
            TrackSharedTextureResidency(in key, texture, effectiveGenMips, protectedInternal);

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
                var refKeys = _textureRefKeys.GetOrCreateValue(texture);
                if (effectiveGenMips)
                {
                    refEntry.GenerateMips = gpu;
                    refEntry.HasGenerateMips = true;
                    refKeys.GenerateMipsKey = key;
                    refKeys.HasGenerateMips = true;
                }
                else
                {
                    refEntry.Direct = gpu;
                    refEntry.HasDirect = true;
                    refKeys.DirectKey = key;
                    refKeys.HasDirect = true;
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
                _device.TagBufferCategory(handle, GpuMemoryCategory.StorageBuffers);
                _namedStructuredBuffers.Add(key, handle);
            }
            return handle;
        }

        private GpuBufferHandle GetOrCreateDefaultStructuredBuffer(int stride)
        {
            int normalizedStride = Math.Max(4, (stride + 3) & ~3);
            if (!_defaultStructuredBuffers.TryGetValue(normalizedStride, out var handle))
            {
                int totalBytes = checked(64 * normalizedStride);
                byte[] rented = BigArrayPool<byte>.Shared.Rent(totalBytes);
                try
                {
                    rented.AsSpan(0, totalBytes).Clear();
                    handle = _device.CreateBuffer(rented.AsSpan(0, totalBytes), PreviewBufferKind.StructuredShaderResource, mutable: false, structureStride: normalizedStride);
                }
                finally
                {
                    BigArrayPool<byte>.Shared.Return(rented);
                }
                _device.TagBufferCategory(handle, GpuMemoryCategory.StorageBuffers);
                _defaultStructuredBuffers.Add(normalizedStride, handle);
            }
            return handle;
        }
    }
}
