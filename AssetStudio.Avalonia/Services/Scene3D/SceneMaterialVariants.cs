#nullable enable
using System;
using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services.Scene3D;

using Matrix4x4 = System.Numerics.Matrix4x4;
using Vector3 = System.Numerics.Vector3;

// A retired wave retains its own key space even while the renderer starts another scene.
internal sealed class SceneMaterialVariants
{
    private readonly ConcurrentDictionary<Scene3DRealMaterialVariantKey, int> _keys = new();
    private int _next;

    public int ReserveKey() => Interlocked.Increment(ref _next);

    public static bool IsSpriteFallbackRenderItem(Scene3DRenderItem item) =>
        item != null
        && item.MaterialPathId == 0
        && string.IsNullOrEmpty(item.MaterialSourceFileName)
        && string.Equals(item.MaterialName, "Sprite", StringComparison.Ordinal)
        && item.IsUnlit
        && item.IsDoubleSided;

    public bool TryGetRealMaterialKey(
        Scene3DRenderItem item,
        FrozenDictionary<int, Scene3DLightmapEntry> declaredLightmaps,
        bool uses2DRenderer,
        out int key,
        out bool isLightmapped,
        out bool hasDirLightmap,
        out bool hasShadowMask)
    {
        key = 0;
        isLightmapped = false;
        hasDirLightmap = false;
        hasShadowMask = false;
        if (IsSpriteFallbackRenderItem(item)) return false;
        if (item.MaterialPathId == 0 && item.GameObjectPathId == 0) return false;

        string materialFile = !string.IsNullOrWhiteSpace(item.MaterialSourceFileName)
            ? item.MaterialSourceFileName
            : item.SourceFileName;
        var baseKey = item.MaterialPathId != 0
            ? (string.IsNullOrEmpty(item.MaterialAssetId)
                ? Scene3DEditKey.Create(materialFile, item.MaterialPathId)
                : new Scene3DEditKey(item.MaterialAssetId, item.MaterialPathId))
            : Scene3DEditKey.Create($"renderer:{item.SourceFileName}:{item.MeshIndex}", item.GameObjectPathId);

        isLightmapped = declaredLightmaps.TryGetValue(item.LightmapIndex, out var lightmap);
        hasDirLightmap = lightmap?.DirLightmap.IsValid == true;
        hasShadowMask = lightmap?.ShadowMask.IsValid == true;

        var variantKey = new Scene3DRealMaterialVariantKey(baseKey, item.TerrainDataId, uses2DRenderer, isLightmapped, hasDirLightmap, hasShadowMask);
        key = _keys.GetOrAdd(variantKey, static (_, variants) => variants.ReserveKey(), this);
        return true;
    }

}
