#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests;

public sealed class LiveMaterialPreviewTests
{
    [Fact]
    public void BuildFromMergedProperties_MapsPbrColorsFloatsUvDoubleSidedAndAlphaClip()
    {
        var colors = new Dictionary<string, Color>
        {
            ["_BaseColor"] = new Color(0.25f, 0.50f, 0.75f, 0.90f),
            ["_EmissionColor"] = new Color(2.0f, 0.5f, 0.25f, 1.0f)
        };
        var floats = new Dictionary<string, float>
        {
            ["_Metallic"] = 0.85f,
            ["_Smoothness"] = 0.80f,
            ["_BumpScale"] = 1.75f,
            ["_Cutoff"] = 0.35f,
            ["_Cull"] = 0f,
            ["_AlphaClip"] = 1f
        };
        var texEnvs = new Dictionary<string, UnityTexEnv>
        {
            ["_BaseMap"] = new UnityTexEnv(
                texture: null!,
                scale: new AssetStudio.Vector2(2.5f, 3.0f),
                offset: new AssetStudio.Vector2(0.15f, -0.25f))
        };
        var keywords = new HashSet<string> { "_ALPHATEST_ON", "_EMISSION" };

        var live = MaterialLivePreviewService.BuildFromMergedProperties(
            materialSourceFileName: "sharedassets0.assets",
            materialPathId: 4242,
            materialName: "MetalPanel",
            shaderName: "Universal Render Pipeline/Lit",
            colors: colors,
            floats: floats,
            texEnvs: texEnvs,
            keywords: keywords,
            tags: null,
            renderQueue: 2450);

        Assert.Equal("sharedassets0.assets", live.MaterialSourceFileName);
        Assert.Equal(4242, live.MaterialPathId);
        Assert.Equal("MetalPanel", live.MaterialName);
        Assert.Equal(0.25f, live.Tint.X, 3);
        Assert.Equal(0.50f, live.Tint.Y, 3);
        Assert.Equal(0.75f, live.Tint.Z, 3);
        Assert.Equal(0.90f, live.Tint.W, 3);
        Assert.Equal(0.85f, live.Metallic, 3);
        Assert.Equal(0.20f, live.Roughness, 3);
        Assert.Equal(1.75f, live.NormalScale, 3);
        Assert.Equal(0.35f, live.AlphaCutoff, 3);
        Assert.Equal(1, live.AlphaMode);
        Assert.True(live.IsDoubleSided);
        Assert.False(live.IsUnlit);
        Assert.False(live.IsToon);
        Assert.Equal(Scene3DShadingMode.PbrApproximation, live.ShadingMode);
        Assert.Equal(new System.Numerics.Vector3(2.0f, 0.5f, 0.25f), live.EmissionColor);
        Assert.Equal(new System.Numerics.Vector4(2.5f, 3.0f, 0.15f, -0.25f), live.UvScaleOffset);
        Assert.Equal(new System.Numerics.Vector2(2.5f, 3.0f), live.Surface.BaseColorScale);
        Assert.Equal(new System.Numerics.Vector2(0.15f, -0.25f), live.Surface.BaseColorOffset);
    }

    [Theory]
    [InlineData("Unlit/Texture")]
    [InlineData("Universal Render Pipeline/Unlit")]
    public void BuildFromMergedProperties_UnlitShader_SetsUnlitShadingMode(string shaderName)
    {
        var live = MaterialLivePreviewService.BuildFromMergedProperties(
            materialSourceFileName: "level0",
            materialPathId: 100,
            materialName: "SignMat",
            shaderName: shaderName,
            colors: new Dictionary<string, Color> { ["_Color"] = new Color(1f, 0.8f, 0.2f, 1f) },
            floats: new Dictionary<string, float>(),
            texEnvs: new Dictionary<string, UnityTexEnv>(),
            keywords: new HashSet<string>());

        Assert.True(live.IsUnlit);
        Assert.False(live.IsToon);
        Assert.Equal(Scene3DShadingMode.Unlit, live.ShadingMode);
        Assert.Equal(new System.Numerics.Vector4(1f, 1f, 0f, 0f), live.UvScaleOffset);
    }

