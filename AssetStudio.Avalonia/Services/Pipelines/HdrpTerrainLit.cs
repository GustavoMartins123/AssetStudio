using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.Dxbc;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal static class HdrpTerrainLit
{
    internal const string ShaderName = "HDRP/TerrainLit";
    internal const int MaxLayersPerPass = 8;
    private static readonly ShaderPreviewTexture Unpainted = SoftUniformDefaults.CreateSolid2D([0, 0, 0, 0]);
    private static readonly ShaderPreviewTexture FlatNormal = SoftUniformDefaults.CreateSolid2D([128, 128, 255, 255]);

    private static string? LayerFamily(ShaderPreviewTextureBinding binding)
    {
        if (binding.Dimension != ShaderPreviewTextureDimension.Texture2D || binding.IsMultiSampled ||
            binding.DescriptorSet != 0 || binding.Name.Length < 2 || binding.Name[^1] is < '0' or > '7')
            return null;
        return binding.Name.AsSpan(..^1) switch
        {
            "_Splat" => "_Splat",
            "_Normal" => "_Normal",
            "_Mask" => "_Mask",
            _ => null
        };
    }

    internal static ShaderPreviewDraw ShareLayerTextures(ShaderPreviewDraw draw,
        IReadOnlyDictionary<string, ShaderPreviewTexture> textures,
        IReadOnlyDictionary<int, (int Source, int Layer)>? arrays = null)
    {
        var pass = draw.Pass;
        var stage = pass.Fragment;
        var sources = new Dictionary<ShaderPreviewTexture, int>(ReferenceEqualityComparer.Instance);
        List<(int Slot, int Source, int Layer)>? pairs = null;
        foreach (var binding in stage.Textures)
        {
            if (arrays != null && arrays.TryGetValue(binding.Slot, out var entry))
            {
                (pairs ??= []).Add((binding.Slot, entry.Source, entry.Layer));
                continue;
            }
            if (LayerFamily(binding) == null || !textures.TryGetValue(draw.TextureSource(binding.Name), out var texture)) continue;
            if (sources.TryAdd(texture, binding.Slot)) continue;
            int source = sources[texture];
            if (source != binding.Slot) (pairs ??= []).Add((binding.Slot, source, -1));
        }
        if (pairs == null) return draw;
        var fragment = stage with { SharedTextures = new SharedTextureSlots(pairs) };
        return draw with { Pass = pass with { Fragment = fragment } };
    }

    internal readonly record struct LayerMap(string Name, string Family, int Slot, int Sampler, ShaderPreviewTexture Texture);

    internal static List<LayerMap> GetArrayCandidates(ShaderPreviewDraw draw, ShaderPreviewScene scene, HashSet<string> grabTextures)
    {
        var stage = draw.Pass.Fragment;
        var samplers = DxbcToGlslTranslator.GetArraySamplers(stage.Bytecode);
        var excluded = new HashSet<string>(StringComparer.Ordinal);
        foreach (var operation in scene.Operations)
            if (operation is ShaderPreviewDraw other)
                ExcludeOtherUses(other);
        ExcludeOtherUses(scene.HdrpDepthDraw);
        ExcludeOtherUses(scene.HdrpDecalBufferDepthDraw);
        ExcludeOtherUses(scene.HdrpDecalEmissiveDraw);
        ExcludeOtherUses(scene.HdrpDistortionDraw);
        ExcludeOtherUses(scene.ShadowCasterDraw);
        ExcludeOtherUses(scene.ForwardAddDraw);

        var maps = new List<LayerMap>();
        foreach (var binding in stage.Textures)
        {
            string name = draw.TextureSource(binding.Name);
            if (LayerFamily(binding) is not { } family || !samplers.TryGetValue(binding.Slot, out int sampler)
                || excluded.Contains(name) || scene.CameraTextures.Contains(name) || grabTextures.Contains(name)
                || !scene.Textures.TryGetValue(name, out var map) || string.IsNullOrEmpty(map.AssetCacheKey)
                || map.Dimension != ShaderPreviewTextureDimension.Texture2D || map.Comparison || map.ArraySize != 1
                || map.VolumeDepth > 1 || map.Format == PreviewTextureFormat.A8Unorm || PreviewTextureFormatInfo.IsDepthFormat(map.Format))
                continue;
            maps.Add(new(name, family, binding.Slot, sampler, map));
        }
        return maps;

        void ExcludeOtherUses(ShaderPreviewDraw? other)
        {
            if (other == null) return;
            foreach (var current in other.Stages)
                foreach (var binding in current.Textures)
                    if (!ReferenceEquals(draw, other) || !ReferenceEquals(current, stage)
                        || LayerFamily(binding) == null || !samplers.ContainsKey(binding.Slot))
                        excluded.Add(other.TextureSource(binding.Name));
            if (other.InstancedPass != null)
                foreach (var current in other.InstancedPass.Stages)
                    foreach (var binding in current.Textures)
                        excluded.Add(other.TextureSource(binding.Name));
        }
    }

    internal static void ConfigureKeywords(Scene3DTerrainLayerBindings layers, HashSet<string> keywords)
    {
        Set("_TERRAIN_8_LAYERS", layers.EffectivePassLayerCount > 4);
        Set("_NORMALMAP", layers.HasNormals);
        Set("_MASKMAP", layers.HasMasks);

        void Set(string keyword, bool enabled)
        {
            if (enabled) keywords.Add(keyword);
            else keywords.Remove(keyword);
        }
    }

    internal static void BindUnusedChannels(Scene3DTerrainLayerBindings layers)
    {
        int passCount = layers.EffectivePassLayerCount;
        int slots = passCount > 4 ? 8 : 4;
        int boundOffset = layers.PassGroupIndex * 4;
        int activeSlotsInPass = Math.Clamp(layers.LayerCount - boundOffset, 0, slots);
        for (int slot = 0; slot < slots; slot++)
        {
            if (slot >= activeSlotsInPass)
            {
                layers.Textures.TryAdd($"_Splat{slot}", Unpainted);
                layers.Values[$"_Splat{slot}_ST"] = new(1, 1, 0, 0);
                layers.Values[$"_DiffuseRemapOffset{slot}"] = Vec4.Zero;
                layers.Values[$"_DiffuseRemapScale{slot}"] = Vec4.Zero;
                layers.Values[$"_MaskMapRemapOffset{slot}"] = Vec4.Zero;
                layers.Values[$"_MaskMapRemapScale{slot}"] = Vec4.Zero;
                layers.Values[$"_Metallic{slot}"] = Vec4.Zero;
                layers.Values[$"_Smoothness{slot}"] = Vec4.Zero;
                layers.Values[$"_NormalScale{slot}"] = Vec4.Zero;
                layers.Values[$"_SmoothnessFromDiffuseAlpha{slot}"] = Vec4.Zero;
                layers.Values[$"_Specular{slot}"] = Vec4.Zero;
                layers.Values[$"_SpecColor{slot}"] = Vec4.Zero;
            }
            if (layers.HasNormals) layers.Textures.TryAdd($"_Normal{slot}", FlatNormal);
            if (layers.HasMasks)
            {
                layers.Textures.TryAdd($"_Mask{slot}", Unpainted);
                layers.Values.TryAdd($"_LayerHasMask{slot}", Vec4.Zero);
            }
        }
    }
}
