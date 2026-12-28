#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services.Pipelines;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Scene3DLoading;

internal sealed class Scene3DTerrainMaterialLoader
{
    internal static readonly ShaderPreviewTexture ImplicitSingleLayerControlMap = new(
        1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 0, 0, 0], 0, 1, 1, 0)
    {
        AssetCacheKey = "__terrain_single_layer_control_1x1"
    };

    private readonly record struct TerrainDataCacheKey(string FileName, string DiskPath, long PathId);

    private sealed class TerrainDataCacheKeyComparer : IEqualityComparer<TerrainDataCacheKey>
    {
        public static readonly TerrainDataCacheKeyComparer Instance = new();
        private static readonly StringComparison PathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        private static readonly StringComparer PathComparer = OperatingSystem.IsWindows()
            ? StringComparer.OrdinalIgnoreCase
            : StringComparer.Ordinal;

        public bool Equals(TerrainDataCacheKey x, TerrainDataCacheKey y) =>
            x.PathId == y.PathId
            && string.Equals(x.FileName, y.FileName, StringComparison.OrdinalIgnoreCase)
            && string.Equals(x.DiskPath, y.DiskPath, PathComparison);

        public int GetHashCode(TerrainDataCacheKey obj) =>
            HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.FileName ?? string.Empty),
                PathComparer.GetHashCode(obj.DiskPath ?? string.Empty),
                obj.PathId);
    }

    private sealed class TerrainDataCacheScopeHandle(Scene3DTerrainMaterialLoader owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.EndTerrainDataCacheScope();
            }
        }
    }

    private readonly AssetsManager _mainAssetsManager;
    private readonly AssetDiskPathResolver _diskPathResolver;
    private readonly EphemeralBundleStore _bundleStore;
    private readonly EphemeralObjectMaterializer _materializer;

    private readonly object _terrainDataCacheLock = new();
    private int _terrainDataCacheScopeDepth;
    private ConcurrentDictionary<TerrainDataCacheKey, TerrainData>? _terrainDataPassCache;
    private int _totalTerrainDataDecodeCount;

    public Scene3DTerrainMaterialLoader(
        AssetsManager mainAssetsManager,
        AssetDiskPathResolver diskPathResolver,
        EphemeralBundleStore bundleStore,
        EphemeralObjectMaterializer materializer)
    {
        _mainAssetsManager = mainAssetsManager;
        _diskPathResolver = diskPathResolver;
        _bundleStore = bundleStore;
        _materializer = materializer;
    }

    public int TotalTerrainDataDecodeCount => Volatile.Read(ref _totalTerrainDataDecodeCount);

    public IDisposable BeginTerrainDataCacheScope()
    {
        lock (_terrainDataCacheLock)
        {
            _terrainDataCacheScopeDepth++;
            _terrainDataPassCache ??= new ConcurrentDictionary<TerrainDataCacheKey, TerrainData>(TerrainDataCacheKeyComparer.Instance);
        }
        return new TerrainDataCacheScopeHandle(this);
    }

    public void ClearCache()
    {
        lock (_terrainDataCacheLock)
        {
            _terrainDataCacheScopeDepth = 0;
            _terrainDataPassCache?.Clear();
            _terrainDataPassCache = null;
        }
    }

    public bool TryGetCachedTerrainData(string fileName, string fullDiskPath, long pathId, out TerrainData? cached)
    {
        var passCache = Volatile.Read(ref _terrainDataCacheScopeDepth) > 0 ? _terrainDataPassCache : null;
        if (passCache != null
            && passCache.TryGetValue(new TerrainDataCacheKey(fileName, fullDiskPath, pathId), out var hit)
            && !hit.IsTruncated)
        {
            cached = hit;
            return true;
        }

        cached = null;
        return false;
    }

    public void RecordTerrainDataDecoded(string fileName, string fullDiskPath, long pathId, TerrainData data)
    {
        Interlocked.Increment(ref _totalTerrainDataDecodeCount);
        if (data.IsTruncated)
        {
            return;
        }

        var passCache = Volatile.Read(ref _terrainDataCacheScopeDepth) > 0 ? _terrainDataPassCache : null;
        passCache?.TryAdd(new TerrainDataCacheKey(fileName, fullDiskPath, pathId), data);
    }

    public TerrainData ReadTerrainData(string fileName, string? originalPath, long pathId, CancellationToken token)
    {
        string? diskPath = !string.IsNullOrWhiteSpace(originalPath) && File.Exists(originalPath)
            ? originalPath
            : _diskPathResolver.ResolveDiskPathForSerializedFileName(fileName);
        string normalizedDiskPath = !string.IsNullOrWhiteSpace(diskPath) && File.Exists(diskPath)
            ? Path.GetFullPath(diskPath)
            : string.Empty;
        string safeFileName = fileName ?? string.Empty;
        if (TryGetCachedTerrainData(safeFileName, normalizedDiskPath, pathId, out var cached) && cached != null)
        {
            return cached;
        }

        var data = !string.IsNullOrEmpty(normalizedDiskPath)
            ? _materializer.TryLoadObjectEphemerally<TerrainData>(fileName, pathId, ClassIDType.TerrainData, token, normalizedDiskPath)
            : EphemeralObjectMaterializer.TryGetObjectReadOnly<TerrainData>(_mainAssetsManager, fileName, pathId, ClassIDType.TerrainData, originalPath);
        if (data == null)
        {
            throw new InvalidDataException($"Cannot read TerrainData '{fileName}#{pathId}'.");
        }

        RecordTerrainDataDecoded(safeFileName, normalizedDiskPath, pathId, data);
        return data;
    }

    public TerrainData? TryReadTerrainDataEphemeral(string fileName, string? originalPath, long pathId, CancellationToken token)
    {
        if (_bundleStore.IsDisposed || token.IsCancellationRequested || string.IsNullOrWhiteSpace(fileName) || pathId == 0)
        {
            return null;
        }

        return _bundleStore.ExecuteUnderReadLock<TerrainData?>(() =>
        {
            if (token.IsCancellationRequested)
            {
                return null;
            }

            try
            {
                string effectiveFile = fileName;
                string? effectiveOriginalPath = !string.IsNullOrWhiteSpace(originalPath) ? originalPath : null;
                if (effectiveOriginalPath == null || !File.Exists(effectiveOriginalPath))
                {
                    if (_diskPathResolver.TryResolveIndexedOriginForAsset(fileName, pathId, ClassIDType.TerrainData, out var originSf, out var resolvedOriginPath))
                    {
                        if (!string.IsNullOrWhiteSpace(originSf))
                        {
                            effectiveFile = originSf;
                        }
                        if (!string.IsNullOrWhiteSpace(resolvedOriginPath))
                        {
                            effectiveOriginalPath = resolvedOriginPath;
                        }
                    }
                }

                return ReadTerrainData(effectiveFile, effectiveOriginalPath, pathId, token);
            }
            catch (OperationCanceledException)
            {
                return null;
            }
            catch (Exception ex)
            {
                Logger.Warning($"Failed to read ephemeral TerrainData '{fileName}#{pathId}' (path='{originalPath ?? string.Empty}'): {ex.Message}");
                return null;
            }
        }, disposedValue: null);
    }

    public (byte[] Bgra, int Width, int Height) ReadTerrainAlbedo(Scene3DUniqueMesh mesh, int maxSize, CancellationToken token)
    {
        var data = mesh.SourceTerrain ?? ReadTerrainData(mesh.MeshSourceFileName, mesh.MeshOriginalPath, mesh.MeshPathId, token);
        var layers = TerrainMeshConverter.ReadPaintLayers(data, (file, ptr) => ReadTerrainReference(file, ptr, ClassIDType.TerrainLayer, token));
        return TerrainMeshConverter.CompositePaint(data, layers, (file, ptr) => ReadTerrainReference(file, ptr, ClassIDType.Texture2D, token), maxSize, token);
    }

    public ShaderPreviewScene PrepareTerrainMaterial(
        Shader shader,
        Material material,
        Scene3DShaderPrepareOptions options,
        ShaderPreviewSceneCache cache,
        Func<Shader, Material?, Scene3DShaderPrepareOptions?, ShaderPreviewScene> prepare,
        CancellationToken token)
    {
        string shaderName = ShaderPreviewReader.ReadName(shader);
        bool hdrp = shaderName == HdrpTerrainLit.ShaderName;
        if (!hdrp && (options.ScenePipeline == RenderPipelineKind.Hdrp || !UsesStandardTerrainControlSplat(shader, cache)))
        {
            return prepare(shader, material, options);
        }

        var mesh = options.TerrainMesh!;
        var data = mesh.SourceTerrain ?? ReadTerrainData(mesh.MeshSourceFileName, mesh.MeshOriginalPath, mesh.MeshPathId, token);
        var layers = TerrainMeshConverter.ReadPaintLayers(data, (file, ptr) => ReadTerrainReference(file, ptr, ClassIDType.TerrainLayer, token));
        var controls = data.m_SplatDatabase.m_AlphaTextures;
        bool implicitSingleLayer = TerrainMeshConverter.ValidateControlMapsAndUseImplicitSingleLayer(data, layers);
        int groupCount = implicitSingleLayer ? 1 : controls.Count;

        var holesTexture = CreateHolesTexture(data);
        if (hdrp && layers.Length > HdrpTerrainLit.MaxLayersPerPass)
        {
            return PrepareCompositedHdrpTerrain(shader, material, options, prepare, data, layers, holesTexture, token);
        }

        int passControlLimit = hdrp ? groupCount : 1;
        var baseBindings = BindGroup(0, passControlLimit);
        var scene = prepare(shader, material, options with { TerrainLayers = baseBindings });
        if (hdrp || groupCount == 1)
        {
            return scene;
        }

        string? addName = shader.m_ParsedForm?.m_Dependencies.FirstOrDefault(d => d.from == "AddPassShader")?.to;
        if (string.IsNullOrEmpty(addName))
        {
            return TryPrepareBaseMapFallback(shader, material, options, prepare, scene, groupCount, token, baseBindings,
                $"Terrain shader '{scene.ShaderName}' does not declare an AddPassShader for {groupCount} layer groups");
        }

        var addShader = shader.m_Dependencies.Where(p => !p.IsNull)
            .Select(p => ReadTerrainReference(shader.assetsFile, p, ClassIDType.Shader, token))
            .FirstOrDefault(s => ShaderPreviewReader.ReadName(s) == addName);
        if (addShader == null)
        {
            return TryPrepareBaseMapFallback(shader, material, options, prepare, scene, groupCount, token, baseBindings,
                $"Terrain shader dependency '{addName}' could not be resolved for '{scene.ShaderName}'");
        }

        var addMaterial = CloneMaterialForShader(material, addShader);
        var draws = scene.Operations.ToList();
        var textures = new Dictionary<string, ShaderPreviewTexture>(scene.Textures, StringComparer.Ordinal);
        for (int group = 1; group < groupCount; group++)
        {
            var bindings = BindGroup(group, passControlLimit);
            ShaderPreviewScene extra;
            try
            {
                extra = prepare(addShader, addMaterial, options with { TerrainLayers = bindings });
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                Logger.Warning($"Terrain AddPassShader '{addName}' failed for layer group {group}: {ex.Message}");
                continue;
            }

            var sources = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, texture) in extra.Textures)
            {
                if (name == "_TerrainHolesTexture" || (!bindings.Textures.ContainsKey(name) && !IsLayerTexture(name)))
                {
                    textures.TryAdd(name, texture);
                    continue;
                }
                string source = $"Terrain/{group}/{name}";
                textures.Add(source, texture);
                sources.Add(name, source);
            }
            foreach (var op in extra.Operations)
            {
                if (op is not ShaderPreviewDraw draw)
                {
                    Logger.Warning($"Unsupported operation in terrain layer pass '{addName}' for layer group {group}.");
                    continue;
                }
                var values = new Dictionary<string, Vec4>(bindings.Values, StringComparer.Ordinal);
                if (draw.Values != null)
                {
                    foreach (var (name, value) in draw.Values)
                    {
                        values[name] = value;
                    }
                }
                draws.Add(draw with { IsTerrainLayerAddPass = true, Values = values, TextureSources = sources });
            }
        }
        return scene with { Operations = draws, Textures = textures };

        ShaderPreviewScene PrepareCompositedHdrpTerrain(
            Shader rootShader,
            Material rootMaterial,
            Scene3DShaderPrepareOptions rootOptions,
            Func<Shader, Material?, Scene3DShaderPrepareOptions?, ShaderPreviewScene> prepareFn,
            TerrainData terrainData,
            TerrainPaintLayer?[] terrainLayers,
            ShaderPreviewTexture? holes,
            CancellationToken ct)
        {
            var channels = TerrainMeshConverter.CompositePaintChannels(
                terrainData,
                terrainLayers,
                (file, ptr) => ReadTerrainReference(file, ptr, ClassIDType.Texture2D, ct),
                maxSize: int.MaxValue,
                compositeNormalMap: true,
                compositeMaskMap: true,
                token: ct);

            string keyPrefix = $"{terrainData.assetsFile?.fileName ?? string.Empty}:{terrainData.m_PathID}:{terrainLayers.Length}";
            var bindings = new Scene3DTerrainLayerBindings(1)
            {
                PassLayerCount = 1,
                PassGroupIndex = 0
            };
            var values = bindings.Values;
            if (holes != null)
            {
                bindings.Textures["_TerrainHolesTexture"] = holes;
                values["_TerrainHolesTexture_TexelSize"] = new(1f / holes.Width, 1f / holes.Height, holes.Width, holes.Height);
            }

            bindings.Textures["_Control0"] = ImplicitSingleLayerControlMap;
            values["_Control0_TexelSize"] = new(1f, 1f, 1f, 1f);

            var albedoRgba = ConvertTopDownBgraToBottomUpRgba(channels.AlbedoBgra, channels.Width, channels.Height);
            var albedoTexture = new ShaderPreviewTexture(
                channels.Width, channels.Height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, albedoRgba,
                Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0, Srgb: rootOptions.ProjectLinearColorSpace ?? true)
            {
                AssetCacheKey = $"__terrain_hdrp_composited_albedo:{keyPrefix}:{channels.Width}x{channels.Height}"
            };
            bindings.Textures["_Splat0"] = albedoTexture;

            values["_Splat0_ST"] = new(1f, 1f, 0f, 0f);
            values["_Metallic0"] = new(channels.AverageMetallic);
            values["_Smoothness0"] = new(channels.AverageSmoothness);
            values["_NormalScale0"] = new(1f);
            values["_SmoothnessFromDiffuseAlpha0"] = Vec4.Zero;
            values["_Specular0"] = Vec4.Zero;
            values["_SpecColor0"] = Vec4.Zero;
            values["_DiffuseRemapOffset0"] = Vec4.Zero;
            values["_DiffuseRemapScale0"] = Vec4.One;
            values["_MaskMapRemapOffset0"] = Vec4.Zero;
            values["_MaskMapRemapScale0"] = Vec4.One;

            ShaderPreviewTexture? normalTexture = null;
            if (channels.NormalBgra is { Length: > 0 } normalBgra)
            {
                var normalRgba = ConvertTopDownBgraToBottomUpRgba(normalBgra, channels.Width, channels.Height);
                normalTexture = new ShaderPreviewTexture(
                    channels.Width, channels.Height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, normalRgba,
                    Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0, Srgb: false)
                {
                    AssetCacheKey = $"__terrain_hdrp_composited_normal:{keyPrefix}:{channels.Width}x{channels.Height}"
                };
                bindings.Textures["_Normal0"] = normalTexture;
                bindings.HasNormals = true;
            }

            ShaderPreviewTexture? maskTexture = null;
            if (channels.MaskBgra is { Length: > 0 } maskBgra)
            {
                var maskRgba = ConvertTopDownBgraToBottomUpRgba(maskBgra, channels.Width, channels.Height);
                maskTexture = new ShaderPreviewTexture(
                    channels.Width, channels.Height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, maskRgba,
                    Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0, Srgb: false)
                {
                    AssetCacheKey = $"__terrain_hdrp_composited_mask:{keyPrefix}:{channels.Width}x{channels.Height}"
                };
                bindings.Textures["_Mask0"] = maskTexture;
                bindings.HasMasks = true;
                values["_LayerHasMask0"] = Vec4.One;
            }

            for (int slot = 1; slot < 4; slot++)
            {
                bindings.Textures[$"_Splat{slot}"] = albedoTexture;
                if (normalTexture != null) bindings.Textures[$"_Normal{slot}"] = normalTexture;
                if (maskTexture != null) bindings.Textures[$"_Mask{slot}"] = maskTexture;
            }

            HdrpTerrainLit.BindUnusedChannels(bindings);

            try
            {
                return prepareFn(rootShader, rootMaterial, rootOptions with { TerrainLayers = bindings });
            }
            catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException)
            {
                if (TryPrepareBaseMapShader(rootShader, rootMaterial, rootOptions, prepareFn, ct, bindings,
                        $"Composited HDRP terrain shader '{shaderName}' failed for {terrainLayers.Length} layers: {ex.Message}")
                    is { } fallbackScene)
                {
                    return fallbackScene;
                }

                throw;
            }
        }

        static byte[] ConvertTopDownBgraToBottomUpRgba(byte[] bgra, int width, int height)
        {
            int rowBytes = checked(width * 4);
            var rgba = new byte[checked(rowBytes * height)];
            for (int y = 0; y < height; y++)
            {
                int srcRow = (height - 1 - y) * rowBytes;
                int dstRow = y * rowBytes;
                for (int x = 0; x < rowBytes; x += 4)
                {
                    rgba[dstRow + x] = bgra[srcRow + x + 2];
                    rgba[dstRow + x + 1] = bgra[srcRow + x + 1];
                    rgba[dstRow + x + 2] = bgra[srcRow + x];
                    rgba[dstRow + x + 3] = bgra[srcRow + x + 3];
                }
            }
            return rgba;
        }

        static Material CloneMaterialForShader(Material source, Shader targetShader)
        {
            var clone = (Material)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Material));
            clone.assetsFile = source.assetsFile;
            clone.m_PathID = source.m_PathID;
            clone.type = ClassIDType.Material;
            clone.m_Name = source.m_Name;
            clone.version = source.version;
            clone.m_Shader = new PPtr<Shader>(0, targetShader.m_PathID, targetShader.assetsFile);
            clone.m_ValidKeywords = source.m_ValidKeywords;
            clone.m_InvalidKeywords = source.m_InvalidKeywords;
            clone.m_ModifiedSerializedProperties = [];
            clone.m_LockedProperties = [];
            clone.m_BuildTextureStacks = [];
            clone.m_EnableInstancingVariants = source.m_EnableInstancingVariants;
            clone.m_DoubleSidedGI = source.m_DoubleSidedGI;
            clone.m_LightmapFlags = source.m_LightmapFlags;
            clone.platform = source.platform;
            clone.disabledShaderPasses = source.disabledShaderPasses;
            clone.stringTagMap = source.stringTagMap;
            clone.m_CustomRenderQueue = source.m_CustomRenderQueue;
            clone.m_SavedProperties = source.m_SavedProperties;
            clone.m_Parent = source.m_Parent;
            return clone;
        }

        static string? TryReadShaderDependencyName(Shader shader)
        {
            if (!string.IsNullOrEmpty(shader.m_ParsedForm?.m_Name))
            {
                return shader.m_ParsedForm.m_Name;
            }
            try
            {
                return ShaderPreviewReader.ReadName(shader);
            }
            catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException)
            {
                return shader.m_Name;
            }
        }

        ShaderPreviewScene? TryPrepareBaseMapShader(
            Shader rootShader,
            Material rootMaterial,
            Scene3DShaderPrepareOptions rootOptions,
            Func<Shader, Material?, Scene3DShaderPrepareOptions?, ShaderPreviewScene> prepareFn,
            CancellationToken ct,
            Scene3DTerrainLayerBindings baseBindings,
            string reason)
        {
            string? baseMapName = rootShader.m_ParsedForm?.m_Dependencies.FirstOrDefault(d => d.from == "BaseMapShader")?.to;
            if (!string.IsNullOrEmpty(baseMapName))
            {
                var baseMapShader = rootShader.m_Dependencies.Where(p => !p.IsNull)
                    .Select(p => ReadTerrainReference(rootShader.assetsFile, p, ClassIDType.Shader, ct))
                    .FirstOrDefault(s => s != null && string.Equals(TryReadShaderDependencyName(s), baseMapName, StringComparison.Ordinal));
                if (baseMapShader != null)
                {
                    try
                    {
                        Logger.Warning($"{reason}; falling back to BaseMapShader '{baseMapName}'.");
                        return prepareFn(baseMapShader, CloneMaterialForShader(rootMaterial, baseMapShader), rootOptions with { TerrainLayers = baseBindings });
                    }
                    catch (Exception ex) when (ex is NotSupportedException or InvalidDataException or InvalidOperationException)
                    {
                        Logger.Warning($"Terrain BaseMapShader fallback '{baseMapName}' failed for '{TryReadShaderDependencyName(rootShader)}': {ex.Message}");
                    }
                }
            }

            return null;
        }

        ShaderPreviewScene TryPrepareBaseMapFallback(
            Shader rootShader,
            Material rootMaterial,
            Scene3DShaderPrepareOptions rootOptions,
            Func<Shader, Material?, Scene3DShaderPrepareOptions?, ShaderPreviewScene> prepareFn,
            ShaderPreviewScene primaryScene,
            int totalGroups,
            CancellationToken ct,
            Scene3DTerrainLayerBindings baseBindings,
            string reason)
        {
            if (TryPrepareBaseMapShader(rootShader, rootMaterial, rootOptions, prepareFn, ct, baseBindings, reason) is { } fallbackScene)
            {
                return fallbackScene;
            }

            Logger.Warning($"{reason}; rendering primary layer group only.");
            return primaryScene;
        }

        static ShaderPreviewTexture? CreateHolesTexture(TerrainData terrainData)
        {
            var hm = terrainData.m_Heightmap;
            if (hm?.m_Holes is not { Length: > 0 } holes)
            {
                return null;
            }
            int cellsX = hm.EffectiveWidth - 1;
            int cellsZ = hm.EffectiveHeight - 1;
            if (cellsX <= 0 || cellsZ <= 0 || holes.Length != (long)cellsX * cellsZ)
            {
                return null;
            }

            var pixels = new byte[checked(cellsX * cellsZ * 4)];
            for (int i = 0; i < holes.Length; i++)
            {
                byte v = holes[i] != 0 ? (byte)255 : (byte)0;
                int o = i * 4;
                pixels[o] = v;
                pixels[o + 1] = v;
                pixels[o + 2] = v;
                pixels[o + 3] = 255;
            }

            return new ShaderPreviewTexture(cellsX, cellsZ, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, pixels, 0, 1, 1, 0)
            {
                AssetCacheKey = $"__terrain_holes:{terrainData.assetsFile?.fileName ?? string.Empty}:{terrainData.m_PathID}"
            };
        }

        Scene3DTerrainLayerBindings BindGroup(int group, int passControlCount)
        {
            int passSlots = passControlCount * 4;
            int remainingLayers = Math.Max(0, layers.Length - group * 4);
            var bindings = new Scene3DTerrainLayerBindings(layers.Length)
            {
                PassLayerCount = Math.Min(passSlots, remainingLayers),
                PassGroupIndex = group
            };
            var values = bindings.Values;
            if (holesTexture != null)
            {
                bindings.Textures["_TerrainHolesTexture"] = holesTexture;
                values["_TerrainHolesTexture_TexelSize"] = new(1f / holesTexture.Width, 1f / holesTexture.Height, holesTexture.Width, holesTexture.Height);
            }
            for (int i = 0; i < passControlCount; i++)
            {
                string name = hdrp ? $"_Control{i}" : "_Control";
                var map = implicitSingleLayer
                    ? ImplicitSingleLayerControlMap
                    : ReadTexture(data.assetsFile, controls[group + i], linearSpace: false);
                bindings.Textures.Add(name, map);
                values[name + "_TexelSize"] = new(1f / map.Width, 1f / map.Height, map.Width, map.Height);
            }
            if (!hdrp)
            {
                values["_Control_ST"] = new(1, 1, 0, 0);
                values["_NumLayersCount"] = new(layers.Length);
            }
            var size = data.m_Heightmap?.TerrainSize ?? new Vector3(1f, 1f, 1f);
            for (int slot = 0; slot < passSlots && group * 4 + slot < layers.Length; slot++)
            {
                int layerIndex = group * 4 + slot;
                if (layers[layerIndex] is not { } layer)
                {
                    if (hdrp) throw new InvalidDataException($"Terrain '{data.m_Name}' has no TerrainLayer at index {layerIndex} (slot {slot}).");
                    continue;
                }
                TerrainMeshConverter.ValidateLayerTiling(data, layer, layerIndex);
                var tile = layer.TileSize;
                bool splatLinear = hdrp || (options.ProjectLinearColorSpace ?? options.UseUniversalPipeline);
                bindings.Textures[$"_Splat{slot}"] = ReadTexture(layer.File, layer.Diffuse, splatLinear);
                values[$"_Splat{slot}_ST"] = new(size.X / tile.X, size.Z / tile.Y, layer.TileOffset.X / tile.X, layer.TileOffset.Y / tile.Y);
                values[$"_Metallic{slot}"] = new(layer.Metallic);
                values[$"_Smoothness{slot}"] = new(layer.Smoothness);
                values[$"_NormalScale{slot}"] = new(layer.NormalScale);
                values[$"_SmoothnessFromDiffuseAlpha{slot}"] = new(layer.SmoothnessFromDiffuseAlpha ? 1f : 0f);
                var spec = new Vec4(layer.Specular.R, layer.Specular.G, layer.Specular.B, layer.Specular.A);
                values[$"_Specular{slot}"] = spec;
                values[$"_SpecColor{slot}"] = spec;
                values[$"_DiffuseRemapOffset{slot}"] = ToVector(layer.DiffuseMin);
                values[$"_DiffuseRemapScale{slot}"] = ToVector(layer.DiffuseMax - layer.DiffuseMin);
                values[$"_MaskMapRemapOffset{slot}"] = ToVector(layer.MaskMin);
                values[$"_MaskMapRemapScale{slot}"] = ToVector(layer.MaskMax - layer.MaskMin);
                if (layer.Normal is { IsNull: false } normal)
                {
                    bindings.Textures[$"_Normal{slot}"] = ReadTexture(layer.File, normal, linearSpace: false);
                    bindings.HasNormals = true;
                }
                if (layer.Mask is { IsNull: false } mask)
                {
                    bindings.Textures[$"_Mask{slot}"] = ReadTexture(layer.File, mask, linearSpace: false);
                    bindings.HasMasks = true;
                    values[$"_LayerHasMask{slot}"] = Vec4.One;
                }
            }
            if (hdrp) HdrpTerrainLit.BindUnusedChannels(bindings);
            return bindings;
        }

        ShaderPreviewTexture ReadTexture(SerializedFile file, PPtr<Texture2D> ptr, bool linearSpace) =>
            ShaderPreviewService.ReadTexture(ReadTerrainReference(file, ptr, ClassIDType.Texture2D, token),
                ShaderPreviewTextureDimension.Texture2D, linearSpace, cache);

        static Vec4 ToVector(Vector4 value) => new(value.X, value.Y, value.Z, value.W);
        static bool IsLayerTexture(string name) => name.Length > 1 && name[^1] is >= '0' and <= '7'
            && name[..^1] is "_Splat" or "_Normal" or "_Mask";
    }

    public static bool UsesStandardTerrainControlSplat(Shader shader, ShaderPreviewSceneCache cache)
    {
        if (shader.m_ParsedForm is { } parsed)
        {
            bool inspectedAny = false;
            if (parsed.m_PropInfo?.m_Props is { Length: > 0 } props)
            {
                inspectedAny = true;
                for (int i = 0; i < props.Length; i++)
                {
                    string propName = props[i].m_Name;
                    if (propName is "_Control" or "_Splat0")
                    {
                        return true;
                    }
                }
            }

            if (parsed.m_SubShaders is { Length: > 0 } subShaders)
            {
                inspectedAny = true;
                for (int s = 0; s < subShaders.Length; s++)
                {
                    var passes = subShaders[s].m_Passes;
                    if (passes == null) continue;
                    for (int p = 0; p < passes.Length; p++)
                    {
                        var names = passes[p].m_NameIndices;
                        if (names == null) continue;
                        for (int n = 0; n < names.Length; n++)
                        {
                            string key = names[n].Key;
                            if (key is "_Control" or "_Splat0")
                            {
                                return true;
                            }
                        }
                    }
                }
            }

            if (inspectedAny)
            {
                return false;
            }
        }

        if (shader.m_Script is { Length: > 0 })
        {
            var defaults = cache.GetOrAddReader(shader).TextureDefaults;
            return defaults.ContainsKey("_Control") || defaults.ContainsKey("_Splat0");
        }

        return true;
    }

    private void EndTerrainDataCacheScope()
    {
        lock (_terrainDataCacheLock)
        {
            if (_terrainDataCacheScopeDepth > 0)
            {
                _terrainDataCacheScopeDepth--;
            }
            if (_terrainDataCacheScopeDepth == 0)
            {
                _terrainDataPassCache?.Clear();
                _terrainDataPassCache = null;
            }
        }
    }

    private T ReadTerrainReference<T>(SerializedFile owner, PPtr<T> ptr, ClassIDType type, CancellationToken token)
        where T : AssetStudio.Object
    {
        token.ThrowIfCancellationRequested();
        if (ptr == null || ptr.IsNull)
        {
            throw new InvalidDataException($"Terrain reference to {type} is empty.");
        }

        var key = Scene3DStreamingSceneAssembler.ResolvePPtrRef(owner, ptr.m_FileID, ptr.m_PathID, _mainAssetsManager, type);
        string? path = key.OriginalPath ?? (key.IsValid ? _diskPathResolver.ResolveDiskPathForSerializedFileName(key.FileName) : null);
        var asset = File.Exists(path)
            ? _materializer.TryLoadObjectEphemerally<T>(key.FileName, key.PathId, type, token, path)
            : ptr.TryGetAssetsFile(out var file)
                ? EphemeralObjectMaterializer.TryMaterializeFromSerializedFileReadOnly<T>(file, ptr.m_PathID)
                : null;
        return asset ?? throw new InvalidDataException($"Terrain reference to {type} '{key.FileName}#{key.PathId}' could not be read.");
    }
}