    [Theory]
    [InlineData("Custom/StylizedToon")]
    [InlineData("VRM/MToon")]
    [InlineData("lilToon")]
    [InlineData("Custom/CelShaded")]
    public void BuildFromMergedProperties_ToonShader_DetectsToonShadingMode(string shaderName)
    {
        var live = MaterialLivePreviewService.BuildFromMergedProperties(
            materialSourceFileName: "level1",
            materialPathId: 200,
            materialName: "CharacterMat",
            shaderName: shaderName,
            colors: new Dictionary<string, Color> { ["_Color"] = new Color(0.9f, 0.7f, 0.6f, 1f) },
            floats: new Dictionary<string, float>(),
            texEnvs: new Dictionary<string, UnityTexEnv>(),
            keywords: new HashSet<string>());

        Assert.False(live.IsUnlit);
        Assert.True(live.IsToon);
        Assert.Equal(Scene3DShadingMode.ToonApproximation, live.ShadingMode);
    }

    [Fact]
    public void BuildFromMergedProperties_NonFiniteUvAndReplacedBaseTexture_SanitizesDefaultsAndPreservesRenderability()
    {
        var texEnvs = new Dictionary<string, UnityTexEnv>
        {
            ["_MainTex"] = new UnityTexEnv(
                texture: null!,
                scale: new AssetStudio.Vector2(float.NaN, 0f),
                offset: new AssetStudio.Vector2(float.PositiveInfinity, float.NegativeInfinity))
        };
        var replacement = new MaterialLiveTexturePayload(2, 2, new byte[16], HasAlpha: false);

        var live = MaterialLivePreviewService.BuildFromMergedProperties(
            materialSourceFileName: "assets.bin",
            materialPathId: 55,
            materialName: "CustomMat",
            shaderName: null,
            colors: new Dictionary<string, Color>(),
            floats: new Dictionary<string, float>(),
            texEnvs: texEnvs,
            keywords: new HashSet<string>(),
            baseMode: LiveTextureOverrideMode.Replace,
            baseTexture: replacement,
            maskMode: LiveTextureOverrideMode.Replace,
            maskTexture: replacement);

        Assert.Equal(new System.Numerics.Vector4(1f, 1f, 0f, 0f), live.UvScaleOffset);
        Assert.True(live.Surface.CanRenderVisualPreview);
        Assert.Equal(LiveTextureOverrideMode.Replace, live.BaseColorTextureMode);
        Assert.Same(replacement, live.BaseColorTexture);
        Assert.Equal(1, live.MaskPackingKind);
    }

    [Fact]
    public void MatchesSceneItem_HandlesPathIdFilenameBasenameEmptySourceAndNameFallback()
    {
        var item = new Scene3DRenderItem
        {
            MaterialPathId = 777,
            MaterialSourceFileName = "Data/sharedassets2.assets",
            MaterialName = "CrateWood"
        };

        var matchExactBasename = new MaterialLivePreviewOverride
        {
            MaterialPathId = 777,
            MaterialSourceFileName = @"other\dir\SHAREDASSETS2.ASSETS",
            MaterialName = "DifferentName"
        };
        Assert.True(MaterialLivePreviewService.MatchesSceneItem(item, matchExactBasename));

        var matchEmptySourceFile = new MaterialLivePreviewOverride
        {
            MaterialPathId = 777,
            MaterialSourceFileName = string.Empty,
            MaterialName = "DifferentName"
        };
        Assert.True(MaterialLivePreviewService.MatchesSceneItem(item, matchEmptySourceFile));

        var mismatchSourceFile = new MaterialLivePreviewOverride
        {
            MaterialPathId = 777,
            MaterialSourceFileName = "sharedassets9.assets",
            MaterialName = "CrateWood"
        };
        Assert.False(MaterialLivePreviewService.MatchesSceneItem(item, mismatchSourceFile));

        var mismatchPathId = new MaterialLivePreviewOverride
        {
            MaterialPathId = 778,
            MaterialSourceFileName = "sharedassets2.assets",
            MaterialName = "CrateWood"
        };
        Assert.False(MaterialLivePreviewService.MatchesSceneItem(item, mismatchPathId));

        var nameFallbackMatch = new MaterialLivePreviewOverride
        {
            MaterialPathId = 0,
            MaterialSourceFileName = "ignored.assets",
            MaterialName = "cratewood"
        };
        Assert.True(MaterialLivePreviewService.MatchesSceneItem(item, nameFallbackMatch));

        var nameFallbackMismatch = new MaterialLivePreviewOverride
        {
            MaterialPathId = 0,
            MaterialName = "OtherMat"
        };
        Assert.False(MaterialLivePreviewService.MatchesSceneItem(item, nameFallbackMismatch));

        var emptyNameFallback = new MaterialLivePreviewOverride
        {
            MaterialPathId = 0,
            MaterialName = "   "
        };
        Assert.False(MaterialLivePreviewService.MatchesSceneItem(item, emptyNameFallback));
        Assert.False(MaterialLivePreviewService.MatchesSceneItem(null, matchExactBasename));
        Assert.False(MaterialLivePreviewService.MatchesSceneItem(item, null));
    }

