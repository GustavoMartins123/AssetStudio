#nullable enable
using System.Collections.Generic;
using System.Linq;
using AssetStudio.Avalonia.Services;
using AssetStudio.Indexing;
using Xunit;

namespace AssetStudio.Tests;

public sealed class HdrpLayeredLitTests
{
    [Fact]
    public void LayerMasksHeightsAndInfluenceSurviveSceneCache()
    {
        var properties = new Dictionary<string, float>
        {
            ["_LayerCount"] = 4,
            ["_UseMainLayerInfluence"] = 1,
            ["_UseHeightBasedBlend"] = 1,
            ["_HeightTransition"] = .017f,
            ["_HeightAmplitude2"] = .062f,
            ["_HeightCenter2"] = .63f,
            ["_InheritBaseColor3"] = .82f,
            ["_InheritBaseNormal3"] = .26f,
            ["_UVBlendMask"] = 4,
            ["_TexWorldScaleBlendMask"] = .8f,
            ["_UVBase2"] = 5,
            ["_TexWorldScale2"] = 2.4f
        };
        var maps = new Dictionary<string, UnityTexEnv>();
        void Map(string name) => maps.Add(name,
            new UnityTexEnv(new PPtr<Texture>(0, maps.Count + 1, null!), new(1, 1), new(0, 0)));
        Map("_LayerMaskMap");
        Map("_LayerInfluenceMaskMap");
        for (int i = 0; i < 4; i++)
        {
            Map("_HeightMap" + i);
            if (i == 0) continue;
            Map("_BaseColorMap" + i);
            Map("_NormalMap" + i);
            Map("_MaskMap" + i);
        }

        var surface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "Layers", "HDRP/LayeredLit", new(), properties, maps, [], new(), 2000);
        var snapshot = UnifiedSingleAssetSceneBuilder.BuildMaterialSphereSnapshot(surface);
        var blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var restored = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "layered")!;
        var item = Assert.Single(Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(restored).Items);
        var lit = Assert.IsType<HdrpLitMaterial>(item.HdrpLit);
        Assert.True(lit.HeightBlend);
        Assert.True(lit.MainLayerInfluence);
        Assert.Equal(.017f, lit.HeightTransition);
        Assert.Equal(4, lit.LayerMaskMapping);
        Assert.Equal(.8f, lit.LayerMaskWorldScale);
        Assert.Equal(5, lit.Layers[2].Mapping);
        Assert.Equal(2.4f, lit.Layers[2].WorldScale);
        Assert.Equal(.062f, lit.Layers[2].HeightAmplitude);
        Assert.Equal(.63f, lit.Layers[2].HeightCenter);
        Assert.Equal(.82f, lit.Layers[3].InheritColor);
        Assert.Equal(.26f, lit.Layers[3].InheritNormal);
        Assert.Equal(Enumerable.Range(0, 15), lit.Maps.Select(map => map.Slot).Order());
        Assert.Equal(snapshot.Items[0].HdrpLit!.Maps, lit.Maps);
        Assert.All(lit.Maps, map => Assert.Equal(map.Property.StartsWith("_BaseColorMap"), map.Srgb));
        Assert.DoesNotContain(surface.UnsupportedFeatures, text => text.Contains("height blending"));
    }
}
