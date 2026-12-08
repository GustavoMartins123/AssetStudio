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
    private T ReadTerrainReference<T>(SerializedFile owner, PPtr<T> ptr, ClassIDType type, CancellationToken token)
        where T : AssetStudio.Object
    {
        token.ThrowIfCancellationRequested();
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

    private ShaderPreviewScene PrepareTerrainMaterial(Shader shader, Material material, Scene3DShaderPrepareOptions options,
        ShaderPreviewSceneCache cache, Func<Shader, Material?, Scene3DShaderPrepareOptions?, ShaderPreviewScene> prepare,
        CancellationToken token)
    {
        var reader = cache.GetOrAddReader(shader);
        bool hdrp = reader.Name == HdrpTerrainLit.ShaderName;
        if (!hdrp && (options.ScenePipeline == RenderPipelineKind.Hdrp || !reader.TextureDefaults.ContainsKey("_Control")))
            return prepare(shader, material, options);
        var mesh = options.TerrainMesh!;
        var data = mesh.SourceTerrain ?? ReadTerrainData(mesh.MeshSourceFileName, mesh.MeshOriginalPath, mesh.MeshPathId, token);
        var layers = TerrainMeshConverter.ReadPaintLayers(data, (file, ptr) => ReadTerrainReference(file, ptr, ClassIDType.TerrainLayer, token));
        var controls = data.m_SplatDatabase.m_AlphaTextures;
        if (controls.Count == 0 || controls.Count != (layers.Length + 3) / 4)
            throw new InvalidDataException($"Terrain '{data.m_Name}' declares {layers.Length} layers and {controls.Count} control maps.");

        if (hdrp && layers.Length > 8)
            throw new NotSupportedException($"HDRP Terrain Lit supports at most eight layers. Terrain '{data.m_Name}' declares {layers.Length}.");
        var scene = prepare(shader, material, options with { TerrainLayers = BindGroup(0) });
        if (hdrp || controls.Count == 1) return scene;
        string? addName = shader.m_ParsedForm?.m_Dependencies.FirstOrDefault(d => d.from == "AddPassShader")?.to;
        if (string.IsNullOrEmpty(addName))
            throw new NotSupportedException($"Terrain shader '{scene.ShaderName}' does not declare an additional layer pass.");
        var addShader = shader.m_Dependencies.Where(p => !p.IsNull)
            .Select(p => ReadTerrainReference(shader.assetsFile, p, ClassIDType.Shader, token))
            .FirstOrDefault(s => ShaderPreviewReader.ReadName(s) == addName)
            ?? throw new InvalidDataException($"Terrain shader dependency '{addName}' could not be resolved.");

        var draws = scene.Operations.ToList();
        var textures = new Dictionary<string, ShaderPreviewTexture>(scene.Textures, StringComparer.Ordinal);
        for (int group = 1; group < controls.Count; group++)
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
            int groupCount = hdrp ? controls.Count : 1;
            for (int i = 0; i < groupCount; i++)
            {
                string name = hdrp ? $"_Control{i}" : "_Control";
                var map = ReadTexture(data.assetsFile, controls[group + i], false);
                bindings.Textures.Add(name, map);
                values[name + "_TexelSize"] = new(1f / map.Width, 1f / map.Height, map.Width, map.Height);
            }
            if (!hdrp)
            {
                values["_Control_ST"] = new(1, 1, 0, 0);
                values["_NumLayersCount"] = new(layers.Length);
            }
            var size = data.m_Heightmap.TerrainSize;
            for (int slot = 0; slot < groupCount * 4 && group * 4 + slot < layers.Length; slot++)
            {
                if (layers[group * 4 + slot] is not { } layer)
                {
                    if (hdrp) throw new InvalidDataException($"Terrain '{data.m_Name}' has no TerrainLayer in slot {slot}.");
                    continue;
                }
                var tile = layer.TileSize;
                if (!(tile.X > 0 && tile.Y > 0))
                    throw new InvalidDataException($"Invalid tile size on terrain '{data.m_Name}', layer {group * 4 + slot}.");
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
}
