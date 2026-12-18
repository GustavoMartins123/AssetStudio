#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;

namespace AssetStudio.Tests;

public sealed class HdrpLitMaterialTests
{
    private static readonly Scene3DHdrpDiffusionProfile Skin = new(17, new(.8f, .4f, .2f),
        1, new(.8f, .4f, .2f), new(0, 8), 1, 1.4f, 0, 0);

    private static MaterialPbrPreviewPayload Material(HdrpLitFeature feature, bool enabled)
    {
        bool layered = feature == HdrpLitFeature.Layered;
        string suffix = layered ? "0" : "";
        var colors = new Dictionary<string, Color>
        {
            ["_BaseColor" + suffix] = new(.4f, .65f, .9f, 1)
        };
        var floats = new Dictionary<string, float>
        {
            ["_MaterialID"] = layered ? 1 : (float)feature,
            ["_Metallic" + suffix] = feature is HdrpLitFeature.Subsurface or HdrpLitFeature.Translucent ? 0 : .8f,
            ["_Smoothness" + suffix] = .65f,
            ["_Anisotropy"] = enabled ? .9f : 0,
            ["_IridescenceMask"] = enabled ? 1 : 0,
            ["_IridescenceThickness"] = .37f,
            ["_SubsurfaceMask"] = enabled ? 1 : 0,
            ["_TransmissionEnable"] = 0,
            ["_TransmissionMask"] = enabled ? 1 : 0,
            ["_Thickness"] = .1f,
            ["_DiffusionProfileHash"] = BitConverter.UInt32BitsToSingle(Skin.Hash)
        };
        var textures = new Dictionary<string, UnityTexEnv>();
        MaterialPbrTexturePayload[] maps = [];
        if (feature == HdrpLitFeature.Standard || layered)
        {
            string property = layered ? "_LayerMaskMap" : "_CoatMaskMap";
            textures.Add(property, new UnityTexEnv(new PPtr<Texture>(0, 1, null!), new(1, 1), new(0, 0)));
            maps = [new(1, 1, [enabled ? (byte)255 : (byte)0, 0, 0, 255])];
            if (layered)
            {
                floats["_LayerCount"] = 2;
                colors["_BaseColor1"] = new Color(.95f, .4f, .1f, 1);
            }
            else floats["_CoatMask"] = 1;
        }
        string shader = layered ? "HDRP/LayeredLit" : "HDRP/Lit";
        var surface = MaterialPbrApproximationResolver.ResolveFromMergedProperties(
            "Sample", shader, colors, floats, textures, [], new(), 2000);
        return new MaterialPbrPreviewPayload(surface)
        {
            HdrpMaps = maps,
            DiffusionProfile = feature is HdrpLitFeature.Subsurface or HdrpLitFeature.Translucent ? Skin : null
        };
    }

    [Theory]
    [InlineData(HdrpLitFeature.Standard)]
    [InlineData(HdrpLitFeature.Anisotropy)]
    [InlineData(HdrpLitFeature.Iridescence)]
    [InlineData(HdrpLitFeature.Subsurface)]
    [InlineData(HdrpLitFeature.Translucent)]
    [InlineData(HdrpLitFeature.Layered)]
    public void AdvancedMaterialSurvivesCacheAndAffectsSphere(HdrpLitFeature feature)
    {
        var payload = Material(feature, enabled: true);
        var snapshot = UnifiedSingleAssetSceneBuilder.BuildMaterialSphereSnapshot(payload.Surface,
            diffusionProfile: payload.DiffusionProfile);
        var blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var restored = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "advanced")!;
        var item = Assert.Single(Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(restored).Items);
        var lit = Assert.IsType<HdrpLitMaterial>(item.HdrpLit);
        Assert.Equal(feature, lit.Feature);
        Assert.Equal(payload.Surface.HdrpLit!.Layers, lit.Layers);
        Assert.Equal(snapshot.Items[0].HdrpLit!.Maps, lit.Maps);
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost()) return;

        var factory = new ShaderPreviewRendererFactory(getOverrideSetting: () => "dx11");
        byte[] Render(MaterialPbrPreviewPayload material)
        {
            var scene = HdrpLitPreview.CreateScene(material);
            using var renderer = factory.Create(scene);
            Assert.IsType<HdrpLitPreviewRenderer>(renderer);
            var result = renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None);
            Assert.Equal(ShaderPreviewService.RenderSize * ShaderPreviewService.RenderSize * 4, result.RgbaPixels.Length);
            return result.RgbaPixels;
        }
        var before = Render(Material(feature, enabled: false));
        var after = Render(payload);
        Assert.True(before.Zip(after).Count(pair => pair.First != pair.Second) > 100);
    }

    [Fact]
    public void MissingAdvancedInputsAreRejected()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost()) return;
        var missing = new MaterialPbrPreviewPayload(Material(HdrpLitFeature.Layered, true).Surface);
        Assert.Throws<InvalidOperationException>(() =>
            new HdrpLitPreviewRenderer(new(missing), new D3D11PreviewDevice()));
        var noProfile = new MaterialPbrPreviewPayload(Material(HdrpLitFeature.Subsurface, true).Surface);
        using var renderer = new HdrpLitPreviewRenderer(new(noProfile), new D3D11PreviewDevice());
        var error = Assert.Throws<InvalidOperationException>(() =>
            renderer.Render(ShaderPreviewCamera.Default, CancellationToken.None));
        Assert.Contains("diffusion profile", error.Message);
    }
}
