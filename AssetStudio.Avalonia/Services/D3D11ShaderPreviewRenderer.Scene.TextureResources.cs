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
            public bool IsInternalResource { get; set; }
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

        private enum FallbackTextureSlotKind : byte
        {
            BaseMap = 0,
            NormalMap = 1,
            MaskMap = 2,
            EmissionMap = 3,
            DetailAlbedoMap = 4,
            DetailNormalMap = 5,
            HeightMap = 6
        }

        private sealed class EvictedFallbackBinding(int slot, FallbackTextureSlotKind kind, FallbackSceneMaterial targetMaterial)
        {
            public int Slot { get; } = slot;
            public FallbackTextureSlotKind Kind { get; } = kind;
            public FallbackSceneMaterial TargetMaterial { get; set; } = targetMaterial;
        }

        private readonly record struct EvictedMaterialStageBinding(
            SceneMaterial Material,
            CompiledTextureBinding[] StageTextures,
            int Index);

        private readonly record struct EvictedMaterialDictBinding(
            SceneMaterial Material,
            string Name);

        private readonly record struct EvictedMaterialAssetKey(
            string AssetCacheKey,
            bool Srgb,
            ShaderPreviewTextureDimension Dimension,
            int Filter,
            int Wrap,
            int WrapV,
            int WrapW,
            int Anisotropy,
            int MipBiasBits);

        private readonly record struct ActiveAssetTextureKey(
            string AssetCacheKey,
            bool Srgb,
            ShaderPreviewTextureDimension Dimension,
            bool GenerateMips,
            int Filter,
            int Wrap,
            int WrapV,
            int WrapW,
            int Anisotropy,
            int MipBiasBits);

        private readonly record struct EvictedHdrpLitBinding(
            HdrpLitResources Resources,
            int Slot);

        private readonly ConditionalWeakTable<ShaderPreviewTexture, RefKeyEntry> _textureRefKeys = new();
        private readonly Dictionary<SharedTextureKey, TextureResidencyRecord> _textureResidencyRecords = new();
        private readonly Dictionary<int, SharedTextureKey> _textureKeyByImageId = new();
        private readonly Dictionary<ActiveAssetTextureKey, SharedTextureKey> _activeAssetTextureKeys = new();
        private readonly Dictionary<(int TextureIndex, bool Srgb), List<EvictedFallbackBinding>> _evictedFallbackTextureBindings = new();
        private readonly Dictionary<(int TextureIndex, bool Srgb), List<EvictedHdrpLitBinding>> _evictedHdrpLitFallbackBindings = new();
        private readonly Dictionary<EvictedMaterialAssetKey, List<EvictedHdrpLitBinding>> _evictedHdrpLitAssetBindings = new();
        private readonly Dictionary<EvictedMaterialAssetKey, List<EvictedMaterialStageBinding>> _evictedMaterialStageAssetBindings = new();
        private readonly Dictionary<EvictedMaterialAssetKey, List<SceneMaterial>> _evictedMaterialAlphaShadowAssetBindings = new();
        private readonly Dictionary<EvictedMaterialAssetKey, List<EvictedMaterialDictBinding>> _evictedMaterialDictAssetBindings = new();
        private readonly Dictionary<SharedTextureKey, List<EvictedMaterialStageBinding>> _evictedMaterialStageBindings = new();
        private readonly Dictionary<SharedTextureKey, List<SceneMaterial>> _evictedMaterialAlphaShadowBindings = new();
        private readonly Dictionary<SharedTextureKey, List<EvictedMaterialDictBinding>> _evictedMaterialDictBindings = new();
        private readonly List<(GpuTextureHandle Image, GpuSamplerHandle Sampler)> _deferredTextureReleases = new();
        private readonly List<(SharedTextureKey PreviousKey, SharedTextureKey NewKey)> _pendingTextureUpgrades = new();
        private int _inAddMaterialDepth;
        private bool _vulkanBindlessPipelineInvalidatePending;
        private readonly HashSet<int> _activeTextureIdsScratch = new();
        private readonly HashSet<int> _framePrevVisibleMeshKeys = new();
        private readonly Dictionary<int, float> _frameActiveMeshMinDistSq = new();
        private readonly Dictionary<int, float> _frameActiveRealMatMinDistSq = new();
        private readonly Dictionary<int, float> _frameActiveFallbackMatMinDistSq = new();
        private readonly Dictionary<int, HashSet<int>> _lastRealMaterialsByMesh = new();
        private readonly Dictionary<int, HashSet<int>> _lastFallbackMaterialsByMesh = new();
        private readonly Dictionary<int, float> _frameActiveTextureMinDistSq = new();
        private HashSet<SharedTextureKey> _framePrevVisibleTextureKeys = new();
        private HashSet<SharedTextureKey> _frameCurrVisibleTextureKeys = new();
        private bool _hasRenderedResidencyFrame;

        private static void AddTextureId(HashSet<int> ids, GpuTextureHandle handle)
        {
            if (handle.IsValid)
            {
                ids.Add(handle.Id);
            }
        }

        private static void RecordTextureMinDistance(Dictionary<int, float> map, GpuTextureHandle handle, float distSq)
        {
            if (!handle.IsValid)
            {
                return;
            }

            if (!map.TryGetValue(handle.Id, out float existing) || distSq < existing)
            {
                map[handle.Id] = distSq;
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

        private static void RecordCompiledStageTextureDistances(CompiledStage? stage, float distSq, Dictionary<int, float> map)
        {
            if (stage == null)
            {
                return;
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                RecordTextureMinDistance(map, textures[i].StaticTexture.Image, distSq);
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

        private static void RecordCompiledPassTextureDistances(CompiledPass? pass, float distSq, Dictionary<int, float> map, bool includeInstanced = true)
        {
            if (pass == null)
            {
                return;
            }

            RecordCompiledStageTextureDistances(pass.Vertex, distSq, map);
            RecordCompiledStageTextureDistances(pass.Fragment, distSq, map);
            RecordCompiledStageTextureDistances(pass.Geometry, distSq, map);
            RecordCompiledStageTextureDistances(pass.Hull, distSq, map);
            RecordCompiledStageTextureDistances(pass.Domain, distSq, map);
            if (includeInstanced && pass.InstancedPass != null && !ReferenceEquals(pass.InstancedPass, pass))
            {
                RecordCompiledPassTextureDistances(pass.InstancedPass, distSq, map, includeInstanced: false);
            }
        }

        private static void CollectSceneMaterialTextureIds(SceneMaterial mat, HashSet<int> ids)
        {
            AddTextureId(ids, mat.AlphaTestShadowBaseMap.Image);
            for (int p = 0; p < mat.Passes.Length; p++)
            {
                CollectCompiledPassTextureIds(mat.Passes[p], ids);
            }
            CollectCompiledPassTextureIds(mat.ShadowCasterPass, ids);
            CollectCompiledPassTextureIds(mat.ForwardAddPass, ids);
            CollectCompiledPassTextureIds(mat.ForwardAddSpotPass, ids);
            CollectCompiledPassTextureIds(mat.ForwardAddDirectionalPass, ids);
            if (mat.AdditionalForwardAddPasses is { Length: > 0 } extraAddIds)
            {
                for (int i = 0; i < extraAddIds.Length; i++) CollectCompiledPassTextureIds(extraAddIds[i], ids);
            }
            if (mat.AdditionalShadowCasterPasses is { Length: > 0 } extraShadowIds)
            {
                for (int i = 0; i < extraShadowIds.Length; i++) CollectCompiledPassTextureIds(extraShadowIds[i], ids);
            }
            CollectCompiledPassTextureIds(mat.DepthOnlyPass, ids);
            CollectCompiledPassTextureIds(mat.DepthNormalsPass, ids);
            CollectCompiledPassTextureIds(mat.HdrpDepthPass, ids);
            CollectCompiledPassTextureIds(mat.HdrpDecalBufferDepthPass, ids);
            CollectCompiledPassTextureIds(mat.HdrpDecalEmissivePass, ids);
            CollectCompiledPassTextureIds(mat.HdrpDistortionPass, ids);
            CollectCompiledPassTextureIds(mat.HdrpTransparentBackfacePass, ids);
            CollectCompiledPassTextureIds(mat.HdrpTransparentDepthPrepassPass, ids);
            CollectCompiledPassTextureIds(mat.HdrpTransparentDepthPostpassPass, ids);
            CollectCompiledPassTextureIds(mat.HdrpMotionVectorsPass, ids);
            CollectCompiledPassTextureIds(mat.UrpDepthNormalsPass, ids);
            CollectCompiledPassTextureIds(mat.UrpDecalEmissivePass, ids);
        }

        private static void RecordSceneMaterialTextureDistances(SceneMaterial mat, float distSq, Dictionary<int, float> map)
        {
            RecordTextureMinDistance(map, mat.AlphaTestShadowBaseMap.Image, distSq);
            for (int p = 0; p < mat.Passes.Length; p++)
            {
                RecordCompiledPassTextureDistances(mat.Passes[p], distSq, map);
            }
            RecordCompiledPassTextureDistances(mat.ShadowCasterPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.ForwardAddPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.ForwardAddSpotPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.ForwardAddDirectionalPass, distSq, map);
            if (mat.AdditionalForwardAddPasses is { Length: > 0 } extraAddDists)
            {
                for (int i = 0; i < extraAddDists.Length; i++) RecordCompiledPassTextureDistances(extraAddDists[i], distSq, map);
            }
            if (mat.AdditionalShadowCasterPasses is { Length: > 0 } extraShadowDists)
            {
                for (int i = 0; i < extraShadowDists.Length; i++) RecordCompiledPassTextureDistances(extraShadowDists[i], distSq, map);
            }
            RecordCompiledPassTextureDistances(mat.DepthOnlyPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.DepthNormalsPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.HdrpDepthPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.HdrpDecalBufferDepthPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.HdrpDecalEmissivePass, distSq, map);
            RecordCompiledPassTextureDistances(mat.HdrpDistortionPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.HdrpTransparentBackfacePass, distSq, map);
            RecordCompiledPassTextureDistances(mat.HdrpTransparentDepthPrepassPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.HdrpTransparentDepthPostpassPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.HdrpMotionVectorsPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.UrpDepthNormalsPass, distSq, map);
            RecordCompiledPassTextureDistances(mat.UrpDecalEmissivePass, distSq, map);
        }

        private static void CollectFallbackMaterialTextureIds(FallbackSceneMaterial fb, HashSet<int> ids)
        {
            AddTextureId(ids, fb.BaseMap.Image);
            AddTextureId(ids, fb.NormalMap.Image);
            AddTextureId(ids, fb.MaskMap.Image);
            AddTextureId(ids, fb.EmissionMap.Image);
            AddTextureId(ids, fb.DetailAlbedoMap.Image);
            AddTextureId(ids, fb.DetailNormalMap.Image);
            AddTextureId(ids, fb.HeightMap.Image);
            if (fb.HdrpLit is { } hdrpLit)
            {
                for (int t = 0; t < hdrpLit.Textures.Length; t++)
                {
                    AddTextureId(ids, hdrpLit.Textures[t]);
                }
            }
        }

        private static void RecordFallbackMaterialTextureDistances(FallbackSceneMaterial fb, float distSq, Dictionary<int, float> map)
        {
            RecordTextureMinDistance(map, fb.BaseMap.Image, distSq);
            RecordTextureMinDistance(map, fb.NormalMap.Image, distSq);
            RecordTextureMinDistance(map, fb.MaskMap.Image, distSq);
            RecordTextureMinDistance(map, fb.EmissionMap.Image, distSq);
            RecordTextureMinDistance(map, fb.DetailAlbedoMap.Image, distSq);
            RecordTextureMinDistance(map, fb.DetailNormalMap.Image, distSq);
            RecordTextureMinDistance(map, fb.HeightMap.Image, distSq);
            if (fb.HdrpLit is { } hdrpLit)
            {
                for (int t = 0; t < hdrpLit.Textures.Length; t++)
                {
                    RecordTextureMinDistance(map, hdrpLit.Textures[t], distSq);
                }
            }
        }

        private void CollectProtectedInternalTextureIds(HashSet<int> ids)
        {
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

            foreach (var lm in _dynamicLightmaps.Values)
            {
                AddTextureId(ids, lm.Color.Image);
                AddTextureId(ids, lm.Dir.Image);
                AddTextureId(ids, lm.ShadowMask.Image);
            }

            foreach (var cookie in _hdrpCookieTiles)
            {
                AddTextureId(ids, cookie.Source.Image);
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

            if (_probeAtlas != null)
            {
                AddTextureId(ids, _probeAtlas.Texture.Image);
            }

            foreach (var decalTarget in _decalTargets.Values)
            {
                AddTextureId(ids, decalTarget);
            }

            for (int i = 0; i < _walkAvatarOwnedTextures.Count; i++)
            {
                AddTextureId(ids, _walkAvatarOwnedTextures[i]);
            }

            AddTextureId(ids, _defaultEnvSpecCube.Image);
            AddTextureId(ids, _skyboxRawCubemap);
            AddTextureId(ids, _bakedSkyboxCubemap);
            AddTextureId(ids, _hdrpSkyProcRawCube);
            AddTextureId(ids, _hdrpSkyHdriRawCube);
            AddTextureId(ids, _hdrpSkyCube);
            AddTextureId(ids, _hdrpSkyCubeArray);
            AddTextureId(ids, _hdrpStudioCube);
            AddTextureId(ids, _hdrpStudioCubeArray);
            AddTextureId(ids, _hdrpActiveProbeCubeArray);
            AddTextureId(ids, _hdrpFgdLutImage);
            AddTextureId(ids, _hdrpLtcLutImage);
            AddTextureId(ids, _hdrpWhite2D);
            AddTextureId(ids, _hdrpBlack2D);
            AddTextureId(ids, _hdrpBlack2DArray);
            AddTextureId(ids, _hdrpBlackCube);
            AddTextureId(ids, _hdrpBlackCubeArray);
            AddTextureId(ids, _hdrpNeutralAutoExpTex);
            AddTextureId(ids, _fallbackWhiteTex.Image);
            AddTextureId(ids, _fallbackNormalTex.Image);
            AddTextureId(ids, _fallbackDirLightmapTex.Image);
            AddTextureId(ids, _fallbackEmptyShadowMap);
            AddTextureId(ids, _shadowFallbackWhiteTex.Image);
            AddTextureId(ids, _walkAvatarWhiteTex);
            AddTextureId(ids, _walkAvatarNormalTex);
            CollectParticleProtectedTextureIds(ids);
            CollectUiProtectedTextureIds(ids);
            AddTextureId(ids, _target);
            AddTextureId(ids, _depthTexture);
            AddTextureId(ids, _transparentDepthTexture);
            AddTextureId(ids, _opaqueCopy.Image);
            AddTextureId(ids, _depthCopy.Image);
            AddTextureId(ids, _depthArrayCopy);
            AddTextureId(ids, _gbuffer0);
            AddTextureId(ids, _gbuffer1);
            AddTextureId(ids, _gbuffer2);
            AddTextureId(ids, _gbuffer3);
            AddTextureId(ids, _hdrpLightLayerTarget);
            AddTextureId(ids, _builtinGammaTarget);
            AddTextureId(ids, _builtinGammaOpaqueCopy.Image);
            AddTextureId(ids, _shadowMap);
            AddTextureId(ids, _staticShadowMap);
            AddTextureId(ids, _additionalShadowAtlas);
            AddTextureId(ids, _staticAdditionalShadowAtlas);
            AddTextureId(ids, _screenSpaceShadowTarget);
            AddTextureId(ids, _hdrpCascadeShadowAtlas);
            AddTextureId(ids, _hdrpStaticCascadeShadowAtlas);
            AddTextureId(ids, _hdrpPunctualShadowAtlas);
            AddTextureId(ids, _hdrpStaticPunctualShadowAtlas);
            AddTextureId(ids, _hdrpShadowDummyDepth);
            AddTextureId(ids, _hdrpCookieAtlas);
            AddTextureId(ids, _hdrpCookieScratchA);
            AddTextureId(ids, _hdrpCookieScratchB);
            AddTextureId(ids, _hdrpDecalPrepassTexture);
            AddTextureId(ids, _hdrpDistortionTexture);
            AddTextureId(ids, _hdrpColorPyramid);
            AddTextureId(ids, _hdrpColorPyramidArray);
            for (int i = 0; i < _hdrpColorPyramidScratch.Length; i++)
            {
                AddTextureId(ids, _hdrpColorPyramidScratch[i]);
            }
            AddTextureId(ids, _hdrpDepthPyramid);
            AddTextureId(ids, _hdrpDepthPyramidArray);
            for (int i = 0; i < _hdrpDepthPyramidScratch.Length; i++)
            {
                AddTextureId(ids, _hdrpDepthPyramidScratch[i]);
            }
            AddTextureId(ids, _hdrpNormalBuffer);
            AddTextureId(ids, _hdrpNormalBufferArray);
            AddTextureId(ids, _hdrpMotionVectorsTexture);
            AddTextureId(ids, _hdrpMotionVectorsArray);
            AddTextureId(ids, _hdrpAoScratch);
            AddTextureId(ids, _urpAoScratch);
            AddTextureId(ids, _hdrpAoTexture);
            AddTextureId(ids, _urpAoTexture);
            AddTextureId(ids, _urpCameraNormalsTexture);
            AddTextureId(ids, _urpRenderingLayersTexture);
            AddTextureId(ids, _hdrpExposureTexture);
            if (_exposureHistories != null)
            {
                foreach (var history in _exposureHistories.Values)
                {
                    AddTextureId(ids, history.Texture);
                }
            }
            AddTextureId(ids, _prevHiZTexture);
            AddTextureId(ids, _currHiZTexture);
            AddTextureId(ids, _scratchHiZTexture);
            AddTextureId(ids, _ssrColorPyramid);
            if (_litSsrTargets != null)
            {
                for (int i = 0; i < _litSsrTargets.Length; i++)
                {
                    AddTextureId(ids, _litSsrTargets[i]);
                }
            }
            if (_subsurfaceSsrTargets != null)
            {
                for (int i = 0; i < _subsurfaceSsrTargets.Length; i++)
                {
                    AddTextureId(ids, _subsurfaceSsrTargets[i]);
                }
            }
            if (_ssrDepthLevels != null)
            {
                for (int i = 0; i < _ssrDepthLevels.Length; i++)
                {
                    AddTextureId(ids, _ssrDepthLevels[i]);
                }
            }
            AddTextureId(ids, _planarReflColor);
            AddTextureId(ids, _planarReflDepth);
            AddTextureId(ids, _planarGbuffer0);
            AddTextureId(ids, _planarGbuffer1);
            AddTextureId(ids, _planarGbuffer2);
            AddTextureId(ids, _planarGbuffer3);
            AddTextureId(ids, _planarHdrpLightLayer);
            AddTextureId(ids, _planarGammaTarget);
            for (int i = 0; i < _planarProbeSlots.Count; i++)
            {
                var slot = _planarProbeSlots[i];
                AddTextureId(ids, slot.Color);
                AddTextureId(ids, slot.Depth);
                AddTextureId(ids, slot.Gbuffer0);
                AddTextureId(ids, slot.Gbuffer1);
                AddTextureId(ids, slot.Gbuffer2);
                AddTextureId(ids, slot.Gbuffer3);
                AddTextureId(ids, slot.HdrpLightLayer);
                AddTextureId(ids, slot.GammaTarget);
            }
            AddTextureId(ids, _apvShL0Tex);
            AddTextureId(ids, _apvShL1XTex);
            AddTextureId(ids, _apvShL1YTex);
            AddTextureId(ids, _apvShL1ZTex);
            AddTextureId(ids, _apvResL0L1RxTex);
            AddTextureId(ids, _apvResL1GL1RyTex);
            AddTextureId(ids, _apvResL1BL1RzTex);
            AddTextureId(ids, _apvValidityTex);
            AddTextureId(ids, _apvSkyOcclusionTex);
            AddTextureId(ids, _apvFallbackIndex3DTex);
            AddTextureId(ids, _apvFallbackCellIndices2DTex);
            for (int i = 0; i < _lppvVolumesList.Count; i++)
            {
                AddTextureId(ids, _lppvVolumesList[i].TextureHandle);
            }
            AddTextureId(ids, _fogDensityA);
            AddTextureId(ids, _fogDensityB);
            AddTextureId(ids, _volumetricFogFroxel3D);
            AddTextureId(ids, _volumetricFogFroxelHistory3D);
            AddTextureId(ids, _volumetricFogBlack3D);
            AddTextureId(ids, _refractionOutputTex);
            AddTextureId(ids, _refractionParamsTex);
            AddTextureId(ids, _refractionTintTex);
            AddTextureId(ids, _reflectionNormalTex);
            AddTextureId(ids, _refractionDepthTex);
            AddTextureId(ids, _pickColorTarget);
            AddTextureId(ids, _pickDepthTarget);
            AddTextureId(ids, _pickPackedTarget);
            AddTextureId(ids, _postFxWhite2D);
            AddTextureId(ids, _postFxNeutralLut2D);
            AddTextureId(ids, _postFxNeutralLut3D);
            AddTextureId(ids, _postFxNeutralCurvesTex);
            AddTextureId(ids, _postFxColorCurvesTex);
            AddTextureId(ids, _postFxHdrScratchA);
            AddTextureId(ids, _postFxHdrScratchB);
            AddTextureId(ids, _postFxLinearScratch);
            AddTextureId(ids, _postFxDofOutput);
            AddTextureId(ids, _postFxMotionBlurOutput);
            AddTextureId(ids, _preTonemapHdrTarget);
            if (_postFxTextures != null)
            {
                foreach (var entry in _postFxTextures.Values)
                {
                    AddTextureId(ids, entry.Gpu.Image);
                }
            }
            for (int i = 0; i < _bloomMipCount && i < _hdrpBloomDown.Length; i++)
            {
                AddTextureId(ids, _hdrpBloomDown[i]);
            }
            for (int i = 0; i < _bloomMipCount - 1 && i < _hdrpBloomUp.Length; i++)
            {
                AddTextureId(ids, _hdrpBloomUp[i]);
            }
            AddTextureId(ids, _diagPrePostTarget);
            AddTextureId(ids, _diagSsaoVisTex);
            AddTextureId(ids, _hdrpSkyStripTarget);
            AddTextureId(ids, _expMeter128);
            AddTextureId(ids, _expMeter32);
            AddTextureId(ids, _expMeter8);
            AddTextureId(ids, _hdrpAutoExpCurveTex);
        }

        private void CollectActiveReferencedTextureIds(HashSet<int> ids)
        {
            ids.Clear();
            CollectProtectedInternalTextureIds(ids);

            if (!_hasRenderedResidencyFrame)
            {
                return;
            }

            foreach (int slot in _frameActiveRealMatMinDistSq.Keys)
            {
                if ((uint)slot < (uint)_materialSlotHighWater && _denseMaterials[slot] is { } mat)
                {
                    CollectSceneMaterialTextureIds(mat, ids);
                }
            }

            foreach (int slot in _frameActiveFallbackMatMinDistSq.Keys)
            {
                if ((uint)slot < (uint)_fallbackSlotHighWater && _denseFallbackMaterials[slot] is { } fb)
                {
                    CollectFallbackMaterialTextureIds(fb, ids);
                }
            }
        }

        private void BeginFrameResidencyTracking()
        {
            _frameActiveMeshMinDistSq.Clear();
            _frameActiveRealMatMinDistSq.Clear();
            _frameActiveFallbackMatMinDistSq.Clear();
            _lastRealMaterialsByMesh.Clear();
            _lastFallbackMaterialsByMesh.Clear();
        }

        private void RecordFrameDrawResidency(int meshKey, int materialKey, bool isFallbackPbr, int materialSlot, float distSq)
        {
            float safeDist = float.IsNaN(distSq) ? float.PositiveInfinity : Math.Max(0f, distSq);
            if (!_frameActiveMeshMinDistSq.TryGetValue(meshKey, out float prevMeshDist) || safeDist < prevMeshDist)
            {
                _frameActiveMeshMinDistSq[meshKey] = safeDist;
            }

            if (isFallbackPbr)
            {
                if (!_frameActiveFallbackMatMinDistSq.TryGetValue(materialSlot, out float prevFbDist) || safeDist < prevFbDist)
                {
                    _frameActiveFallbackMatMinDistSq[materialSlot] = safeDist;
                }
                if (!_lastFallbackMaterialsByMesh.TryGetValue(meshKey, out var fbMatKeys))
                {
                    fbMatKeys = new HashSet<int>();
                    _lastFallbackMaterialsByMesh[meshKey] = fbMatKeys;
                }
                fbMatKeys.Add(materialKey);
                return;
            }

            if (!_frameActiveRealMatMinDistSq.TryGetValue(materialSlot, out float prevMatDist) || safeDist < prevMatDist)
            {
                _frameActiveRealMatMinDistSq[materialSlot] = safeDist;
            }

            if (!_lastRealMaterialsByMesh.TryGetValue(meshKey, out var matKeys))
            {
                matKeys = new HashSet<int>();
                _lastRealMaterialsByMesh[meshKey] = matKeys;
            }
            matKeys.Add(materialKey);
        }

        private void CommitFrameResidencySignals(bool cacheHit)
        {
            long nowTicks = Stopwatch.GetTimestamp();
            var manager = EnsureResidencyManager();

            if (cacheHit)
            {
                foreach (int meshKey in _framePrevVisibleMeshKeys)
                {
                    if (_meshResidencyRecords.TryGetValue(meshKey, out var meshRec))
                    {
                        var touched = meshRec.Signals with
                        {
                            IsCurrentlyVisible = true,
                            LastUsedFrame = _residencyFrameCounter,
                            LastUsedTicks = nowTicks
                        };
                        meshRec.Signals = touched;
                        meshRec.VisibleInLastFrame = true;
                        manager.Touch(meshRec.VbResidencyKey, in touched);
                        if (meshRec.HasIbEntry)
                        {
                            manager.Touch(meshRec.IbResidencyKey, in touched);
                        }
                    }
                }

                foreach (var texKey in _framePrevVisibleTextureKeys)
                {
                    if (_textureResidencyRecords.TryGetValue(texKey, out var texRec))
                    {
                        var touched = texRec.Signals with
                        {
                            IsCurrentlyVisible = true,
                            LastUsedFrame = _residencyFrameCounter,
                            LastUsedTicks = nowTicks
                        };
                        UpdateTextureResidencySignals(in texKey, in touched);
                    }
                }
                return;
            }

            _hasRenderedResidencyFrame = true;

            foreach (int prevMeshKey in _framePrevVisibleMeshKeys)
            {
                if (_frameActiveMeshMinDistSq.ContainsKey(prevMeshKey))
                {
                    continue;
                }

                if (_meshResidencyRecords.TryGetValue(prevMeshKey, out var meshRec) && meshRec.VisibleInLastFrame)
                {
                    var demoted = meshRec.Signals with
                    {
                        IsCurrentlyVisible = false,
                        IsNeededForNextFrame = false
                    };
                    meshRec.Signals = demoted;
                    meshRec.VisibleInLastFrame = false;
                    manager.Touch(meshRec.VbResidencyKey, in demoted);
                    if (meshRec.HasIbEntry)
                    {
                        manager.Touch(meshRec.IbResidencyKey, in demoted);
                    }
                }
            }

            _framePrevVisibleMeshKeys.Clear();
            foreach (var (meshKey, minDistSq) in _frameActiveMeshMinDistSq)
            {
                _framePrevVisibleMeshKeys.Add(meshKey);
                if (_meshResidencyRecords.TryGetValue(meshKey, out var meshRec))
                {
                    var visible = meshRec.Signals with
                    {
                        IsCurrentlyVisible = true,
                        CameraDistanceSq = minDistSq,
                        LastUsedFrame = _residencyFrameCounter,
                        LastUsedTicks = nowTicks
                    };
                    meshRec.Signals = visible;
                    meshRec.VisibleInLastFrame = true;
                    manager.Touch(meshRec.VbResidencyKey, in visible);
                    if (meshRec.HasIbEntry)
                    {
                        manager.Touch(meshRec.IbResidencyKey, in visible);
                    }
                }
            }

            _frameActiveTextureMinDistSq.Clear();
            foreach (var (slot, distSq) in _frameActiveRealMatMinDistSq)
            {
                if ((uint)slot < (uint)_materialSlotHighWater && _denseMaterials[slot] is { } mat)
                {
                    RecordSceneMaterialTextureDistances(mat, distSq, _frameActiveTextureMinDistSq);
                }
            }
            foreach (var (slot, distSq) in _frameActiveFallbackMatMinDistSq)
            {
                if ((uint)slot < (uint)_fallbackSlotHighWater && _denseFallbackMaterials[slot] is { } fb)
                {
                    RecordFallbackMaterialTextureDistances(fb, distSq, _frameActiveTextureMinDistSq);
                }
            }

            _frameCurrVisibleTextureKeys.Clear();
            foreach (var (imageId, minDistSq) in _frameActiveTextureMinDistSq)
            {
                if (!_textureKeyByImageId.TryGetValue(imageId, out var texKey))
                {
                    continue;
                }

                _frameCurrVisibleTextureKeys.Add(texKey);
                if (_textureResidencyRecords.TryGetValue(texKey, out var texRec))
                {
                    var visible = texRec.Signals with
                    {
                        IsCurrentlyVisible = true,
                        CameraDistanceSq = minDistSq,
                        LastUsedFrame = _residencyFrameCounter,
                        LastUsedTicks = nowTicks
                    };
                    UpdateTextureResidencySignals(in texKey, in visible);
                }
            }

            foreach (var prevTexKey in _framePrevVisibleTextureKeys)
            {
                if (_frameCurrVisibleTextureKeys.Contains(prevTexKey))
                {
                    continue;
                }

                if (_textureResidencyRecords.TryGetValue(prevTexKey, out var texRec) && !texRec.ProtectedInternal)
                {
                    var demoted = texRec.Signals with
                    {
                        IsCurrentlyVisible = false,
                        IsNeededForNextFrame = false
                    };
                    UpdateTextureResidencySignals(in prevTexKey, in demoted);
                }
            }

            (_framePrevVisibleTextureKeys, _frameCurrVisibleTextureKeys) = (_frameCurrVisibleTextureKeys, _framePrevVisibleTextureKeys);
            _frameCurrVisibleTextureKeys.Clear();

            SyncActiveTexturePins(manager);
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
                ? $"tex:{key.AssetCacheKey}:srgb={(key.Srgb ? 1 : 0)}:dim={(int)key.Dimension}:mips={(key.GenerateMips ? 1 : 0)}:sz={key.Width}x{key.Height}x{key.MipCount}:f={(int)key.Format}:b={(key.BlockCompressed ? 1 : 0)}/{key.BytesPerBlock}:len={key.PixelByteLength}:flt={key.Filter}:w={key.Wrap}/{key.WrapV}/{key.WrapW}:a={key.Anisotropy}:mb={key.MipBiasBits}:arr={key.ArraySize}:cmp={(key.Comparison ? 1 : 0)}:vd={key.VolumeDepth}"
                : $"texh:{key.ContentHash0:x16}{key.ContentHash1:x16}{key.ContentHash2:x16}{key.ContentHash3:x16}:{key.Width}x{key.Height}x{key.MipCount}:{(int)key.Format}:b={(key.BlockCompressed ? 1 : 0)}/{key.BytesPerBlock}:len={key.PixelByteLength}:srgb={(key.Srgb ? 1 : 0)}:dim={(int)key.Dimension}:mips={(key.GenerateMips ? 1 : 0)}:flt={key.Filter}:w={key.Wrap}/{key.WrapV}/{key.WrapW}:a={key.Anisotropy}:mb={key.MipBiasBits}:arr={key.ArraySize}:cmp={(key.Comparison ? 1 : 0)}:vd={key.VolumeDepth}";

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
            bool protectedInternal,
            bool isInternalResource = false)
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
                if (isInternalResource)
                {
                    existing.IsInternalResource = true;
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
                IsInternalResource = isInternalResource,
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

        private static void EnumerateSceneMaterialPasses(SceneMaterial mat, Action<CompiledPass> visitor)
        {
            for (int p = 0; p < mat.Passes.Length; p++)
            {
                VisitPassAndInstanced(mat.Passes[p], visitor);
            }
            VisitPassAndInstanced(mat.ShadowCasterPass, visitor);
            VisitPassAndInstanced(mat.ForwardAddPass, visitor);
            VisitPassAndInstanced(mat.ForwardAddSpotPass, visitor);
            VisitPassAndInstanced(mat.ForwardAddDirectionalPass, visitor);
            if (mat.AdditionalForwardAddPasses is { Length: > 0 } extraAddEnum)
            {
                for (int i = 0; i < extraAddEnum.Length; i++) VisitPassAndInstanced(extraAddEnum[i], visitor);
            }
            if (mat.AdditionalShadowCasterPasses is { Length: > 0 } extraShadowEnum)
            {
                for (int i = 0; i < extraShadowEnum.Length; i++) VisitPassAndInstanced(extraShadowEnum[i], visitor);
            }
            VisitPassAndInstanced(mat.DepthOnlyPass, visitor);
            VisitPassAndInstanced(mat.DepthNormalsPass, visitor);
            VisitPassAndInstanced(mat.HdrpDepthPass, visitor);
            VisitPassAndInstanced(mat.HdrpDecalBufferDepthPass, visitor);
            VisitPassAndInstanced(mat.HdrpDecalEmissivePass, visitor);
            VisitPassAndInstanced(mat.HdrpDistortionPass, visitor);
            VisitPassAndInstanced(mat.HdrpTransparentBackfacePass, visitor);
            VisitPassAndInstanced(mat.HdrpTransparentDepthPrepassPass, visitor);
            VisitPassAndInstanced(mat.HdrpTransparentDepthPostpassPass, visitor);
            VisitPassAndInstanced(mat.HdrpMotionVectorsPass, visitor);
            VisitPassAndInstanced(mat.UrpDepthNormalsPass, visitor);
            VisitPassAndInstanced(mat.UrpDecalEmissivePass, visitor);
        }

        private static void VisitPassAndInstanced(CompiledPass? pass, Action<CompiledPass> visitor)
        {
            if (pass == null)
            {
                return;
            }

            visitor(pass);
            if (pass.InstancedPass != null && !ReferenceEquals(pass.InstancedPass, pass))
            {
                visitor(pass.InstancedPass);
            }
        }

        private void ResetVulkanBindlessIfContains(GpuTextureHandle handle)
        {
            if (!handle.IsValid || !_vkBindlessSlotByHandle.ContainsKey(handle))
            {
                return;
            }

            _vkBindlessSlotByHandle.Clear();
            _vkBindlessSlots.Clear();
            if (!_inOomEviction && Volatile.Read(ref _activeFrameDepth) == 0)
            {
                if (_device is VulkanPreviewDevice vk)
                {
                    InvalidateVulkanBindlessPipelines(vk);
                }
                _vulkanBindlessPipelineInvalidatePending = false;
            }
            else
            {
                _vulkanBindlessPipelineInvalidatePending = true;
            }
        }

        private void FlushDeferredTextureAndBindlessCleanup(bool forceRelease = false)
        {
            if (!forceRelease && (_disposed || _inOomEviction || Volatile.Read(ref _activeFrameDepth) != 0 || _inAddMaterialDepth != 0))
            {
                return;
            }

            if (_vulkanBindlessPipelineInvalidatePending)
            {
                _vulkanBindlessPipelineInvalidatePending = false;
                _vkBindlessSlotByHandle.Clear();
                _vkBindlessSlots.Clear();
                if (_device is VulkanPreviewDevice vk)
                {
                    InvalidateVulkanBindlessPipelines(vk);
                }
            }

            if (_deferredTextureReleases.Count > 0)
            {
                using (_device.EnterContextScope())
                {
                    for (int i = 0; i < _deferredTextureReleases.Count; i++)
                    {
                        var (image, sampler) = _deferredTextureReleases[i];
                        ReleaseTexture(image);
                        ReleaseSampler(sampler);
                    }
                }
                _deferredTextureReleases.Clear();
            }
        }

        private void ReleaseOrDeferTextureAndSampler(GpuTextureHandle image, GpuSamplerHandle sampler)
        {
            if (!image.IsValid && !sampler.IsValid)
            {
                return;
            }

            if (_inOomEviction || Volatile.Read(ref _activeFrameDepth) != 0 || _inAddMaterialDepth != 0)
            {
                _deferredTextureReleases.Add((image, sampler));
                return;
            }

            using (_device.EnterContextScope())
            {
                ReleaseTexture(image);
                ReleaseSampler(sampler);
            }
        }

        private bool IsReferencedByReadonlyEnvironmentEntry(GpuTextureHandle handle)
        {
            if (!handle.IsValid)
            {
                return false;
            }

            for (int i = 0; i < _reflectionProbes.Count; i++)
            {
                if (_reflectionProbes[i].Cubemap.Image == handle)
                {
                    return true;
                }
            }

            foreach (var lm in _lightmaps.Values)
            {
                if (lm.Color.Image == handle || lm.Dir.Image == handle || lm.ShadowMask.Image == handle)
                {
                    return true;
                }
            }

            foreach (var lm in _dynamicLightmaps.Values)
            {
                if (lm.Color.Image == handle || lm.Dir.Image == handle || lm.ShadowMask.Image == handle)
                {
                    return true;
                }
            }

            foreach (var cookie in _hdrpCookieTiles)
            {
                if (cookie.Source.Image == handle)
                {
                    return true;
                }
            }

            return false;
        }

        private static EvictedMaterialAssetKey CreateEvictedAssetKey(in SharedTextureKey key) =>
            new(
                key.AssetCacheKey!,
                key.Srgb,
                key.Dimension,
                key.Filter,
                key.Wrap,
                key.WrapV,
                key.WrapW,
                key.Anisotropy,
                key.MipBiasBits);

        private static ActiveAssetTextureKey CreateActiveAssetKey(in SharedTextureKey key) =>
            new(
                key.AssetCacheKey!,
                key.Srgb,
                key.Dimension,
                key.GenerateMips,
                key.Filter,
                key.Wrap,
                key.WrapV,
                key.WrapW,
                key.Anisotropy,
                key.MipBiasBits);

        private static void RecordEvictedMaterialKey(
            int materialKey,
            List<int>? evictedMaterialKeysOut,
            HashSet<int>? evictedMaterialKeySet)
        {
            if (evictedMaterialKeysOut == null)
            {
                return;
            }

            if (evictedMaterialKeySet == null || evictedMaterialKeySet.Add(materialKey))
            {
                evictedMaterialKeysOut.Add(materialKey);
            }
        }

        private ShaderPreviewRenderer.GpuTexture ResolveSafeEvictionFallbackTexture(
            ShaderPreviewTextureDimension dimension,
            DynamicTextureKind dynamicKind)
        {
            bool isShadowComparison = dynamicKind is DynamicTextureKind.MainLightShadowMap
                or DynamicTextureKind.HdrpCascadeShadowAtlas
                or DynamicTextureKind.HdrpPunctualShadowAtlas;
            if (isShadowComparison)
            {
                if (dynamicKind is DynamicTextureKind.HdrpCascadeShadowAtlas or DynamicTextureKind.HdrpPunctualShadowAtlas
                    && _hdrpShadowComparisonSampler.IsValid)
                {
                    return new(default, _hdrpShadowComparisonSampler);
                }
                if (_shadowComparisonSampler.IsValid)
                {
                    return new(default, _shadowComparisonSampler);
                }
                if (_fallbackShadowCmpSampler.IsValid)
                {
                    return new(default, _fallbackShadowCmpSampler);
                }
                return _inOomEviction ? default : new(default, EnsureFallbackShadowCmpSampler());
            }

            if (dimension == ShaderPreviewTextureDimension.Texture2D)
            {
                if (_fallbackWhiteTex.Image.IsValid && _fallbackWhiteTex.Sampler.IsValid)
                {
                    return _fallbackWhiteTex;
                }
                if (!_inOomEviction && Volatile.Read(ref _activeFrameDepth) == 0 && _inAddMaterialDepth == 0)
                {
                    EnsureFallbackPbrResources();
                    if (_fallbackWhiteTex.Image.IsValid && _fallbackWhiteTex.Sampler.IsValid)
                    {
                        return _fallbackWhiteTex;
                    }
                }
                if (_hdrpWhite2D.IsValid)
                {
                    var whiteSampler = _fallbackLinearWrapSampler.IsValid
                        ? _fallbackLinearWrapSampler
                        : _cubemapLinearClampSampler.IsValid
                            ? _cubemapLinearClampSampler
                            : _inOomEviction ? default : EnsureFallbackLinearWrapSampler();
                    return new(_hdrpWhite2D, whiteSampler);
                }
            }

            var safeSampler = _fallbackLinearWrapSampler.IsValid
                ? _fallbackLinearWrapSampler
                : _cubemapLinearClampSampler.IsValid
                    ? _cubemapLinearClampSampler
                    : _inOomEviction ? default : EnsureFallbackLinearWrapSampler();
            if (dimension == ShaderPreviewTextureDimension.Cube && _hdrpBlackCube.IsValid)
            {
                return new(_hdrpBlackCube, safeSampler);
            }
            if (dimension == ShaderPreviewTextureDimension.Texture2DArray && _hdrpBlack2DArray.IsValid)
            {
                return new(_hdrpBlack2DArray, safeSampler);
            }
            return new(default, safeSampler);
        }

        private void RemoveActiveAssetKeyIfMatching(in SharedTextureKey key)
        {
            if (string.IsNullOrEmpty(key.AssetCacheKey))
            {
                return;
            }

            var lookupKey = CreateActiveAssetKey(in key);
            if (_activeAssetTextureKeys.TryGetValue(lookupKey, out var current) && current == key)
            {
                _activeAssetTextureKeys.Remove(lookupKey);
            }
        }

        private void DetachEvictedTextureReferences(
            GpuTextureHandle evictedHandle,
            in SharedTextureKey evictedKey,
            bool trackForRebind,
            List<int>? evictedMaterialKeysOut = null,
            HashSet<int>? evictedMaterialKeySet = null)
        {
            if (!evictedHandle.IsValid)
            {
                return;
            }

            List<(int TextureIndex, bool Srgb)>? removedFallbackKeys = null;
            foreach (var kv in _fallbackSceneTextures)
            {
                if (kv.Value.Image == evictedHandle)
                {
                    (removedFallbackKeys ??= new List<(int, bool)>(2)).Add(kv.Key);
                }
            }
            if (removedFallbackKeys != null)
            {
                for (int i = 0; i < removedFallbackKeys.Count; i++)
                {
                    _fallbackSceneTextures.Remove(removedFallbackKeys[i]);
                    _fallbackSceneTextureFormats.Remove(removedFallbackKeys[i]);
                }
            }

            for (int s = 0; s < _fallbackSlotHighWater; s++)
            {
                if (_denseFallbackMaterials[s] is not { } fb)
                {
                    continue;
                }

                bool hitBase = fb.BaseMap.Image == evictedHandle;
                bool hitNormal = fb.NormalMap.Image == evictedHandle;
                bool hitMask = fb.MaskMap.Image == evictedHandle;
                bool hitEmission = fb.EmissionMap.Image == evictedHandle;
                bool hitDetailAlbedo = fb.DetailAlbedoMap.Image == evictedHandle;
                bool hitDetailNormal = fb.DetailNormalMap.Image == evictedHandle;
                bool hitHeight = fb.HeightMap.Image == evictedHandle;
                bool hitHdrp = false;
                if (fb.HdrpLit is { } hdrpLit)
                {
                    for (int t = 0; t < hdrpLit.Textures.Length; t++)
                    {
                        if (hdrpLit.Textures[t] == evictedHandle)
                        {
                            hdrpLit.Textures[t] = default;
                            hitHdrp = true;
                            if (trackForRebind)
                            {
                                RecordEvictedHdrpLitBinding(hdrpLit, t, removedFallbackKeys, in evictedKey);
                            }
                        }
                    }
                }

                if (!hitBase && !hitNormal && !hitMask && !hitEmission && !hitDetailAlbedo && !hitDetailNormal && !hitHeight && !hitHdrp)
                {
                    continue;
                }

                if (hitBase || hitNormal || hitMask || hitEmission || hitDetailAlbedo || hitDetailNormal || hitHeight)
                {
                    var replacement = new FallbackSceneMaterial(
                        fb.Data,
                        hitBase ? default : fb.BaseMap,
                        hitNormal ? default : fb.NormalMap,
                        hitMask ? default : fb.MaskMap,
                        hitEmission ? default : fb.EmissionMap,
                        hitDetailAlbedo ? default : fb.DetailAlbedoMap,
                        hitDetailNormal ? default : fb.DetailNormalMap,
                        hitHeight ? default : fb.HeightMap,
                        fb.MaterialSampler,
                        fb.NormalSampler,
                        fb.MaskSampler,
                        fb.EmissionSampler,
                        fb.DetailAlbedoSampler,
                        fb.DetailNormalSampler,
                        fb.HeightSampler,
                        fb.ExtendedCbBuffer,
                        fb.OwnsExtendedCbBuffer,
                        fb.StaticFlags,
                        fb.DoubleSided,
                        fb.Transparent,
                        fb.RenderQueue,
                        fb.PipelineStateKey)
                    {
                        DenseSlot = fb.DenseSlot,
                        LastOpaqueFrame = fb.LastOpaqueFrame,
                        ShadowRevision = fb.ShadowRevision,
                        HdrpLit = fb.HdrpLit
                    };
                    _denseFallbackMaterials[s] = replacement;
                    UpdateEvictedFallbackTargetReferences(s, fb, replacement);

                    if (trackForRebind)
                    {
                        if (hitBase && fb.Data.BaseMapTextureIndex >= 0)
                            RecordEvictedFallbackBinding((fb.Data.BaseMapTextureIndex, true), s, FallbackTextureSlotKind.BaseMap, replacement);
                        if (hitNormal && fb.Data.NormalMapTextureIndex >= 0)
                            RecordEvictedFallbackBinding((fb.Data.NormalMapTextureIndex, false), s, FallbackTextureSlotKind.NormalMap, replacement);
                        if (hitMask && fb.Data.MaskMapTextureIndex >= 0)
                            RecordEvictedFallbackBinding((fb.Data.MaskMapTextureIndex, false), s, FallbackTextureSlotKind.MaskMap, replacement);
                        if (hitEmission && fb.Data.EmissionMapTextureIndex >= 0)
                            RecordEvictedFallbackBinding((fb.Data.EmissionMapTextureIndex, true), s, FallbackTextureSlotKind.EmissionMap, replacement);
                        if (hitDetailAlbedo && fb.Data.DetailAlbedoMapTextureIndex >= 0)
                            RecordEvictedFallbackBinding((fb.Data.DetailAlbedoMapTextureIndex, true), s, FallbackTextureSlotKind.DetailAlbedoMap, replacement);
                        if (hitDetailNormal && fb.Data.DetailNormalMapTextureIndex >= 0)
                            RecordEvictedFallbackBinding((fb.Data.DetailNormalMapTextureIndex, false), s, FallbackTextureSlotKind.DetailNormalMap, replacement);
                        if (hitHeight && fb.Data.HeightMapTextureIndex >= 0)
                            RecordEvictedFallbackBinding((fb.Data.HeightMapTextureIndex, false), s, FallbackTextureSlotKind.HeightMap, replacement);
                    }
                }
            }

            for (int s = 0; s < _materialSlotHighWater; s++)
            {
                if (_denseMaterials[s] is not { } mat)
                {
                    continue;
                }

                if (mat.AlphaTestShadowBaseMap.Image == evictedHandle)
                {
                    mat.AlphaTestShadowBaseMap = default;
                    mat.AlphaTestShadowMapEvicted = true;
                    mat.ShadowRevision = ++_shadowResourceRevision;
                    RecordEvictedMaterialKey(mat.Key, evictedMaterialKeysOut, evictedMaterialKeySet);
                    if (_warnedPassErrors.Add((mat.Key, "AlphaTestShadowEvicted")))
                    {
                        Logger.Warning($"Alpha-cutout shadow map evicted for material '{mat.Scene.ShaderName}'; deferring cutout fallback shadow until re-fetched.");
                    }
                    if (trackForRebind)
                    {
                        if (!string.IsNullOrEmpty(evictedKey.AssetCacheKey))
                        {
                            var assetKey = CreateEvictedAssetKey(in evictedKey);
                            if (!_evictedMaterialAlphaShadowAssetBindings.TryGetValue(assetKey, out var alphaAssetList))
                            {
                                alphaAssetList = new List<SceneMaterial>(1);
                                _evictedMaterialAlphaShadowAssetBindings[assetKey] = alphaAssetList;
                            }
                            alphaAssetList.Add(mat);
                        }
                        else
                        {
                            if (!_evictedMaterialAlphaShadowBindings.TryGetValue(evictedKey, out var alphaList))
                            {
                                alphaList = new List<SceneMaterial>(1);
                                _evictedMaterialAlphaShadowBindings[evictedKey] = alphaList;
                            }
                            alphaList.Add(mat);
                        }
                    }
                }

                List<string>? dictKeysToClear = null;
                foreach (var kv in mat.Textures)
                {
                    if (kv.Value.Image == evictedHandle)
                    {
                        (dictKeysToClear ??= new List<string>(2)).Add(kv.Key);
                    }
                }
                if (dictKeysToClear != null)
                {
                    mat.ShadowRevision = ++_shadowResourceRevision;
                    RecordEvictedMaterialKey(mat.Key, evictedMaterialKeysOut, evictedMaterialKeySet);
                    for (int i = 0; i < dictKeysToClear.Count; i++)
                    {
                        string texName = dictKeysToClear[i];
                        mat.Textures[texName] = default;
                        if (trackForRebind)
                        {
                            if (!string.IsNullOrEmpty(evictedKey.AssetCacheKey))
                            {
                                var assetKey = CreateEvictedAssetKey(in evictedKey);
                                if (!_evictedMaterialDictAssetBindings.TryGetValue(assetKey, out var dictAssetList))
                                {
                                    dictAssetList = new List<EvictedMaterialDictBinding>(2);
                                    _evictedMaterialDictAssetBindings[assetKey] = dictAssetList;
                                }
                                dictAssetList.Add(new EvictedMaterialDictBinding(mat, texName));
                            }
                            else
                            {
                                if (!_evictedMaterialDictBindings.TryGetValue(evictedKey, out var dictList))
                                {
                                    dictList = new List<EvictedMaterialDictBinding>(2);
                                    _evictedMaterialDictBindings[evictedKey] = dictList;
                                }
                                dictList.Add(new EvictedMaterialDictBinding(mat, texName));
                            }
                        }
                    }
                }

                var capturedKey = evictedKey;
                EnumerateSceneMaterialPasses(mat, pass =>
                {
                    DetachStageBindings(mat, pass.Vertex, evictedHandle, in capturedKey, trackForRebind, evictedMaterialKeysOut, evictedMaterialKeySet);
                    DetachStageBindings(mat, pass.Fragment, evictedHandle, in capturedKey, trackForRebind, evictedMaterialKeysOut, evictedMaterialKeySet);
                    DetachStageBindings(mat, pass.Geometry, evictedHandle, in capturedKey, trackForRebind, evictedMaterialKeysOut, evictedMaterialKeySet);
                    DetachStageBindings(mat, pass.Hull, evictedHandle, in capturedKey, trackForRebind, evictedMaterialKeysOut, evictedMaterialKeySet);
                    DetachStageBindings(mat, pass.Domain, evictedHandle, in capturedKey, trackForRebind, evictedMaterialKeysOut, evictedMaterialKeySet);
                });
            }

            ResetVulkanBindlessIfContains(evictedHandle);
        }

        private void RecordEvictedHdrpLitBinding(
            HdrpLitResources resources,
            int slot,
            List<(int TextureIndex, bool Srgb)>? removedFallbackKeys,
            in SharedTextureKey evictedKey)
        {
            var binding = new EvictedHdrpLitBinding(resources, slot);
            if (removedFallbackKeys != null)
            {
                for (int i = 0; i < removedFallbackKeys.Count; i++)
                {
                    var fbKey = removedFallbackKeys[i];
                    if (!_evictedHdrpLitFallbackBindings.TryGetValue(fbKey, out var fbList))
                    {
                        fbList = new List<EvictedHdrpLitBinding>(2);
                        _evictedHdrpLitFallbackBindings[fbKey] = fbList;
                    }
                    fbList.Add(binding);
                }
            }

            if (!string.IsNullOrEmpty(evictedKey.AssetCacheKey))
            {
                var assetKey = CreateEvictedAssetKey(in evictedKey);
                if (!_evictedHdrpLitAssetBindings.TryGetValue(assetKey, out var assetList))
                {
                    assetList = new List<EvictedHdrpLitBinding>(2);
                    _evictedHdrpLitAssetBindings[assetKey] = assetList;
                }
                assetList.Add(binding);
            }
        }

        private void RecordEvictedFallbackBinding(
            (int TextureIndex, bool Srgb) fbKey,
            int slot,
            FallbackTextureSlotKind kind,
            FallbackSceneMaterial replacement)
        {
            if (!_evictedFallbackTextureBindings.TryGetValue(fbKey, out var list))
            {
                list = new List<EvictedFallbackBinding>(2);
                _evictedFallbackTextureBindings[fbKey] = list;
            }
            for (int i = 0; i < list.Count; i++)
            {
                if (list[i].Slot == slot && list[i].Kind == kind)
                {
                    list[i].TargetMaterial = replacement;
                    return;
                }
            }
            list.Add(new EvictedFallbackBinding(slot, kind, replacement));
        }

        private void DetachStageBindings(
            SceneMaterial mat,
            CompiledStage? stage,
            GpuTextureHandle evictedHandle,
            in SharedTextureKey evictedKey,
            bool trackForRebind,
            List<int>? evictedMaterialKeysOut,
            HashSet<int>? evictedMaterialKeySet)
        {
            if (stage == null)
            {
                return;
            }

            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                if (textures[i].StaticTexture.Image == evictedHandle)
                {
                    var safeFallback = ResolveSafeEvictionFallbackTexture(evictedKey.Dimension, textures[i].DynamicKind);
                    textures[i] = textures[i] with { StaticTexture = safeFallback };
                    mat.ShadowRevision = ++_shadowResourceRevision;
                    RecordEvictedMaterialKey(mat.Key, evictedMaterialKeysOut, evictedMaterialKeySet);
                    if (trackForRebind)
                    {
                        if (!string.IsNullOrEmpty(evictedKey.AssetCacheKey))
                        {
                            var assetKey = CreateEvictedAssetKey(in evictedKey);
                            if (!_evictedMaterialStageAssetBindings.TryGetValue(assetKey, out var assetList))
                            {
                                assetList = new List<EvictedMaterialStageBinding>(2);
                                _evictedMaterialStageAssetBindings[assetKey] = assetList;
                            }
                            assetList.Add(new EvictedMaterialStageBinding(mat, textures, i));
                        }
                        else
                        {
                            if (!_evictedMaterialStageBindings.TryGetValue(evictedKey, out var list))
                            {
                                list = new List<EvictedMaterialStageBinding>(2);
                                _evictedMaterialStageBindings[evictedKey] = list;
                            }
                            list.Add(new EvictedMaterialStageBinding(mat, textures, i));
                        }
                    }
                }
            }
        }

        private void ReplaceTextureReferences(
            ShaderPreviewRenderer.GpuTexture oldGpu,
            ShaderPreviewRenderer.GpuTexture newGpu,
            in SharedTextureKey oldKey,
            in SharedTextureKey newKey)
        {
            var oldHandle = oldGpu.Image;
            if (!oldHandle.IsValid)
            {
                return;
            }

            List<(int TextureIndex, bool Srgb)>? fallbackKeysToUpdate = null;
            foreach (var kv in _fallbackSceneTextures)
            {
                if (kv.Value.Image == oldHandle)
                {
                    (fallbackKeysToUpdate ??= new List<(int, bool)>(2)).Add(kv.Key);
                }
            }
            if (fallbackKeysToUpdate != null)
            {
                for (int i = 0; i < fallbackKeysToUpdate.Count; i++)
                {
                    _fallbackSceneTextures[fallbackKeysToUpdate[i]] = newGpu;
                    _fallbackSceneTextureFormats[fallbackKeysToUpdate[i]] = newKey.Format;
                }
            }

            for (int s = 0; s < _fallbackSlotHighWater; s++)
            {
                if (_denseFallbackMaterials[s] is not { } fb)
                {
                    continue;
                }

                bool hitBase = fb.BaseMap.Image == oldHandle;
                bool hitNormal = fb.NormalMap.Image == oldHandle;
                bool hitMask = fb.MaskMap.Image == oldHandle;
                bool hitEmission = fb.EmissionMap.Image == oldHandle;
                bool hitDetailAlbedo = fb.DetailAlbedoMap.Image == oldHandle;
                bool hitDetailNormal = fb.DetailNormalMap.Image == oldHandle;
                bool hitHeight = fb.HeightMap.Image == oldHandle;
                if (fb.HdrpLit is { } hdrpLit)
                {
                    for (int t = 0; t < hdrpLit.Textures.Length; t++)
                    {
                        if (hdrpLit.Textures[t] == oldHandle)
                        {
                            hdrpLit.Textures[t] = newGpu.Image;
                        }
                    }
                }

                if (hitBase || hitNormal || hitMask || hitEmission || hitDetailAlbedo || hitDetailNormal || hitHeight)
                {
                    var replacement = new FallbackSceneMaterial(
                        fb.Data,
                        hitBase ? newGpu : fb.BaseMap,
                        hitNormal ? newGpu : fb.NormalMap,
                        hitMask ? newGpu : fb.MaskMap,
                        hitEmission ? newGpu : fb.EmissionMap,
                        hitDetailAlbedo ? newGpu : fb.DetailAlbedoMap,
                        hitDetailNormal ? newGpu : fb.DetailNormalMap,
                        hitHeight ? newGpu : fb.HeightMap,
                        fb.MaterialSampler,
                        fb.NormalSampler,
                        fb.MaskSampler,
                        fb.EmissionSampler,
                        fb.DetailAlbedoSampler,
                        fb.DetailNormalSampler,
                        fb.HeightSampler,
                        fb.ExtendedCbBuffer,
                        fb.OwnsExtendedCbBuffer,
                        fb.StaticFlags,
                        fb.DoubleSided,
                        fb.Transparent,
                        fb.RenderQueue,
                        fb.PipelineStateKey)
                    {
                        DenseSlot = fb.DenseSlot,
                        LastOpaqueFrame = fb.LastOpaqueFrame,
                        ShadowRevision = ++_shadowResourceRevision,
                        HdrpLit = fb.HdrpLit
                    };
                    _denseFallbackMaterials[s] = replacement;
                    UpdateEvictedFallbackTargetReferences(s, fb, replacement);
                }
            }

            for (int s = 0; s < _materialSlotHighWater; s++)
            {
                if (_denseMaterials[s] is not { } mat)
                {
                    continue;
                }

                bool matTouched = false;
                if (mat.AlphaTestShadowBaseMap.Image == oldHandle)
                {
                    mat.AlphaTestShadowBaseMap = newGpu;
                    mat.AlphaTestShadowMapEvicted = false;
                    _warnedPassErrors.Remove((mat.Key, "AlphaTestShadowEvicted"));
                    matTouched = true;
                }

                List<string>? dictKeysToUpdate = null;
                foreach (var kv in mat.Textures)
                {
                    if (kv.Value.Image == oldHandle)
                    {
                        (dictKeysToUpdate ??= new List<string>(2)).Add(kv.Key);
                    }
                }
                if (dictKeysToUpdate != null)
                {
                    matTouched = true;
                    for (int i = 0; i < dictKeysToUpdate.Count; i++)
                    {
                        mat.Textures[dictKeysToUpdate[i]] = newGpu;
                    }
                }

                EnumerateSceneMaterialPasses(mat, pass =>
                {
                    matTouched |= ReplaceStageBindings(pass.Vertex, oldHandle, newGpu);
                    matTouched |= ReplaceStageBindings(pass.Fragment, oldHandle, newGpu);
                    matTouched |= ReplaceStageBindings(pass.Geometry, oldHandle, newGpu);
                    matTouched |= ReplaceStageBindings(pass.Hull, oldHandle, newGpu);
                    matTouched |= ReplaceStageBindings(pass.Domain, oldHandle, newGpu);
                });

                if (matTouched)
                {
                    mat.ShadowRevision = ++_shadowResourceRevision;
                }
            }

            if (_customEnvReflection is { } customEnv && customEnv.Cubemap.Image == oldHandle)
            {
                _customEnvReflection = customEnv with { Cubemap = newGpu };
            }

            List<string>? skyKeysToUpdate = null;
            foreach (var kv in _hdrpSkyCubemaps)
            {
                if (kv.Value.Image == oldHandle)
                {
                    (skyKeysToUpdate ??= new List<string>(2)).Add(kv.Key);
                }
            }
            if (skyKeysToUpdate != null)
            {
                for (int i = 0; i < skyKeysToUpdate.Count; i++)
                {
                    _hdrpSkyCubemaps[skyKeysToUpdate[i]] = newGpu;
                }
            }

            for (int i = 0; i < _reflectionProbes.Count; i++)
            {
                if (_reflectionProbes[i].HdrpProjection == oldHandle)
                {
                    _reflectionProbes[i].HdrpProjection = newGpu.Image;
                }
            }

            if (_skyboxMaterial != null)
            {
                for (int p = 0; p < _skyboxMaterial.Passes.Length; p++)
                {
                    VisitPassAndInstanced(_skyboxMaterial.Passes[p], pass =>
                    {
                        ReplaceStageBindings(pass.Vertex, oldHandle, newGpu);
                        ReplaceStageBindings(pass.Fragment, oldHandle, newGpu);
                        ReplaceStageBindings(pass.Geometry, oldHandle, newGpu);
                        ReplaceStageBindings(pass.Hull, oldHandle, newGpu);
                        ReplaceStageBindings(pass.Domain, oldHandle, newGpu);
                    });
                }
            }

            if (_evictedMaterialStageBindings.Remove(oldKey, out var stageBindings))
            {
                if (!_evictedMaterialStageBindings.TryGetValue(newKey, out var target))
                {
                    _evictedMaterialStageBindings[newKey] = stageBindings;
                }
                else
                {
                    target.AddRange(stageBindings);
                }
            }

            if (_evictedMaterialAlphaShadowBindings.Remove(oldKey, out var alphaBindings))
            {
                if (!_evictedMaterialAlphaShadowBindings.TryGetValue(newKey, out var target))
                {
                    _evictedMaterialAlphaShadowBindings[newKey] = alphaBindings;
                }
                else
                {
                    target.AddRange(alphaBindings);
                }
            }

            if (_evictedMaterialDictBindings.Remove(oldKey, out var dictBindings))
            {
                if (!_evictedMaterialDictBindings.TryGetValue(newKey, out var target))
                {
                    _evictedMaterialDictBindings[newKey] = dictBindings;
                }
                else
                {
                    target.AddRange(dictBindings);
                }
            }

            ResetVulkanBindlessIfContains(oldHandle);
        }

        private static bool ReplaceStageBindings(CompiledStage? stage, GpuTextureHandle oldHandle, ShaderPreviewRenderer.GpuTexture newGpu)
        {
            if (stage == null)
            {
                return false;
            }

            bool replaced = false;
            var textures = stage.Textures;
            for (int i = 0; i < textures.Length; i++)
            {
                if (textures[i].StaticTexture.Image == oldHandle)
                {
                    textures[i] = textures[i] with { StaticTexture = newGpu };
                    replaced = true;
                }
            }
            return replaced;
        }

        private bool TryResolveResidentAssetTexture(in EvictedMaterialAssetKey assetKey, out ShaderPreviewRenderer.GpuTexture gpu)
        {
            var directLookup = new ActiveAssetTextureKey(
                assetKey.AssetCacheKey,
                assetKey.Srgb,
                assetKey.Dimension,
                GenerateMips: false,
                assetKey.Filter,
                assetKey.Wrap,
                assetKey.WrapV,
                assetKey.WrapW,
                assetKey.Anisotropy,
                assetKey.MipBiasBits);
            if (_activeAssetTextureKeys.TryGetValue(directLookup, out var directKey)
                && _sharedTextures.TryGetValue(directKey, out gpu)
                && gpu.Image.IsValid)
            {
                return true;
            }

            var mipLookup = directLookup with { GenerateMips = true };
            if (_activeAssetTextureKeys.TryGetValue(mipLookup, out var mipKey)
                && _sharedTextures.TryGetValue(mipKey, out gpu)
                && gpu.Image.IsValid)
            {
                return true;
            }

            gpu = default;
            return false;
        }

        private void TryRebindRestoredTextures()
        {
            if (_evictedFallbackTextureBindings.Count == 0
                && _evictedHdrpLitFallbackBindings.Count == 0
                && _evictedHdrpLitAssetBindings.Count == 0
                && _evictedMaterialStageAssetBindings.Count == 0
                && _evictedMaterialAlphaShadowAssetBindings.Count == 0
                && _evictedMaterialDictAssetBindings.Count == 0
                && _evictedMaterialStageBindings.Count == 0
                && _evictedMaterialAlphaShadowBindings.Count == 0
                && _evictedMaterialDictBindings.Count == 0)
            {
                return;
            }

            bool reboundAny = false;

            if (_evictedFallbackTextureBindings.Count > 0)
            {
                List<(int TextureIndex, bool Srgb)>? resolvedFbKeys = null;
                foreach (var kv in _evictedFallbackTextureBindings)
                {
                    if (!_fallbackSceneTextures.TryGetValue(kv.Key, out var restoredGpu) || !restoredGpu.Image.IsValid)
                    {
                        continue;
                    }

                    (resolvedFbKeys ??= new List<(int, bool)>(4)).Add(kv.Key);
                    var bindings = kv.Value;
                    for (int i = 0; i < bindings.Count; i++)
                    {
                        var binding = bindings[i];
                        if ((uint)binding.Slot >= (uint)_fallbackSlotHighWater)
                        {
                            continue;
                        }

                        var current = _denseFallbackMaterials[binding.Slot];
                        if (!ReferenceEquals(current, binding.TargetMaterial) || current == null)
                        {
                            continue;
                        }

                        var replacement = new FallbackSceneMaterial(
                            current.Data,
                            binding.Kind == FallbackTextureSlotKind.BaseMap ? restoredGpu : current.BaseMap,
                            binding.Kind == FallbackTextureSlotKind.NormalMap ? restoredGpu : current.NormalMap,
                            binding.Kind == FallbackTextureSlotKind.MaskMap ? restoredGpu : current.MaskMap,
                            binding.Kind == FallbackTextureSlotKind.EmissionMap ? restoredGpu : current.EmissionMap,
                            binding.Kind == FallbackTextureSlotKind.DetailAlbedoMap ? restoredGpu : current.DetailAlbedoMap,
                            binding.Kind == FallbackTextureSlotKind.DetailNormalMap ? restoredGpu : current.DetailNormalMap,
                            binding.Kind == FallbackTextureSlotKind.HeightMap ? restoredGpu : current.HeightMap,
                            current.MaterialSampler,
                            current.NormalSampler,
                            current.MaskSampler,
                            current.EmissionSampler,
                            current.DetailAlbedoSampler,
                            current.DetailNormalSampler,
                            current.HeightSampler,
                            current.ExtendedCbBuffer,
                            current.OwnsExtendedCbBuffer,
                            current.StaticFlags,
                            current.DoubleSided,
                            current.Transparent,
                            current.RenderQueue,
                            current.PipelineStateKey)
                        {
                            DenseSlot = current.DenseSlot,
                            LastOpaqueFrame = current.LastOpaqueFrame,
                            ShadowRevision = ++_shadowResourceRevision,
                            HdrpLit = current.HdrpLit
                        };
                        _denseFallbackMaterials[binding.Slot] = replacement;
                        UpdateEvictedFallbackTargetReferences(binding.Slot, current, replacement);
                        reboundAny = true;
                    }
                }
                if (resolvedFbKeys != null)
                {
                    for (int i = 0; i < resolvedFbKeys.Count; i++)
                    {
                        _evictedFallbackTextureBindings.Remove(resolvedFbKeys[i]);
                    }
                }
            }

            if (_evictedHdrpLitFallbackBindings.Count > 0)
            {
                List<(int TextureIndex, bool Srgb)>? resolved = null;
                foreach (var kv in _evictedHdrpLitFallbackBindings)
                {
                    if (!_fallbackSceneTextures.TryGetValue(kv.Key, out var restoredGpu) || !restoredGpu.Image.IsValid)
                    {
                        continue;
                    }

                    (resolved ??= new List<(int, bool)>(4)).Add(kv.Key);
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var entry = list[i];
                        if ((uint)entry.Slot < (uint)entry.Resources.Textures.Length && !entry.Resources.Textures[entry.Slot].IsValid)
                        {
                            entry.Resources.Textures[entry.Slot] = restoredGpu.Image;
                            reboundAny = true;
                        }
                    }
                }
                if (resolved != null)
                {
                    for (int i = 0; i < resolved.Count; i++)
                    {
                        _evictedHdrpLitFallbackBindings.Remove(resolved[i]);
                    }
                }
            }

            if (_evictedHdrpLitAssetBindings.Count > 0)
            {
                List<EvictedMaterialAssetKey>? resolved = null;
                foreach (var kv in _evictedHdrpLitAssetBindings)
                {
                    var key = kv.Key;
                    if (!TryResolveResidentAssetTexture(in key, out var restoredGpu))
                    {
                        continue;
                    }

                    (resolved ??= new List<EvictedMaterialAssetKey>(4)).Add(key);
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var entry = list[i];
                        if ((uint)entry.Slot < (uint)entry.Resources.Textures.Length && !entry.Resources.Textures[entry.Slot].IsValid)
                        {
                            entry.Resources.Textures[entry.Slot] = restoredGpu.Image;
                            reboundAny = true;
                        }
                    }
                }
                if (resolved != null)
                {
                    for (int i = 0; i < resolved.Count; i++)
                    {
                        _evictedHdrpLitAssetBindings.Remove(resolved[i]);
                    }
                }
            }

            if (_evictedMaterialStageAssetBindings.Count > 0)
            {
                List<EvictedMaterialAssetKey>? resolved = null;
                foreach (var kv in _evictedMaterialStageAssetBindings)
                {
                    var key = kv.Key;
                    if (!TryResolveResidentAssetTexture(in key, out var restoredGpu))
                    {
                        continue;
                    }

                    (resolved ??= new List<EvictedMaterialAssetKey>(4)).Add(key);
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var entry = list[i];
                        if (entry.Material.DenseSlot < _materialSlotHighWater
                            && ReferenceEquals(_denseMaterials[entry.Material.DenseSlot], entry.Material))
                        {
                            entry.StageTextures[entry.Index] = entry.StageTextures[entry.Index] with { StaticTexture = restoredGpu };
                            entry.Material.ShadowRevision = ++_shadowResourceRevision;
                            reboundAny = true;
                        }
                    }
                }
                if (resolved != null)
                {
                    for (int i = 0; i < resolved.Count; i++)
                    {
                        _evictedMaterialStageAssetBindings.Remove(resolved[i]);
                    }
                }
            }

            if (_evictedMaterialAlphaShadowAssetBindings.Count > 0)
            {
                List<EvictedMaterialAssetKey>? resolved = null;
                foreach (var kv in _evictedMaterialAlphaShadowAssetBindings)
                {
                    var key = kv.Key;
                    if (!TryResolveResidentAssetTexture(in key, out var restoredGpu))
                    {
                        continue;
                    }

                    (resolved ??= new List<EvictedMaterialAssetKey>(4)).Add(key);
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var mat = list[i];
                        if (mat.DenseSlot < _materialSlotHighWater && ReferenceEquals(_denseMaterials[mat.DenseSlot], mat))
                        {
                            mat.AlphaTestShadowBaseMap = restoredGpu;
                            mat.AlphaTestShadowMapEvicted = false;
                            _warnedPassErrors.Remove((mat.Key, "AlphaTestShadowEvicted"));
                            mat.ShadowRevision = ++_shadowResourceRevision;
                            reboundAny = true;
                        }
                    }
                }
                if (resolved != null)
                {
                    for (int i = 0; i < resolved.Count; i++)
                    {
                        _evictedMaterialAlphaShadowAssetBindings.Remove(resolved[i]);
                    }
                }
            }

            if (_evictedMaterialDictAssetBindings.Count > 0)
            {
                List<EvictedMaterialAssetKey>? resolved = null;
                foreach (var kv in _evictedMaterialDictAssetBindings)
                {
                    var key = kv.Key;
                    if (!TryResolveResidentAssetTexture(in key, out var restoredGpu))
                    {
                        continue;
                    }

                    (resolved ??= new List<EvictedMaterialAssetKey>(4)).Add(key);
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var entry = list[i];
                        if (entry.Material.DenseSlot < _materialSlotHighWater
                            && ReferenceEquals(_denseMaterials[entry.Material.DenseSlot], entry.Material))
                        {
                            entry.Material.Textures[entry.Name] = restoredGpu;
                            entry.Material.ShadowRevision = ++_shadowResourceRevision;
                            reboundAny = true;
                        }
                    }
                }
                if (resolved != null)
                {
                    for (int i = 0; i < resolved.Count; i++)
                    {
                        _evictedMaterialDictAssetBindings.Remove(resolved[i]);
                    }
                }
            }

            if (_evictedMaterialStageBindings.Count > 0)
            {
                List<SharedTextureKey>? resolved = null;
                foreach (var kv in _evictedMaterialStageBindings)
                {
                    if (!_sharedTextures.TryGetValue(kv.Key, out var restoredGpu) || !restoredGpu.Image.IsValid)
                    {
                        continue;
                    }

                    (resolved ??= new List<SharedTextureKey>(4)).Add(kv.Key);
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var entry = list[i];
                        if (entry.Material.DenseSlot < _materialSlotHighWater
                            && ReferenceEquals(_denseMaterials[entry.Material.DenseSlot], entry.Material))
                        {
                            entry.StageTextures[entry.Index] = entry.StageTextures[entry.Index] with { StaticTexture = restoredGpu };
                            entry.Material.ShadowRevision = ++_shadowResourceRevision;
                            reboundAny = true;
                        }
                    }
                }
                if (resolved != null)
                {
                    for (int i = 0; i < resolved.Count; i++)
                    {
                        _evictedMaterialStageBindings.Remove(resolved[i]);
                    }
                }
            }

            if (_evictedMaterialAlphaShadowBindings.Count > 0)
            {
                List<SharedTextureKey>? resolved = null;
                foreach (var kv in _evictedMaterialAlphaShadowBindings)
                {
                    if (!_sharedTextures.TryGetValue(kv.Key, out var restoredGpu) || !restoredGpu.Image.IsValid)
                    {
                        continue;
                    }

                    (resolved ??= new List<SharedTextureKey>(4)).Add(kv.Key);
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var mat = list[i];
                        if (mat.DenseSlot < _materialSlotHighWater && ReferenceEquals(_denseMaterials[mat.DenseSlot], mat))
                        {
                            mat.AlphaTestShadowBaseMap = restoredGpu;
                            mat.AlphaTestShadowMapEvicted = false;
                            _warnedPassErrors.Remove((mat.Key, "AlphaTestShadowEvicted"));
                            mat.ShadowRevision = ++_shadowResourceRevision;
                            reboundAny = true;
                        }
                    }
                }
                if (resolved != null)
                {
                    for (int i = 0; i < resolved.Count; i++)
                    {
                        _evictedMaterialAlphaShadowBindings.Remove(resolved[i]);
                    }
                }
            }

            if (_evictedMaterialDictBindings.Count > 0)
            {
                List<SharedTextureKey>? resolved = null;
                foreach (var kv in _evictedMaterialDictBindings)
                {
                    if (!_sharedTextures.TryGetValue(kv.Key, out var restoredGpu) || !restoredGpu.Image.IsValid)
                    {
                        continue;
                    }

                    (resolved ??= new List<SharedTextureKey>(4)).Add(kv.Key);
                    var list = kv.Value;
                    for (int i = 0; i < list.Count; i++)
                    {
                        var entry = list[i];
                        if (entry.Material.DenseSlot < _materialSlotHighWater
                            && ReferenceEquals(_denseMaterials[entry.Material.DenseSlot], entry.Material))
                        {
                            entry.Material.Textures[entry.Name] = restoredGpu;
                            entry.Material.ShadowRevision = ++_shadowResourceRevision;
                            reboundAny = true;
                        }
                    }
                }
                if (resolved != null)
                {
                    for (int i = 0; i < resolved.Count; i++)
                    {
                        _evictedMaterialDictBindings.Remove(resolved[i]);
                    }
                }
            }

            if (reboundAny)
            {
                _shadowResourceRevision++;
                InvalidateUnifiedDrawListCache();
                InvalidateGpuOcclusionHistory();
            }
        }

        private void UpdateEvictedFallbackTargetReferences(int slot, FallbackSceneMaterial previous, FallbackSceneMaterial replacement)
        {
            foreach (var list in _evictedFallbackTextureBindings.Values)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    if (list[i].Slot == slot && ReferenceEquals(list[i].TargetMaterial, previous))
                    {
                        list[i].TargetMaterial = replacement;
                    }
                }
            }
        }

        private void ClearTextureSourceRefCaches(TextureResidencyRecord record)
        {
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
        }

        private void EvictDistantTextures(
            IReadOnlySet<int> keepMeshKeys,
            IReadOnlySet<int> keepTextureKeys,
            long targetBytesToFree,
            ref long reclaimedBytes,
            out int evictedTextures,
            List<int>? evictedMaterialKeysOut = null)
        {
            evictedTextures = 0;
            bool hasTarget = targetBytesToFree > 0L;
            if (hasTarget && reclaimedBytes >= targetBytesToFree)
            {
                return;
            }

            var protectedIds = _activeTextureIdsScratch;
            protectedIds.Clear();
            CollectProtectedInternalTextureIds(protectedIds);

            HashSet<int>? cachedKeptMeshKeys = _unifiedCacheDrawCount > 0 ? new HashSet<int>() : null;
            for (int i = 0; i < _unifiedCacheDrawCount; i++)
            {
                ref readonly var cachedDraw = ref _unifiedCacheDraws[i];
                if (keepMeshKeys.Contains(cachedDraw.MeshKey))
                {
                    cachedKeptMeshKeys!.Add(cachedDraw.MeshKey);
                    if (cachedDraw.IsFallbackPbr)
                    {
                        if (TryGetFallbackMaterial(cachedDraw.MaterialKey, out var keptFb))
                        {
                            CollectFallbackMaterialTextureIds(keptFb, protectedIds);
                        }
                    }
                    else if (TryGetMaterial(cachedDraw.MaterialKey, out var keptMat))
                    {
                        CollectSceneMaterialTextureIds(keptMat, protectedIds);
                    }
                }
            }

            bool hasUnrenderedKeptMesh = false;
            foreach (int keptMeshKey in keepMeshKeys)
            {
                bool foundMeshMaterials = cachedKeptMeshKeys != null && cachedKeptMeshKeys.Contains(keptMeshKey);
                if (_lastRealMaterialsByMesh.TryGetValue(keptMeshKey, out var matKeys))
                {
                    foundMeshMaterials = true;
                    foreach (int matKey in matKeys)
                    {
                        if (TryGetMaterial(matKey, out var mat))
                        {
                            CollectSceneMaterialTextureIds(mat, protectedIds);
                        }
                    }
                }
                if (_lastFallbackMaterialsByMesh.TryGetValue(keptMeshKey, out var fbMatKeys))
                {
                    foundMeshMaterials = true;
                    foreach (int matKey in fbMatKeys)
                    {
                        if (TryGetFallbackMaterial(matKey, out var fb))
                        {
                            CollectFallbackMaterialTextureIds(fb, protectedIds);
                        }
                    }
                }
                if (!foundMeshMaterials)
                {
                    hasUnrenderedKeptMesh = true;
                }
            }

            if (hasUnrenderedKeptMesh)
            {
                return;
            }

            foreach (var kv in _fallbackSceneTextures)
            {
                if (keepTextureKeys.Contains(kv.Key.TextureIndex))
                {
                    AddTextureId(protectedIds, kv.Value.Image);
                }
            }

            var candidateKeys = new HashSet<SharedTextureKey>();
            var candidates = new List<(SharedTextureKey Key, long EstimatedBytes, GpuResidencySignals Signals)>();

            foreach (var kv in _fallbackSceneTextures)
            {
                if (keepTextureKeys.Contains(kv.Key.TextureIndex))
                {
                    continue;
                }

                var image = kv.Value.Image;
                if (!image.IsValid || protectedIds.Contains(image.Id))
                {
                    continue;
                }

                if (!_textureKeyByImageId.TryGetValue(image.Id, out var sharedKey) || !candidateKeys.Add(sharedKey))
                {
                    continue;
                }

                if (!_textureResidencyRecords.TryGetValue(sharedKey, out var record))
                {
                    continue;
                }

                if (record.ProtectedInternal || record.IsInternalResource || record.Signals.IsUsedBySelectedObject || record.Signals.ActiveOperationCount > 0)
                {
                    continue;
                }

                candidates.Add((sharedKey, record.EstimatedBytes, record.Signals));
            }

            foreach (var kv in _textureResidencyRecords)
            {
                var sharedKey = kv.Key;
                if (candidateKeys.Contains(sharedKey))
                {
                    continue;
                }

                var record = kv.Value;
                if (record.ProtectedInternal || record.IsInternalResource || record.Signals.IsUsedBySelectedObject || record.Signals.ActiveOperationCount > 0)
                {
                    continue;
                }

                if (!_sharedTextures.TryGetValue(sharedKey, out var gpu) || protectedIds.Contains(gpu.Image.Id))
                {
                    continue;
                }

                candidateKeys.Add(sharedKey);
                candidates.Add((sharedKey, record.EstimatedBytes, record.Signals));
            }

            if (candidates.Count == 0)
            {
                return;
            }

            candidates.Sort(static (left, right) =>
            {
                var ls = left.Signals;
                var rs = right.Signals;
                int cmp = GpuResidencyManager.ComparePriority(in ls, in rs);
                return cmp != 0 ? cmp : string.CompareOrdinal(left.Key.AssetCacheKey, right.Key.AssetCacheKey);
            });

            var manager = EnsureResidencyManager();
            HashSet<int>? evictedMaterialKeySet = evictedMaterialKeysOut != null
                ? new HashSet<int>(evictedMaterialKeysOut)
                : null;
            for (int i = 0; i < candidates.Count; i++)
            {
                if (hasTarget && reclaimedBytes >= targetBytesToFree)
                {
                    break;
                }

                var candidateKey = candidates[i].Key;
                if (!_sharedTextures.TryGetValue(candidateKey, out var gpu) || protectedIds.Contains(gpu.Image.Id))
                {
                    continue;
                }

                if (!_textureResidencyRecords.TryGetValue(candidateKey, out var record))
                {
                    continue;
                }

                _sharedTextures.Remove(candidateKey);
                _textureResidencyRecords.Remove(candidateKey);
                _textureKeyByImageId.Remove(gpu.Image.Id);
                _framePrevVisibleTextureKeys.Remove(candidateKey);
                RemoveActiveAssetKeyIfMatching(in candidateKey);
                ClearTextureSourceRefCaches(record);
                manager.Unregister(record.ResidencyKey);

                if (!string.IsNullOrEmpty(candidateKey.AssetCacheKey) && !HasOtherResidentStubVariant(in candidateKey))
                {
                    _residentTextureStubs.TryRemove((candidateKey.AssetCacheKey, candidateKey.Srgb, candidateKey.Dimension), out _);
                }

                DetachEvictedTextureReferences(gpu.Image, in candidateKey, trackForRebind: true, evictedMaterialKeysOut, evictedMaterialKeySet);
                ReleaseOrDeferTextureAndSampler(gpu.Image, gpu.Sampler);
                reclaimedBytes = SaturatingAddLong(reclaimedBytes, record.EstimatedBytes);
                evictedTextures++;
            }
        }

        private void ResetTextureResidencyState()
        {
            _textureResidencyRecords.Clear();
            _textureKeyByImageId.Clear();
            _activeAssetTextureKeys.Clear();
            _evictedFallbackTextureBindings.Clear();
            _evictedHdrpLitFallbackBindings.Clear();
            _evictedHdrpLitAssetBindings.Clear();
            _evictedMaterialStageAssetBindings.Clear();
            _evictedMaterialAlphaShadowAssetBindings.Clear();
            _evictedMaterialDictAssetBindings.Clear();
            _evictedMaterialStageBindings.Clear();
            _evictedMaterialAlphaShadowBindings.Clear();
            _evictedMaterialDictBindings.Clear();
            _deferredTextureReleases.Clear();
            _pendingTextureUpgrades.Clear();
            _vulkanBindlessPipelineInvalidatePending = false;
            _activeTextureIdsScratch.Clear();
            _framePrevVisibleMeshKeys.Clear();
            _frameActiveMeshMinDistSq.Clear();
            _frameActiveRealMatMinDistSq.Clear();
            _frameActiveFallbackMatMinDistSq.Clear();
            _lastRealMaterialsByMesh.Clear();
            _lastFallbackMaterialsByMesh.Clear();
            _frameActiveTextureMinDistSq.Clear();
            _framePrevVisibleTextureKeys.Clear();
            _frameCurrVisibleTextureKeys.Clear();
            _hasRenderedResidencyFrame = false;
        }

        private long EvictSharedTextureEntry(SharedTextureKey key)
        {
            if (_disposed)
            {
                return 0L;
            }

            if (!_textureResidencyRecords.TryGetValue(key, out var record)
                || record.ProtectedInternal
                || record.IsInternalResource
                || record.PinnedBySceneRef)
            {
                return 0L;
            }

            if (!_sharedTextures.TryGetValue(key, out var gpu))
            {
                _textureResidencyRecords.Remove(key);
                RemoveActiveAssetKeyIfMatching(in key);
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
            _textureKeyByImageId.Remove(gpu.Image.Id);
            _framePrevVisibleTextureKeys.Remove(key);
            RemoveActiveAssetKeyIfMatching(in key);
            ClearTextureSourceRefCaches(record);
            if (!string.IsNullOrEmpty(key.AssetCacheKey) && !HasOtherResidentStubVariant(in key))
            {
                _residentTextureStubs.TryRemove((key.AssetCacheKey, key.Srgb, key.Dimension), out _);
            }

            DetachEvictedTextureReferences(gpu.Image, in key, trackForRebind: true);
            ReleaseOrDeferTextureAndSampler(gpu.Image, gpu.Sampler);

            _shadowResourceRevision++;
            InvalidateUnifiedDrawListCache();
            InvalidateGpuOcclusionHistory();
            return record.EstimatedBytes;
        }

        private bool TryFindExistingAssetTextureKey(
            ShaderPreviewTexture texture,
            bool requestedGenerateMips,
            bool effectiveGenMips,
            out SharedTextureKey existingKey)
        {
            existingKey = default;
            if (string.IsNullOrEmpty(texture.AssetCacheKey))
            {
                return false;
            }

            var lookup = new ActiveAssetTextureKey(
                texture.AssetCacheKey,
                texture.Srgb,
                texture.Dimension,
                effectiveGenMips,
                texture.Filter,
                texture.Wrap,
                texture.EffectiveWrapV,
                texture.EffectiveWrapW,
                texture.Anisotropy,
                BitConverter.SingleToInt32Bits(texture.MipBias));
            if (_activeAssetTextureKeys.TryGetValue(lookup, out existingKey))
            {
                return true;
            }

            if (requestedGenerateMips && !effectiveGenMips
                && _activeAssetTextureKeys.TryGetValue(lookup with { GenerateMips = true }, out existingKey))
            {
                return true;
            }

            if (effectiveGenMips
                && _activeAssetTextureKeys.TryGetValue(lookup with { GenerateMips = false }, out existingKey))
            {
                return true;
            }

            return false;
        }

        private void ApplyTextureUpgrade(
            in SharedTextureKey previousKey,
            ShaderPreviewRenderer.GpuTexture oldGpu,
            in SharedTextureKey newKey,
            ShaderPreviewRenderer.GpuTexture newGpu,
            out bool preserveOldProtected,
            out bool preserveOldInternal,
            out bool preserveOldPinned,
            out GpuResidencySignals? preservedSignals)
        {
            preserveOldProtected = false;
            preserveOldInternal = false;
            preserveOldPinned = false;
            preservedSignals = null;

            ReplaceTextureReferences(oldGpu, newGpu, in previousKey, in newKey);

            _sharedTextures.Remove(previousKey);
            _textureKeyByImageId.Remove(oldGpu.Image.Id);
            _framePrevVisibleTextureKeys.Remove(previousKey);
            RemoveActiveAssetKeyIfMatching(in previousKey);
            if (_textureResidencyRecords.Remove(previousKey, out var oldRecord))
            {
                preserveOldProtected = oldRecord.ProtectedInternal;
                preserveOldInternal = oldRecord.IsInternalResource;
                preserveOldPinned = oldRecord.PinnedBySceneRef;
                preservedSignals = oldRecord.Signals;
                ClearTextureSourceRefCaches(oldRecord);
                EnsureResidencyManager().Unregister(oldRecord.ResidencyKey);
            }

            ReleaseOrDeferTextureAndSampler(oldGpu.Image, oldGpu.Sampler);
        }

        private void MergeUpgradedTextureResidencyMetadata(
            in SharedTextureKey newKey,
            bool preserveOldProtected,
            bool preserveOldInternal,
            bool preserveOldPinned,
            GpuResidencySignals? preservedSignals)
        {
            if (!_textureResidencyRecords.TryGetValue(newKey, out var upgradedRecord))
            {
                return;
            }

            bool upgradedProtection = preserveOldProtected && !upgradedRecord.ProtectedInternal;
            if (upgradedProtection)
            {
                upgradedRecord.ProtectedInternal = true;
            }
            if (preserveOldInternal && !upgradedRecord.IsInternalResource)
            {
                upgradedRecord.IsInternalResource = true;
            }
            if (preservedSignals is { } prevSignals)
            {
                var merged = prevSignals with
                {
                    LastUsedFrame = _residencyFrameCounter,
                    LastUsedTicks = Stopwatch.GetTimestamp(),
                    ActiveOperationCount = upgradedRecord.ProtectedInternal
                        ? Math.Max(1, prevSignals.ActiveOperationCount)
                        : prevSignals.ActiveOperationCount,
                    IsCurrentlyVisible = upgradedRecord.ProtectedInternal || prevSignals.IsCurrentlyVisible,
                    IsNeededForNextFrame = upgradedRecord.ProtectedInternal || prevSignals.IsNeededForNextFrame
                };
                upgradedRecord.Signals = merged;
                if (upgradedProtection)
                {
                    EnsureResidencyManager().RegisterOrUpdate(
                        upgradedRecord.ResidencyKey,
                        GpuMemoryCategory.Textures,
                        upgradedRecord.EstimatedBytes,
                        in merged,
                        evictCallback: null);
                }
                else
                {
                    EnsureResidencyManager().Touch(upgradedRecord.ResidencyKey, in merged);
                }
            }
            else if (upgradedProtection)
            {
                var protectedSignals = upgradedRecord.Signals with
                {
                    ActiveOperationCount = Math.Max(1, upgradedRecord.Signals.ActiveOperationCount),
                    IsCurrentlyVisible = true,
                    IsNeededForNextFrame = true
                };
                upgradedRecord.Signals = protectedSignals;
                EnsureResidencyManager().RegisterOrUpdate(
                    upgradedRecord.ResidencyKey,
                    GpuMemoryCategory.Textures,
                    upgradedRecord.EstimatedBytes,
                    in protectedSignals,
                    evictCallback: null);
            }
            if (preserveOldPinned && !upgradedRecord.PinnedBySceneRef && !upgradedRecord.ProtectedInternal)
            {
                EnsureResidencyManager().BeginActiveOperation(upgradedRecord.ResidencyKey);
                upgradedRecord.PinnedBySceneRef = true;
            }
        }

        private void DrainPendingTextureUpgrades()
        {
            if (_pendingTextureUpgrades.Count == 0)
            {
                return;
            }

            var pending = _pendingTextureUpgrades.ToArray();
            _pendingTextureUpgrades.Clear();
            bool upgradedAny = false;
            for (int i = 0; i < pending.Length; i++)
            {
                var (previousKey, newKey) = pending[i];
                if (previousKey == newKey
                    || !_sharedTextures.TryGetValue(previousKey, out var oldGpu)
                    || !_sharedTextures.TryGetValue(newKey, out var newGpu)
                    || IsReferencedByReadonlyEnvironmentEntry(oldGpu.Image))
                {
                    continue;
                }

                ApplyTextureUpgrade(
                    in previousKey,
                    oldGpu,
                    in newKey,
                    newGpu,
                    out bool preserveOldProtected,
                    out bool preserveOldInternal,
                    out bool preserveOldPinned,
                    out var preservedSignals);
                MergeUpgradedTextureResidencyMetadata(
                    in newKey,
                    preserveOldProtected,
                    preserveOldInternal,
                    preserveOldPinned,
                    preservedSignals);
                upgradedAny = true;
            }

            if (upgradedAny)
            {
                _shadowResourceRevision++;
                InvalidateUnifiedDrawListCache();
                InvalidateGpuOcclusionHistory();
            }
        }

        private static bool IsHigherQualityTexture(ShaderPreviewTexture incoming, in SharedTextureKey previousKey) =>
            incoming.Width > previousKey.Width
            || incoming.Height > previousKey.Height
            || incoming.MipCount > previousKey.MipCount
            || incoming.EffectivePixelByteLength > previousKey.PixelByteLength;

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
            bool isInternalName = !string.IsNullOrEmpty(name) && name.StartsWith("__", StringComparison.Ordinal);
            bool protectedInternal = isInternalName || string.IsNullOrEmpty(texture.AssetCacheKey);
            bool preserveOldProtected = false;
            bool preserveOldInternal = false;
            bool preserveOldPinned = false;
            GpuResidencySignals? preservedSignals = null;
            UploadedTextureRefEntry? refEntry = null;
            if (retainReferenceCache && _texturesByReference.TryGetValue(texture, out refEntry))
            {
                if (effectiveGenMips && refEntry.HasGenerateMips)
                {
                    if (_textureRefKeys.TryGetValue(texture, out var refKeys) && refKeys.HasGenerateMips)
                    {
                        var hitKey = refKeys.GenerateMipsKey;
                        TrackSharedTextureResidency(in hitKey, texture, true, protectedInternal, isInternalName);
                    }
                    return refEntry.GenerateMips;
                }
                if (!effectiveGenMips && refEntry.HasDirect)
                {
                    if (_textureRefKeys.TryGetValue(texture, out var refKeys) && refKeys.HasDirect)
                    {
                        var hitKey = refKeys.DirectKey;
                        TrackSharedTextureResidency(in hitKey, texture, false, protectedInternal, isInternalName);
                    }
                    return refEntry.Direct;
                }
            }

            var key = SharedTextureKey.Create(texture, effectiveGenMips);
            bool upgradedExisting = false;
            bool queuedPendingUpgrade = false;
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

                if (!texture.IsGpuResidentStub
                    && TryFindExistingAssetTextureKey(texture, generateMips, effectiveGenMips, out var previousKey)
                    && previousKey != key
                    && _sharedTextures.TryGetValue(previousKey, out var oldGpu)
                    && IsHigherQualityTexture(texture, in previousKey))
                {
                    if (IsReferencedByReadonlyEnvironmentEntry(oldGpu.Image))
                    {
                        _sharedTextures.Add(key, gpu);
                        _textureKeyByImageId[gpu.Image.Id] = key;
                    }
                    else if (_inAddMaterialDepth > 0)
                    {
                        queuedPendingUpgrade = true;
                        _sharedTextures.Add(key, gpu);
                        _textureKeyByImageId[gpu.Image.Id] = key;
                        _pendingTextureUpgrades.Add((previousKey, key));
                    }
                    else
                    {
                        upgradedExisting = true;
                        _sharedTextures.Add(key, gpu);
                        _textureKeyByImageId[gpu.Image.Id] = key;
                        ApplyTextureUpgrade(
                            in previousKey,
                            oldGpu,
                            in key,
                            gpu,
                            out preserveOldProtected,
                            out preserveOldInternal,
                            out preserveOldPinned,
                            out preservedSignals);
                        _shadowResourceRevision++;
                        InvalidateUnifiedDrawListCache();
                        InvalidateGpuOcclusionHistory();
                    }
                }
                else
                {
                    _sharedTextures.Add(key, gpu);
                    _textureKeyByImageId[gpu.Image.Id] = key;
                }
            }
            else if (gpu.Image.IsValid)
            {
                _textureKeyByImageId[gpu.Image.Id] = key;
            }

            TrackSharedTextureResidency(
                in key,
                texture,
                effectiveGenMips,
                protectedInternal || preserveOldProtected,
                isInternalName || preserveOldInternal);
            if (upgradedExisting)
            {
                MergeUpgradedTextureResidencyMetadata(
                    in key,
                    preserveOldProtected,
                    preserveOldInternal,
                    preserveOldPinned,
                    preservedSignals);
            }

            if (!string.IsNullOrEmpty(texture.AssetCacheKey) && !texture.IsGpuResidentStub)
            {
                var assetLookup = CreateActiveAssetKey(in key);
                if (upgradedExisting
                    || queuedPendingUpgrade
                    || !_activeAssetTextureKeys.TryGetValue(assetLookup, out var activeAssetKey)
                    || !_sharedTextures.ContainsKey(activeAssetKey)
                    || IsHigherQualityTexture(texture, in activeAssetKey))
                {
                    _activeAssetTextureKeys[assetLookup] = key;
                }
            }

            if (!generateMips
                && !effectiveGenMips
                && retainReferenceCache
                && !string.IsNullOrEmpty(texture.AssetCacheKey)
                && !_disposed)
            {
                var stubKey = (texture.AssetCacheKey, texture.Srgb, texture.Dimension);
                if (upgradedExisting || queuedPendingUpgrade)
                {
                    if (!_residentTextureStubs.TryGetValue(stubKey, out var existingStub)
                        || texture.Width > existingStub.Width
                        || texture.Height > existingStub.Height
                        || texture.MipCount > existingStub.MipCount
                        || texture.EffectivePixelByteLength > existingStub.EffectivePixelByteLength)
                    {
                        _residentTextureStubs[stubKey] = texture.ToGpuResidentStub();
                    }
                }
                else if (!_residentTextureStubs.ContainsKey(stubKey))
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
