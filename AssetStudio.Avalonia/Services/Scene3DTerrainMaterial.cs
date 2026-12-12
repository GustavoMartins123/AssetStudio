using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed class Scene3DTerrainLayerBindings(int layerCount)
{
    internal int LayerCount { get; } = layerCount;
    internal Dictionary<string, ShaderPreviewTexture> Textures { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Vec4> Values { get; } = new(StringComparer.Ordinal);
    internal bool HasNormals { get; set; }
    internal bool HasMasks { get; set; }
}

internal sealed partial class Scene3DShaderAssetSession
{
    internal static readonly ShaderPreviewTexture ImplicitSingleLayerControlMap = new(
        1, 1, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, [255, 0, 0, 0], 0, 1, 1, 0)
    {
        AssetCacheKey = "__terrain_single_layer_control_1x1"
    };

    private T ReadTerrainReference<T>(SerializedFile owner, PPtr<T> ptr, ClassIDType type, CancellationToken token)
        where T : AssetStudio.Object
    {
        token.ThrowIfCancellationRequested();
        if (ptr == null || ptr.IsNull)
            throw new InvalidDataException($"Terrain reference to {type} is empty.");
        var key = Scene3DStreamingSceneAssembler.ResolvePPtrRef(owner, ptr.m_FileID, ptr.m_PathID, _mainAssetsManager, type);
        string? path = key.OriginalPath ?? (key.IsValid ? ResolveDiskPathForSerializedFileName(key.FileName) : null);
        var asset = File.Exists(path)
            ? TryLoadObjectEphemerally<T>(key.FileName, key.PathId, type, token, path)
            : ptr.TryGetAssetsFile(out var file) ? TryMaterializeFromSerializedFileReadOnly<T>(file, ptr.m_PathID) : null;
        return asset ?? throw new InvalidDataException($"Terrain reference to {type} '{key.FileName}#{key.PathId}' could not be read.");
    }

    internal (byte[] Bgra, int Width, int Height) ReadTerrainAlbedo(Scene3DUniqueMesh mesh, int maxSize, CancellationToken token)
    {
        var data = mesh.SourceTerrain ?? ReadTerrainData(mesh.MeshSourceFileName, mesh.MeshOriginalPath, mesh.MeshPathId, token);
        var layers = TerrainMeshConverter.ReadPaintLayers(data, (file, ptr) => ReadTerrainReference(file, ptr, ClassIDType.TerrainLayer, token));
        return TerrainMeshConverter.CompositePaint(data, layers, (file, ptr) => ReadTerrainReference(file, ptr, ClassIDType.Texture2D, token), maxSize, token);
    }

    internal ShaderPreviewScene PrepareTerrainMaterial(Shader shader, Material material, Scene3DShaderPrepareOptions options,
        ShaderPreviewSceneCache cache, Func<Shader, Material?, Scene3DShaderPrepareOptions?, ShaderPreviewScene> prepare,
        CancellationToken token)
    {
        string shaderName = ShaderPreviewReader.ReadName(shader);
        bool hdrp = shaderName == HdrpTerrainLit.ShaderName;
        if (!hdrp && (options.ScenePipeline == RenderPipelineKind.Hdrp || !UsesStandardTerrainControlSplat(shader, cache)))
            return prepare(shader, material, options);
        var mesh = options.TerrainMesh!;
        var data = mesh.SourceTerrain ?? ReadTerrainData(mesh.MeshSourceFileName, mesh.MeshOriginalPath, mesh.MeshPathId, token);
        var layers = TerrainMeshConverter.ReadPaintLayers(data, (file, ptr) => ReadTerrainReference(file, ptr, ClassIDType.TerrainLayer, token));
        var controls = data.m_SplatDatabase.m_AlphaTextures;
        bool implicitSingleLayer = TerrainMeshConverter.ValidateControlMapsAndUseImplicitSingleLayer(data, layers);
        int groupCount = implicitSingleLayer ? 1 : controls.Count;

        if (hdrp && layers.Length > 8)
            throw new NotSupportedException($"HDRP Terrain Lit supports at most eight layers. Terrain '{data.m_Name}' declares {layers.Length}.");
        var scene = prepare(shader, material, options with { TerrainLayers = BindGroup(0) });
        if (hdrp || groupCount == 1) return scene;
        string? addName = shader.m_ParsedForm?.m_Dependencies.FirstOrDefault(d => d.from == "AddPassShader")?.to;
        if (string.IsNullOrEmpty(addName))
            throw new NotSupportedException($"Terrain shader '{scene.ShaderName}' does not declare an additional layer pass.");
        var addShader = shader.m_Dependencies.Where(p => !p.IsNull)
            .Select(p => ReadTerrainReference(shader.assetsFile, p, ClassIDType.Shader, token))
            .FirstOrDefault(s => ShaderPreviewReader.ReadName(s) == addName)
            ?? throw new InvalidDataException($"Terrain shader dependency '{addName}' could not be resolved.");

        var draws = scene.Operations.ToList();
        var textures = new Dictionary<string, ShaderPreviewTexture>(scene.Textures, StringComparer.Ordinal);
        for (int group = 1; group < groupCount; group++)
        {
            var bindings = BindGroup(group);
            var extra = prepare(addShader, null, options with { TerrainLayers = bindings });
            var sources = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var (name, texture) in extra.Textures)
            {
                if (!bindings.Textures.ContainsKey(name) && !IsLayerTexture(name))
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
                    throw new NotSupportedException($"Unsupported operation in terrain layer pass '{addName}'.");
                var values = new Dictionary<string, Vec4>(bindings.Values, StringComparer.Ordinal);
                if (draw.Values != null)
                    foreach (var (name, value) in draw.Values) values[name] = value;
                draws.Add(draw with { IsTerrainLayerAddPass = true, Values = values, TextureSources = sources });
            }
        }
        return scene with { Operations = draws, Textures = textures };

        Scene3DTerrainLayerBindings BindGroup(int group)
        {
            var bindings = new Scene3DTerrainLayerBindings(layers.Length);
            var values = bindings.Values;
            int passControlCount = hdrp ? groupCount : 1;
            for (int i = 0; i < passControlCount; i++)
            {
                string name = hdrp ? $"_Control{i}" : "_Control";
                var map = implicitSingleLayer
                    ? ImplicitSingleLayerControlMap
                    : ReadTexture(data.assetsFile, controls[group + i], false);
                bindings.Textures.Add(name, map);
                values[name + "_TexelSize"] = new(1f / map.Width, 1f / map.Height, map.Width, map.Height);
            }
            if (!hdrp)
            {
                values["_Control_ST"] = new(1, 1, 0, 0);
                values["_NumLayersCount"] = new(layers.Length);
            }
            var size = data.m_Heightmap.TerrainSize;
            for (int slot = 0; slot < passControlCount * 4 && group * 4 + slot < layers.Length; slot++)
            {
                int layerIndex = group * 4 + slot;
                if (layers[layerIndex] is not { } layer)
                {
                    if (hdrp) throw new InvalidDataException($"Terrain '{data.m_Name}' has no TerrainLayer in slot {slot}.");
                    continue;
                }
                TerrainMeshConverter.ValidateLayerTiling(data, layer, layerIndex);
                var tile = layer.TileSize;
                bindings.Textures[$"_Splat{slot}"] = ReadTexture(layer.File, layer.Diffuse, hdrp || options.UseUniversalPipeline);
                values[$"_Splat{slot}_ST"] = new(size.X / tile.X, size.Z / tile.Y, layer.TileOffset.X / tile.X, layer.TileOffset.Y / tile.Y);
                values[$"_Metallic{slot}"] = new(layer.Metallic);
                values[$"_Smoothness{slot}"] = new(layer.Smoothness);
                values[$"_NormalScale{slot}"] = new(layer.NormalScale);
                values[$"_DiffuseRemapScale{slot}"] = ToVector(layer.DiffuseMax - layer.DiffuseMin);
                values[$"_MaskMapRemapOffset{slot}"] = ToVector(layer.MaskMin);
                values[$"_MaskMapRemapScale{slot}"] = ToVector(layer.MaskMax - layer.MaskMin);
                if (layer.Normal is { IsNull: false } normal)
                {
                    bindings.Textures[$"_Normal{slot}"] = ReadTexture(layer.File, normal, false);
                    bindings.HasNormals = true;
                }
                if (layer.Mask is { IsNull: false } mask)
                {
                    bindings.Textures[$"_Mask{slot}"] = ReadTexture(layer.File, mask, false);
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
        static bool IsLayerTexture(string name) => name.Length > 1 && name[^1] is >= '0' and <= '3'
            && name[..^1] is "_Splat" or "_Normal" or "_Mask";
    }

    internal static bool UsesStandardTerrainControlSplat(Shader shader, ShaderPreviewSceneCache cache)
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
                        return true;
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
                                return true;
                        }
                    }
                }
            }

            if (inspectedAny)
                return false;
        }

        if (shader.m_Script is { Length: > 0 })
        {
            var defaults = cache.GetOrAddReader(shader).TextureDefaults;
            return defaults.ContainsKey("_Control") || defaults.ContainsKey("_Splat0");
        }

        return true;
    }
}
