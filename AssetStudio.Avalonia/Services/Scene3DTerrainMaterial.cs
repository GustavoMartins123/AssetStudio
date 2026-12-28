#nullable enable
using System;
using System.Collections.Generic;
using System.Threading;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed class Scene3DTerrainLayerBindings(int layerCount)
{
    internal int LayerCount { get; } = layerCount;
    internal int PassLayerCount { get; init; }
    internal int EffectivePassLayerCount => PassLayerCount > 0 ? PassLayerCount : LayerCount;
    internal int PassGroupIndex { get; init; }
    internal Dictionary<string, ShaderPreviewTexture> Textures { get; } = new(StringComparer.Ordinal);
    internal Dictionary<string, Vec4> Values { get; } = new(StringComparer.Ordinal);
    internal bool HasNormals { get; set; }
    internal bool HasMasks { get; set; }
}

internal sealed partial class Scene3DShaderAssetSession
{
    internal static readonly ShaderPreviewTexture ImplicitSingleLayerControlMap =
        Scene3DTerrainMaterialLoader.ImplicitSingleLayerControlMap;

    internal (byte[] Bgra, int Width, int Height) ReadTerrainAlbedo(
        Scene3DUniqueMesh mesh,
        int maxSize,
        CancellationToken token) =>
        _terrainLoader.ReadTerrainAlbedo(mesh, maxSize, token);

    internal ShaderPreviewScene PrepareTerrainMaterial(
        Shader shader,
        Material material,
        Scene3DShaderPrepareOptions options,
        ShaderPreviewSceneCache cache,
        Func<Shader, Material?, Scene3DShaderPrepareOptions?, ShaderPreviewScene> prepare,
        CancellationToken token) =>
        _terrainLoader.PrepareTerrainMaterial(shader, material, options, cache, prepare, token);

    internal static bool UsesStandardTerrainControlSplat(Shader shader, ShaderPreviewSceneCache cache) =>
        Scene3DTerrainMaterialLoader.UsesStandardTerrainControlSplat(shader, cache);
}