    [Fact]
    public void TryDecodeImageFileToLivePayload_AndThumbnail_DetectsAlphaDownscalesAndPreservesRgbaOrder()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "AssetStudio_LivePreviewTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);
        var alphaPngPath = Path.Combine(tempDir, "alpha_sample.png");
        var opaquePngPath = Path.Combine(tempDir, "opaque_sample.png");

        try
        {
            using (var alphaBmp = new SKBitmap(new SKImageInfo(160, 80, SKColorType.Bgra8888, SKAlphaType.Unpremul)))
            {
                alphaBmp.Erase(new SKColor(40, 120, 210, 255));
                alphaBmp.SetPixel(80, 40, new SKColor(250, 20, 10, 120));
                using var img = SKImage.FromBitmap(alphaBmp);
                using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                using var fs = File.Create(alphaPngPath);
                data.SaveTo(fs);
            }

            using (var opaqueBmp = new SKBitmap(new SKImageInfo(32, 16, SKColorType.Bgra8888, SKAlphaType.Unpremul)))
            {
                opaqueBmp.Erase(new SKColor(220, 90, 30, 255));
                using var img = SKImage.FromBitmap(opaqueBmp);
                using var data = img.Encode(SKEncodedImageFormat.Png, 100);
                using var fs = File.Create(opaquePngPath);
                data.SaveTo(fs);
            }

            var alphaPayload = MaterialLivePreviewService.TryDecodeImageFileToLivePayload(alphaPngPath, maxDimension: 64);
            Assert.NotNull(alphaPayload);
            Assert.Equal(64, alphaPayload!.Width);
            Assert.Equal(32, alphaPayload.Height);
            Assert.Equal(64 * 32 * 4, alphaPayload.RgbaBytes.Length);
            Assert.True(alphaPayload.HasAlpha);

            var opaquePayload = MaterialLivePreviewService.TryDecodeImageFileToLivePayload(opaquePngPath, maxDimension: 128);
            Assert.NotNull(opaquePayload);
            Assert.Equal(32, opaquePayload!.Width);
            Assert.Equal(16, opaquePayload.Height);
            Assert.False(opaquePayload.HasAlpha);
            Assert.Equal(220, opaquePayload.RgbaBytes[0]);
            Assert.Equal(90, opaquePayload.RgbaBytes[1]);
            Assert.Equal(30, opaquePayload.RgbaBytes[2]);
            Assert.Equal(255, opaquePayload.RgbaBytes[3]);

            var thumbBytes = MaterialLivePreviewService.TryEncodeImageFileToPngThumbnail(
                alphaPngPath,
                maxSize: 40,
                out int originalWidth,
                out int originalHeight);
            Assert.Equal(160, originalWidth);
            Assert.Equal(80, originalHeight);
            Assert.NotNull(thumbBytes);
            Assert.NotEmpty(thumbBytes!);

            using var decodedThumb = SKBitmap.Decode(thumbBytes);
            Assert.NotNull(decodedThumb);
            Assert.Equal(40, decodedThumb!.Width);
            Assert.Equal(20, decodedThumb.Height);

            Assert.Null(MaterialLivePreviewService.TryDecodeImageFileToLivePayload(Path.Combine(tempDir, "missing.png")));
            Assert.Null(MaterialLivePreviewService.TryEncodeImageFileToPngThumbnail(Path.Combine(tempDir, "missing.png"), out int missW, out int missH));
            Assert.Equal(0, missW);
            Assert.Equal(0, missH);
            Assert.Null(MaterialLivePreviewService.FromSkBitmap(null));
            Assert.Null(MaterialLivePreviewService.EncodeSkBitmapToPngThumbnail(null));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }
}
