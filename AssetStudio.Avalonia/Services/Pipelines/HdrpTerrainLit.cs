using System.Collections.Generic;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal static class HdrpTerrainLit
{
    internal const string ShaderName = "HDRP/TerrainLit";
    private static readonly ShaderPreviewTexture Unpainted = SoftUniformDefaults.CreateSolid2D([0, 0, 0, 0]);
    private static readonly ShaderPreviewTexture FlatNormal = SoftUniformDefaults.CreateSolid2D([128, 128, 255, 255]);

    internal static void ConfigureKeywords(Scene3DTerrainLayerBindings layers, HashSet<string> keywords)
    {
        Set("_TERRAIN_8_LAYERS", layers.LayerCount > 4);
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
        // TerrainLit declares groups of four. Unpainted channels have zero weight in the control map.
        int slots = layers.LayerCount > 4 ? 8 : 4;
        for (int slot = 0; slot < slots; slot++)
        {
            if (slot >= layers.LayerCount)
            {
                layers.Textures.Add($"_Splat{slot}", Unpainted);
                layers.Values[$"_Splat{slot}_ST"] = new(1, 1, 0, 0);
                layers.Values[$"_DiffuseRemapScale{slot}"] = Vec4.Zero;
                layers.Values[$"_MaskMapRemapOffset{slot}"] = Vec4.Zero;
                layers.Values[$"_MaskMapRemapScale{slot}"] = Vec4.Zero;
                layers.Values[$"_Metallic{slot}"] = Vec4.Zero;
                layers.Values[$"_Smoothness{slot}"] = Vec4.Zero;
                layers.Values[$"_NormalScale{slot}"] = Vec4.Zero;
            }
            // The keyword is shared by every layer. The optional normal and mask textures are per layer.
            if (layers.HasNormals) layers.Textures.TryAdd($"_Normal{slot}", FlatNormal);
            if (layers.HasMasks)
            {
                layers.Textures.TryAdd($"_Mask{slot}", Unpainted);
                layers.Values.TryAdd($"_LayerHasMask{slot}", Vec4.Zero);
            }
        }
    }
}
