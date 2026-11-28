#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using AssetStudio;
using AssetStudio.Avalonia;
using SkiaSharp;
using Xunit;

namespace AssetStudio.Tests
{
    /// <summary>
    /// Deterministic headless visual comparison and diagnostic tests covering URP, HDRP,
    /// Built-in, Shader Graph, Custom shaders, Shader default previews, and glTF export coherence.
    /// Runs cross-platform in CI without requiring a GPU or GUI window.
    /// </summary>
    public sealed class ShaderPreviewPbrCoverageTests
    {
        [Fact]
        public void UrpLit_OpaqueMetallicNormalAoEmission_PreservesChannelsPerturbsNormalsLightsShadowAndReproducesHash()
        {
            var mat = CreateSyntheticMaterial(
                "UrpLitHeroArmor",
                colors: new[]
                {
                    ("_BaseColor", new Color(0.72f, 0.54f, 0.36f, 1f)),
                    ("_EmissionColor", new Color(0.95f, 0.25f, 0.08f, 1f))
                },
                floats: new[]
                {
                    ("_Surface", 0f),
                    ("_Metallic", 0.85f),
                    ("_Smoothness", 0.78f),
                    ("_BumpScale", 1.25f),
                    ("_OcclusionStrength", 1.0f)
                },
                texSlots: new[] { "_BaseMap", "_BumpMap", "_MetallicGlossMap", "_OcclusionMap", "_EmissionMap" },
                keywords: new[] { "_EMISSION", "_NORMALMAP", "_METALLICSPECGLOSSMAP" });

            var surface = MaterialPbrApproximationResolver.Resolve(mat, "Universal Render Pipeline/Lit");
            Assert.True(surface.CanRenderVisualPreview);
            Assert.Equal(ShaderPreviewSubFamily.UrpLit, surface.SubFamily);
            Assert.Equal("URP Lit", surface.SubFamilyLabel);
            Assert.Equal(MaterialPbrWorkflow.MetallicRoughness, surface.Workflow);
            Assert.Equal(MaterialPbrAlphaMode.Opaque, surface.AlphaMode);
            Assert.Equal(MaskMapPackingKind.UnityMetallicAlphaSmoothness, surface.MaskPacking);
            Assert.Contains(surface.PreservedVisualChannels, c => c.Contains("baseColorMap", StringComparison.Ordinal));
            Assert.Contains(surface.PreservedVisualChannels, c => c.Contains("normalMap", StringComparison.Ordinal));
            Assert.Contains(surface.PreservedVisualChannels, c => c.Contains("metallicSmoothnessMap", StringComparison.Ordinal));
            Assert.Contains(surface.PreservedVisualChannels, c => c.Contains("occlusionMap", StringComparison.Ordinal));
            Assert.Contains(surface.PreservedVisualChannels, c => c.Contains("emissionMap", StringComparison.Ordinal));

            var diag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                surface,
                new[] { 6000, 3, 18 },
                isWindows: false,
                d3d11Rendered: false,
                isMaterialPreview: true);
            Assert.Equal(ShaderPreviewRenderMode.MaterialPbrApproximation, diag.RenderMode);
            Assert.Equal("PBR Approximation", diag.BadgeLabel);
            Assert.Contains("URP Lit", diag.BuildOverlayHeader(), StringComparison.Ordinal);

            var albedoTex = CreateCheckerTexture(64, 64, (220, 180, 140, 255), (150, 120, 95, 255));
            var bumpyNormalTex = CreateWavyNormalTexture(64, 64, amplitude: 0.75f);
            var flatNormalTex = PbrTextureImage.FromSolid(64, 64, 128, 128, 255, 255);
            var metalGlossTex = PbrTextureImage.FromSolid(64, 64, 220, 0, 0, 210);
            var aoTex = PbrTextureImage.FromSolid(64, 64, 210, 210, 210, 255);
            var emissionTex = PbrTextureImage.FromSolid(64, 64, 255, 255, 255, 255);

            var fullTextures = new MaterialPbrTextureSet
            {
                BaseColor = albedoTex,
                Normal = bumpyNormalTex,
                MaskOrMetallicRoughness = metalGlossTex,
                Occlusion = aoTex,
                Emission = emissionTex
            };

            // 1) Deterministic hash reproducibility across repeated renders
            var frame1 = MaterialPbrReferenceRenderer.RenderSphere(surface, fullTextures, size: 96);
            var frame2 = MaterialPbrReferenceRenderer.RenderSphere(surface, fullTextures, size: 96);
            var repeatDiff = MaterialPbrReferenceRenderer.CompareFrames(frame1, frame2);
            Assert.True(repeatDiff.AreBitIdentical);
            Assert.Equal(0.0, repeatDiff.Mae);
            Assert.Equal(double.PositiveInfinity, repeatDiff.PsnrDb);

            // 2) Normal perturbation measurably changes shading compared to a flat normal map
            var flatNormalFrame = MaterialPbrReferenceRenderer.RenderSphere(
                surface,
                new MaterialPbrTextureSet
                {
                    BaseColor = albedoTex,
                    Normal = flatNormalTex,
                    MaskOrMetallicRoughness = metalGlossTex,
                    Occlusion = aoTex,
                    Emission = emissionTex
                },
                size: 96);
            var normalDiff = MaterialPbrReferenceRenderer.CompareFrames(frame1, flatNormalFrame);
            Assert.True(normalDiff.Mae > 0.015, $"Expected wavy normal map to shift shading measurably (MAE={normalDiff.Mae:F4}).");
            Assert.True(normalDiff.ChangedPixelRatio > 0.20, $"Expected >20% pixels changed (ratio={normalDiff.ChangedPixelRatio:F4}).");

            // 3) Emission measurably brightens the shadowed hemisphere compared to zero emission
            var noEmissionMat = CreateSyntheticMaterial(
                "UrpLitNoEmission",
                colors: new[] { ("_BaseColor", new Color(0.72f, 0.54f, 0.36f, 1f)) },
                floats: new[] { ("_Surface", 0f), ("_Metallic", 0.85f), ("_Smoothness", 0.78f), ("_BumpScale", 1.25f) },
                texSlots: new[] { "_BaseMap", "_BumpMap", "_MetallicGlossMap", "_OcclusionMap" });
            var noEmissionSurface = MaterialPbrApproximationResolver.Resolve(noEmissionMat, "Universal Render Pipeline/Lit");
            var noEmissionFrame = MaterialPbrReferenceRenderer.RenderSphere(
                noEmissionSurface,
                new MaterialPbrTextureSet
                {
                    BaseColor = albedoTex,
                    Normal = bumpyNormalTex,
                    MaskOrMetallicRoughness = metalGlossTex,
                    Occlusion = aoTex
                },
                size: 96);
            Assert.True(
                frame1.ShadowHemisphereLuminance > noEmissionFrame.ShadowHemisphereLuminance + 0.15f,
                $"Expected emission to illuminate shadowed hemisphere ({frame1.ShadowHemisphereLuminance:F3} vs {noEmissionFrame.ShadowHemisphereLuminance:F3}).");
        }

        [Fact]
        public void UrpLit_SpecularWorkflowAndAlphaClipCutout_MapsSpecularAndClipsSilhouetteCoverage()
        {
            var cutoutMat = CreateSyntheticMaterial(
                "UrpSpecCutout",
                colors: new[]
                {
                    ("_BaseColor", new Color(0.55f, 0.80f, 0.38f, 1f)),
                    ("_SpecColor", new Color(0.65f, 0.65f, 0.65f, 1f))
                },
                floats: new[]
                {
                    ("_WorkflowMode", 0f), // Specular workflow
                    ("_Surface", 0f),
                    ("_AlphaClip", 1f),
                    ("_Cutoff", 0.5f),
                    ("_Smoothness", 0.72f),
                    ("_Cull", 2f)
                },
                texSlots: new[] { "_BaseMap", "_SpecGlossMap" },
                keywords: new[] { "_ALPHATEST_ON", "_SPECULAR_SETUP" });

            var cutoutSurface = MaterialPbrApproximationResolver.Resolve(cutoutMat, "Universal Render Pipeline/Lit");
            Assert.True(cutoutSurface.CanRenderVisualPreview);
            Assert.Equal(MaterialPbrWorkflow.SpecularGlossiness, cutoutSurface.Workflow);
            Assert.Equal(MaterialPbrAlphaMode.Mask, cutoutSurface.AlphaMode);
            Assert.Equal(MaskMapPackingKind.SpecularAlphaSmoothness, cutoutSurface.MaskPacking);
            Assert.Equal(0.5f, cutoutSurface.AlphaCutoff, 4);

            var opaqueMat = CreateSyntheticMaterial(
                "UrpSpecOpaque",
                colors: new[]
                {
                    ("_BaseColor", new Color(0.55f, 0.80f, 0.38f, 1f)),
                    ("_SpecColor", new Color(0.65f, 0.65f, 0.65f, 1f))
                },
                floats: new[] { ("_WorkflowMode", 0f), ("_Surface", 0f), ("_AlphaClip", 0f), ("_Smoothness", 0.72f) },
                texSlots: new[] { "_BaseMap", "_SpecGlossMap" });
            var opaqueSurface = MaterialPbrApproximationResolver.Resolve(opaqueMat, "Universal Render Pipeline/Lit");

            var stripedCutoutTex = CreateAlphaStripeCutoutTexture(64, 64);
            var specGlossTex = PbrTextureImage.FromSolid(64, 64, 190, 190, 190, 210);

            var cutoutFrame = MaterialPbrReferenceRenderer.RenderSphere(
                cutoutSurface,
                new MaterialPbrTextureSet { BaseColor = stripedCutoutTex, Specular = specGlossTex },
                size: 96);
            var opaqueFrame = MaterialPbrReferenceRenderer.RenderSphere(
                opaqueSurface,
                new MaterialPbrTextureSet { BaseColor = stripedCutoutTex, Specular = specGlossTex },
                size: 96);

            Assert.True(
                cutoutFrame.OpaquePixelCoverage < opaqueFrame.OpaquePixelCoverage * 0.65f,
                $"Expected AlphaClip cutout coverage ({cutoutFrame.OpaquePixelCoverage:F3}) to drop sharply vs opaque ({opaqueFrame.OpaquePixelCoverage:F3}).");
        }

        [Fact]
        public void UrpLit_UntexturedSolidMetallicSmooth_RendersVisualPbrApproximationInsteadOfBasicFallback()
        {
            var smoothMetalMat = CreateSyntheticMaterial(
                "UntexturedChrome",
                colors: new[] { ("_BaseColor", new Color(0.85f, 0.82f, 0.78f, 1f)) },
                floats: new[] { ("_Surface", 0f), ("_Metallic", 0.95f), ("_Smoothness", 0.92f) });

            var matteMetalMat = CreateSyntheticMaterial(
                "UntexturedBrushedMatte",
                colors: new[] { ("_BaseColor", new Color(0.85f, 0.82f, 0.78f, 1f)) },
                floats: new[] { ("_Surface", 0f), ("_Metallic", 0.95f), ("_Smoothness", 0.15f) });

            var smoothSurface = MaterialPbrApproximationResolver.Resolve(smoothMetalMat, "Universal Render Pipeline/Lit");
            var matteSurface = MaterialPbrApproximationResolver.Resolve(matteMetalMat, "Universal Render Pipeline/Lit");

            Assert.True(smoothSurface.CanRenderVisualPreview);
            Assert.False(smoothSurface.HasAnyResolvedTextureSlot);

            var diag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                smoothSurface,
                new[] { 2022, 3, 20 },
                isWindows: true,
                d3d11Rendered: false,
                isMaterialPreview: true);
            Assert.Equal(ShaderPreviewRenderMode.MaterialPbrApproximation, diag.RenderMode);
            Assert.Equal("PBR Approximation", diag.BadgeLabel);
            Assert.NotEqual(ShaderPreviewRenderMode.BasicFallback, diag.RenderMode);

            var smoothFrame = MaterialPbrReferenceRenderer.RenderSphere(smoothSurface, textures: null, size: 96);
            var matteFrame = MaterialPbrReferenceRenderer.RenderSphere(matteSurface, textures: null, size: 96);

            // Non-uniform lit sphere: lit hemisphere clearly brighter than shadowed hemisphere
            Assert.True(smoothFrame.LitHemisphereLuminance > smoothFrame.ShadowHemisphereLuminance + 0.05f);

            // Smooth metallic sphere exhibits a sharper, brighter specular peak than matte variant
            Assert.True(
                smoothFrame.MaxSphereLuminance > matteFrame.MaxSphereLuminance + 0.10f,
                $"Expected smooth metallic highlight peak ({smoothFrame.MaxSphereLuminance:F3}) to exceed matte ({matteFrame.MaxSphereLuminance:F3}).");

            var diff = MaterialPbrReferenceRenderer.CompareFrames(smoothFrame, matteFrame);
            Assert.True(diff.Mae > 0.02, $"Expected smooth vs matte untextured spheres to differ visibly (MAE={diff.Mae:F4}).");
        }

        [Fact]
        public void UrpSimpleLitAndUrpUnlit_DistinguishDirectionalShadingFromUnlitFlatResponse()
        {
            var unlitMat = CreateSyntheticMaterial(
                "UrpUnlitPanel",
                colors: new[] { ("_BaseColor", new Color(0.35f, 0.70f, 0.85f, 1f)) });
            var simpleLitMat = CreateSyntheticMaterial(
                "UrpSimpleLitPlastic",
                colors: new[]
                {
                    ("_BaseColor", new Color(0.35f, 0.70f, 0.85f, 1f)),
                    ("_SpecColor", new Color(0.45f, 0.45f, 0.45f, 1f))
                },
                floats: new[] { ("_Smoothness", 0.65f) });

            var unlitSurface = MaterialPbrApproximationResolver.Resolve(unlitMat, "Universal Render Pipeline/Unlit");
            var simpleLitSurface = MaterialPbrApproximationResolver.Resolve(simpleLitMat, "Universal Render Pipeline/Simple Lit");

            Assert.True(unlitSurface.IsUnlit);
            Assert.Equal(MaterialPbrWorkflow.Unlit, unlitSurface.Workflow);
            Assert.Equal(ShaderPreviewSubFamily.UrpUnlit, unlitSurface.SubFamily);

            Assert.False(simpleLitSurface.IsUnlit);
            Assert.Equal(ShaderPreviewSubFamily.UrpSimpleLit, simpleLitSurface.SubFamily);
            Assert.Equal(MaterialPbrWorkflow.SpecularGlossiness, simpleLitSurface.Workflow);

            var unlitFrame = MaterialPbrReferenceRenderer.RenderSphere(unlitSurface, size: 96);
            var simpleLitFrame = MaterialPbrReferenceRenderer.RenderSphere(simpleLitSurface, size: 96);

            // Unlit ignores directional light falloff -> lit hemisphere == shadow hemisphere luminance
            Assert.InRange(MathF.Abs(unlitFrame.LitHemisphereLuminance - unlitFrame.ShadowHemisphereLuminance), 0f, 0.005f);

            // Simple Lit reacts to directional lighting -> lit hemisphere significantly brighter than shadow
            Assert.True(
                simpleLitFrame.LitHemisphereLuminance > simpleLitFrame.ShadowHemisphereLuminance + 0.15f,
                $"Expected URP Simple Lit directional contrast ({simpleLitFrame.LitHemisphereLuminance:F3} vs {simpleLitFrame.ShadowHemisphereLuminance:F3}).");
        }

        [Fact]
        public void HdrpLit_PackedMaskMapNormalEmissiveAndCoatMask_EachChannelProducesMeasurableVisualEffect()
        {
            var baseMat = CreateSyntheticMaterial(
                "HdrpLitPanel",
                colors: new[] { ("_BaseColor", new Color(0.65f, 0.55f, 0.45f, 1f)) },
                floats: new[]
                {
                    ("_SurfaceType", 0f),
                    ("_SmoothnessRemapMin", 0.10f),
                    ("_SmoothnessRemapMax", 0.95f),
                    ("_AORemapMin", 0.0f),
                    ("_AORemapMax", 1.0f),
                    ("_NormalScale", 1.0f),
                    ("_CoatMask", 0.0f)
                },
                texSlots: new[] { "_BaseColorMap", "_MaskMap", "_NormalMap" });

            var surface = MaterialPbrApproximationResolver.Resolve(baseMat, "HDRP/Lit");
            Assert.True(surface.CanRenderVisualPreview);
            Assert.Equal(ShaderPreviewSubFamily.HdrpLit, surface.SubFamily);
            Assert.Equal(MaterialPbrWorkflow.HdrpMaskMap, surface.Workflow);
            Assert.Equal(MaskMapPackingKind.HdrpMaskMapRgba, surface.MaskPacking);
            Assert.Contains(surface.PreservedVisualChannels, c => c.Contains("hdrpMaskMap", StringComparison.Ordinal));

            var albedo = PbrTextureImage.FromSolid(64, 64, 180, 150, 125, 255);
            var flatNormal = PbrTextureImage.FromSolid(64, 64, 128, 128, 255, 255);

            // 1) G-channel Ambient Occlusion: AO=0.15 vs AO=1.0
            var maskHighAo = PbrTextureImage.FromSolid(64, 64, r: 20, g: 255, b: 0, a: 120);
            var maskLowAo = PbrTextureImage.FromSolid(64, 64, r: 20, g: 38, b: 0, a: 120);
            var highAoFrame = MaterialPbrReferenceRenderer.RenderSphere(
                surface,
                new MaterialPbrTextureSet { BaseColor = albedo, Normal = flatNormal, MaskOrMetallicRoughness = maskHighAo },
                size: 96);
            var lowAoFrame = MaterialPbrReferenceRenderer.RenderSphere(
                surface,
                new MaterialPbrTextureSet { BaseColor = albedo, Normal = flatNormal, MaskOrMetallicRoughness = maskLowAo },
                size: 96);
            Assert.True(
                lowAoFrame.ShadowHemisphereLuminance < highAoFrame.ShadowHemisphereLuminance - 0.04f,
                $"Expected HDRP _MaskMap G-channel AO to darken shadowed hemisphere ({lowAoFrame.ShadowHemisphereLuminance:F3} vs {highAoFrame.ShadowHemisphereLuminance:F3}).");

            // 2) R-channel Metallic: dielectric (R=0) vs metallic (R=245) shifts diffuse/specular balance visibly
            var maskMetallic = PbrTextureImage.FromSolid(64, 64, r: 245, g: 255, b: 0, a: 180);
            var maskDielectric = PbrTextureImage.FromSolid(64, 64, r: 0, g: 255, b: 0, a: 180);
            var metallicFrame = MaterialPbrReferenceRenderer.RenderSphere(
                surface,
                new MaterialPbrTextureSet { BaseColor = albedo, Normal = flatNormal, MaskOrMetallicRoughness = maskMetallic },
                size: 96);
            var dielectricFrame = MaterialPbrReferenceRenderer.RenderSphere(
                surface,
                new MaterialPbrTextureSet { BaseColor = albedo, Normal = flatNormal, MaskOrMetallicRoughness = maskDielectric },
                size: 96);
            var metalDiff = MaterialPbrReferenceRenderer.CompareFrames(metallicFrame, dielectricFrame);
            Assert.True(metalDiff.Mae > 0.02, $"Expected HDRP _MaskMap R-channel metallic shift (MAE={metalDiff.Mae:F4}).");

            // 3) A-channel Smoothness with _SmoothnessRemapMin/Max: glossy (A=240) vs rough (A=15) sharpens highlight
            var maskGlossy = PbrTextureImage.FromSolid(64, 64, r: 220, g: 255, b: 0, a: 240);
            var maskRough = PbrTextureImage.FromSolid(64, 64, r: 220, g: 255, b: 0, a: 15);
            var glossyFrame = MaterialPbrReferenceRenderer.RenderSphere(
                surface,
                new MaterialPbrTextureSet { BaseColor = albedo, Normal = flatNormal, MaskOrMetallicRoughness = maskGlossy },
                size: 96);
            var roughFrame = MaterialPbrReferenceRenderer.RenderSphere(
                surface,
                new MaterialPbrTextureSet { BaseColor = albedo, Normal = flatNormal, MaskOrMetallicRoughness = maskRough },
                size: 96);
            Assert.True(
                glossyFrame.MaxSphereLuminance > roughFrame.MaxSphereLuminance + 0.12f,
                $"Expected HDRP _MaskMap A-channel smoothness remap peak ({glossyFrame.MaxSphereLuminance:F3} vs {roughFrame.MaxSphereLuminance:F3}).");

            // 4) _CoatMask adds crisp clearcoat specular boost on a matte dielectric surface
            var matteDarkMat = CreateSyntheticMaterial(
                "HdrpMatteCoatBase",
                colors: new[] { ("_BaseColor", new Color(0.18f, 0.18f, 0.22f, 1f)) },
                floats: new[] { ("_SurfaceType", 0f), ("_Metallic", 0f), ("_Smoothness", 0.12f), ("_CoatMask", 0.0f) });
            var coatedDarkMat = CreateSyntheticMaterial(
                "HdrpMatteCoatActive",
                colors: new[] { ("_BaseColor", new Color(0.18f, 0.18f, 0.22f, 1f)) },
                floats: new[] { ("_SurfaceType", 0f), ("_Metallic", 0f), ("_Smoothness", 0.12f), ("_CoatMask", 1.0f) });
            var uncoatedSurface = MaterialPbrApproximationResolver.Resolve(matteDarkMat, "HDRP/Lit");
            var coatedSurface = MaterialPbrApproximationResolver.Resolve(coatedDarkMat, "HDRP/Lit");
            Assert.Equal(1.0f, coatedSurface.ClearCoat, 4);
            Assert.Contains("clearCoat", coatedSurface.PreservedVisualChannels);

            var uncoatedFrame = MaterialPbrReferenceRenderer.RenderSphere(uncoatedSurface, size: 96);
            var coatedFrame = MaterialPbrReferenceRenderer.RenderSphere(coatedSurface, size: 96);
            Assert.True(
                coatedFrame.MaxSphereLuminance > uncoatedFrame.MaxSphereLuminance + 0.10f,
                $"Expected HDRP _CoatMask clearcoat highlight boost ({coatedFrame.MaxSphereLuminance:F3} vs {uncoatedFrame.MaxSphereLuminance:F3}).");
        }

        [Fact]
        public void HdrpUnlitAndHdrpLitTransparent_MapUnlitColorAndBlendOverBackground()
        {
            var hdrpUnlitMat = CreateSyntheticMaterial(
                "HdrpUnlitSign",
                colors: new[] { ("_UnlitColor", new Color(0.90f, 0.45f, 0.15f, 1f)) });
            var unlitSurface = MaterialPbrApproximationResolver.Resolve(hdrpUnlitMat, "HDRP/Unlit");
            Assert.True(unlitSurface.CanRenderVisualPreview);
            Assert.True(unlitSurface.IsUnlit);
            Assert.Equal(ShaderPreviewSubFamily.HdrpUnlit, unlitSurface.SubFamily);
            Assert.Equal(0.90f, unlitSurface.BaseColor.X, 4);

            var unlitFrame = MaterialPbrReferenceRenderer.RenderSphere(unlitSurface, size: 96);
            Assert.InRange(MathF.Abs(unlitFrame.LitHemisphereLuminance - unlitFrame.ShadowHemisphereLuminance), 0f, 0.005f);

            var hdrpTransMat = CreateSyntheticMaterial(
                "HdrpGlassPane",
                colors: new[] { ("_BaseColor", new Color(0.95f, 0.15f, 0.15f, 0.35f)) },
                floats: new[] { ("_SurfaceType", 1f), ("_Smoothness", 0.85f) });
            var hdrpOpaqueMat = CreateSyntheticMaterial(
                "HdrpOpaqueRed",
                colors: new[] { ("_BaseColor", new Color(0.95f, 0.15f, 0.15f, 1.0f)) },
                floats: new[] { ("_SurfaceType", 0f), ("_Smoothness", 0.85f) });

            var transSurface = MaterialPbrApproximationResolver.Resolve(hdrpTransMat, "HDRP/Lit");
            var opaqueSurface = MaterialPbrApproximationResolver.Resolve(hdrpOpaqueMat, "HDRP/Lit");
            Assert.Equal(MaterialPbrAlphaMode.Blend, transSurface.AlphaMode);
            Assert.Equal(MaterialPbrAlphaMode.Opaque, opaqueSurface.AlphaMode);

            // Render over a bright blue background -> blended red sphere shifts significantly toward blue
            var blueBg = new System.Numerics.Vector3(0.05f, 0.25f, 0.95f);
            var transFrame = MaterialPbrReferenceRenderer.RenderSphere(transSurface, size: 96, backgroundRgb: blueBg);
            var opaqueFrame = MaterialPbrReferenceRenderer.RenderSphere(opaqueSurface, size: 96, backgroundRgb: blueBg);
            Assert.True(
                transFrame.AverageSphereRgb.Z > opaqueFrame.AverageSphereRgb.Z + 0.25f,
                $"Expected transparent HDRP sphere to blend with blue background (B={transFrame.AverageSphereRgb.Z:F3} vs opaque B={opaqueFrame.AverageSphereRgb.Z:F3}).");
        }

        [Theory]
        [InlineData("HDRP/LayeredLit", ShaderPreviewSubFamily.HdrpLayeredLit, "Multi-layer")]
        [InlineData("HDRP/Decal", ShaderPreviewSubFamily.HdrpDecal, "decal projection")]
        [InlineData("HDRP/Hair", ShaderPreviewSubFamily.HdrpHair, "hair")]
        [InlineData("HDRP/Fabric", ShaderPreviewSubFamily.HdrpFabric, "sheen")]
        public void HdrpSpecializedFamilies_RenderPrimaryLayerVisuallyAndDiagnoseUnsupportedFeatures(
            string shaderName,
            ShaderPreviewSubFamily expectedSubFamily,
            string expectedUnsupportedToken)
        {
            var mat = CreateSyntheticMaterial(
                $"Mat_{expectedSubFamily}",
                colors: new[] { ("_BaseColor", new Color(0.55f, 0.45f, 0.40f, 1f)) },
                floats: new[] { ("_Smoothness", 0.5f), ("_DiffusionProfileHash", 1234f) },
                texSlots: new[] { "_BaseColorMap", "_LayerMaskMap" });

            var surface = MaterialPbrApproximationResolver.Resolve(mat, shaderName);
            Assert.True(surface.CanRenderVisualPreview);
            Assert.Equal(expectedSubFamily, surface.SubFamily);
            Assert.NotEmpty(surface.ApproximatedFeatures);
            Assert.Contains(surface.UnsupportedFeatures, u => u.Contains(expectedUnsupportedToken, StringComparison.OrdinalIgnoreCase));
            Assert.Contains(surface.UnsupportedFeatures, u => u.Contains("Subsurface scattering", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("_LayerMaskMap", surface.UnmappedTextureSlots);

            var frame = MaterialPbrReferenceRenderer.RenderSphere(surface, size: 64);
            Assert.True(frame.OpaquePixelCoverage > 0.45f);
            Assert.True(frame.AverageSphereLuminance > 0.05f);
        }

        [Fact]
        public void ShaderGraphAndCustomPbrToonShaders_ResolveCustomAliasesAndRenderVisually()
        {
            var shaderGraphMat = CreateSyntheticMaterial(
                "GraphPropMat",
                colors: new[] { ("_TintColor", new Color(0.25f, 0.72f, 0.45f, 1f)) },
                floats: new[] { ("_Metallic", 0.35f), ("_Roughness", 0.25f) },
                texSlots: new[] { "_AlbedoMap", "_RoughnessMap", "_Normal" });

            var graphSurface = MaterialPbrApproximationResolver.Resolve(shaderGraphMat, "Shader Graphs/CustomSurface");
            Assert.True(graphSurface.CanRenderVisualPreview);
            Assert.Equal(ShaderPreviewSubFamily.ShaderGraph, graphSurface.SubFamily);
            Assert.Equal("_AlbedoMap", graphSurface.BaseColorSlot?.PropertyName);
            Assert.Equal("_RoughnessMap", graphSurface.MetallicRoughnessOrMaskSlot?.PropertyName);
            Assert.Equal(MaskMapPackingKind.SeparateRoughness, graphSurface.MaskPacking);
            Assert.Equal("_Normal", graphSurface.NormalSlot?.PropertyName);

            var graphDiag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                graphSurface,
                new[] { 6000, 0, 20 },
                isWindows: false,
                d3d11Rendered: false,
                isMaterialPreview: true);
            Assert.Equal(ShaderPreviewRenderMode.MaterialPbrApproximation, graphDiag.RenderMode);

            var toonMat = CreateSyntheticMaterial(
                "CustomToonCharacter",
                colors: new[]
                {
                    ("_MainColor", new Color(0.90f, 0.72f, 0.62f, 1f)),
                    ("_ShadeColor", new Color(0.55f, 0.38f, 0.42f, 1f))
                },
                texSlots: new[] { "_Albedo", "_ToonRamp" });

            var toonSurface = MaterialPbrApproximationResolver.Resolve(toonMat, "Custom/StylizedToon");
            Assert.True(toonSurface.CanRenderVisualPreview);
            Assert.Equal(ShaderPreviewSubFamily.CustomToon, toonSurface.SubFamily);
            Assert.Equal(MaterialPbrWorkflow.ToonApproximation, toonSurface.Workflow);
            Assert.Contains("_ToonRamp", toonSurface.UnmappedTextureSlots);

            var toonFrame = MaterialPbrReferenceRenderer.RenderSphere(toonSurface, size: 64);
            Assert.True(toonFrame.LitHemisphereLuminance > toonFrame.ShadowHemisphereLuminance + 0.05f);

            // Truly empty material with unresolved shader and no properties falls back cleanly to BasicFallback
            var emptyMat = CreateSyntheticMaterial("EmptyUnresolved");
            var emptySurface = MaterialPbrApproximationResolver.Resolve(emptyMat, shaderName: null);
            Assert.False(emptySurface.CanRenderVisualPreview);
            var emptyDiag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                emptySurface,
                new[] { 6000, 3, 18 },
                isWindows: true,
                d3d11Rendered: false,
                isMaterialPreview: true);
            Assert.Equal(ShaderPreviewRenderMode.BasicFallback, emptyDiag.RenderMode);
        }

        [Fact]
        public void ShaderAssetDefaultPreview_SurfaceShaderRendersVisualPbrWhileHiddenAndPropertylessFallbackToShaderLabText()
        {
            var urpSurfaceShader = CreateSyntheticShader(
                "Universal Render Pipeline/Lit",
                new[]
                {
                    CreateSerializedProp("_BaseColor", SerializedPropertyType.Color, 0.4f, 0.6f, 0.85f, 1f),
                    CreateSerializedProp("_Metallic", SerializedPropertyType.Range, 0.2f),
                    CreateSerializedProp("_Smoothness", SerializedPropertyType.Range, 0.7f),
                    CreateSerializedProp("_BaseMap", SerializedPropertyType.Texture)
                });

            var urpDefaultSurface = MaterialPbrApproximationResolver.ResolveFromShaderDefaults(urpSurfaceShader);
            Assert.True(urpDefaultSurface.CanRenderVisualPreview);
            Assert.True(urpDefaultSurface.IsFromShaderDefaults);
            Assert.Equal(ShaderPreviewSubFamily.UrpLit, urpDefaultSurface.SubFamily);
            Assert.Equal(0.4f, urpDefaultSurface.BaseColor.X, 4);
            Assert.Equal(0.7f, urpDefaultSurface.Smoothness, 4);

            var urpShaderDiag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                urpDefaultSurface,
                new[] { 6000, 3, 18 },
                isWindows: false,
                d3d11Rendered: false,
                isMaterialPreview: false);
            Assert.Equal(ShaderPreviewRenderMode.MaterialPbrApproximation, urpShaderDiag.RenderMode);
            Assert.Equal("PBR Approximation", urpShaderDiag.BadgeLabel);

            var frame = MaterialPbrReferenceRenderer.RenderSphere(urpDefaultSurface, size: 64);
            Assert.True(frame.OpaquePixelCoverage > 0.45f);
            Assert.True(frame.LitHemisphereLuminance > frame.ShadowHemisphereLuminance + 0.05f);

            // Hidden/utility blit shader must fall back to ShaderLabText
            var hiddenBlitShader = CreateSyntheticShader(
                "Hidden/Universal Render Pipeline/Blit",
                new[] { CreateSerializedProp("_BlitTexture", SerializedPropertyType.Texture) });
            var hiddenSurface = MaterialPbrApproximationResolver.ResolveFromShaderDefaults(hiddenBlitShader);
            Assert.False(hiddenSurface.CanRenderVisualPreview);
            Assert.Equal(MaterialPbrWorkflow.UnsupportedUtility, hiddenSurface.Workflow);
            var hiddenDiag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                hiddenSurface,
                new[] { 6000, 3, 18 },
                isWindows: true,
                d3d11Rendered: false,
                isMaterialPreview: false);
            Assert.Equal(ShaderPreviewRenderMode.ShaderLabText, hiddenDiag.RenderMode);

            // Propertyless shader must fall back to ShaderLabText
            var emptyShader = CreateSyntheticShader("Custom/EmptyShader", Array.Empty<SerializedProperty>());
            var emptySurface = MaterialPbrApproximationResolver.ResolveFromShaderDefaults(emptyShader);
            Assert.False(emptySurface.CanRenderVisualPreview);
            var emptyDiag = ShaderConversionClassifier.ClassifyPreviewFromSurface(
                emptySurface,
                new[] { 2022, 3, 15 },
                isWindows: false,
                d3d11Rendered: false,
                isMaterialPreview: false);
            Assert.Equal(ShaderPreviewRenderMode.ShaderLabText, emptyDiag.RenderMode);
        }

        [Fact]
        public void PreviewAndGltfExport_AgreeOnUrpHdrpAndCustomDiagnosticsAlphaModeAndMaskMapChannels()
        {
            var tempDir = Path.Combine(Path.GetTempPath(), $"AssetStudio_ShaderPbrCoherence_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);
            try
            {
                var albedoPng = CreateSolidPngBytes(4, 4, new SKColor(190, 150, 110, 200));
                var normalPng = CreateSolidPngBytes(4, 4, new SKColor(128, 128, 255, 255));
                // HDRP _MaskMap: R=210 (Metallic), G=110 (AO), B=0 (Detail), A=200 (Smoothness)
                var hdrpMaskPng = CreateSolidPngBytes(4, 4, new SKColor(210, 110, 0, 200));
                var emissivePng = CreateSolidPngBytes(4, 4, new SKColor(240, 120, 40, 255));

                // Build matching Unity Material objects for preview resolver
                var hdrpUnityMat = CreateSyntheticMaterial(
                    "HdrpLitAsset",
                    colors: new[]
                    {
                        ("_BaseColor", new Color(0.8f, 0.7f, 0.6f, 1f)),
                        ("_EmissiveColor", new Color(0.8f, 0.3f, 0.1f, 1f))
                    },
                    floats: new[]
                    {
                        ("_SurfaceType", 0f),
                        ("_AlphaCutoffEnable", 1f),
                        ("_AlphaCutoff", 0.4f),
                        ("_DoubleSidedEnable", 1f),
                        ("_CoatMask", 0.6f),
                        ("_NormalScale", 1.3f)
                    },
                    texSlots: new[] { "_BaseColorMap", "_MaskMap", "_NormalMap", "_EmissiveColorMap" });

                var urpUnityMat = CreateSyntheticMaterial(
                    "UrpComplexAsset",
                    colors: new[] { ("_BaseColor", new Color(0.3f, 0.6f, 0.9f, 0.65f)) },
                    floats: new[]
                    {
                        ("_Surface", 1f),
                        ("_Metallic", 0.5f),
                        ("_Smoothness", 0.8f),
                        ("_ClearCoatMask", 0.75f)
                    },
                    texSlots: new[] { "_BaseMap" });

                var hdrpPreviewSurface = MaterialPbrApproximationResolver.Resolve(hdrpUnityMat, "HDRP/Lit");
                var urpPreviewSurface = MaterialPbrApproximationResolver.Resolve(urpUnityMat, "Universal Render Pipeline/Complex Lit");

                var imported = new SyntheticModel
                {
                    RootFrame = new ImportedFrame { Name = "CoherenceRoot", LocalScale = new Vector3(1f, 1f, 1f) },
                    TextureList = new List<ImportedTexture>
                    {
                        new ImportedTexture(new MemoryStream(albedoPng), "albedo.png"),
                        new ImportedTexture(new MemoryStream(normalPng), "normal.png"),
                        new ImportedTexture(new MemoryStream(hdrpMaskPng), "hdrp_mask.png"),
                        new ImportedTexture(new MemoryStream(emissivePng), "emissive.png")
                    },
                    MaterialList = new List<ImportedMaterial>
                    {
                        new ImportedMaterial
                        {
                            Name = "HdrpLitAsset",
                            Diffuse = new Color(0.8f, 0.7f, 0.6f, 1f),
                            UnityShaderMetadata = new ImportedUnityShaderMetadata
                            {
                                ShaderName = "HDRP/Lit",
                                Classification = "Standard",
                                FloatProperties = new Dictionary<string, float>
                                {
                                    ["_SurfaceType"] = 0f,
                                    ["_AlphaCutoffEnable"] = 1f,
                                    ["_AlphaCutoff"] = 0.4f,
                                    ["_DoubleSidedEnable"] = 1f,
                                    ["_CoatMask"] = 0.6f,
                                    ["_NormalScale"] = 1.3f
                                },
                                ColorProperties = new Dictionary<string, float[]>
                                {
                                    ["_EmissiveColor"] = new[] { 0.8f, 0.3f, 0.1f, 1f }
                                },
                                TextureProperties = new Dictionary<string, string>
                                {
                                    ["_BaseColorMap"] = "albedo.png",
                                    ["_MaskMap"] = "hdrp_mask.png",
                                    ["_NormalMap"] = "normal.png",
                                    ["_EmissiveColorMap"] = "emissive.png"
                                }
                            }
                        },
                        new ImportedMaterial
                        {
                            Name = "UrpComplexAsset",
                            Diffuse = new Color(0.3f, 0.6f, 0.9f, 0.65f),
                            Metallic = 0.5f,
                            Smoothness = 0.8f,
                            UnityShaderMetadata = new ImportedUnityShaderMetadata
                            {
                                ShaderName = "Universal Render Pipeline/Complex Lit",
                                Classification = "Transparent",
                                FloatProperties = new Dictionary<string, float>
                                {
                                    ["_Surface"] = 1f,
                                    ["_ClearCoatMask"] = 0.75f
                                },
                                TextureProperties = new Dictionary<string, string>
                                {
                                    ["_BaseMap"] = "albedo.png"
                                }
                            }
                        }
                    }
                };

                var glbPath = Path.Combine(tempDir, "urp_hdrp_coherence.glb");
                var stats = ModelExporter.ExportGltfWithStats(glbPath, imported, binary: true);
                var validation = Gltf2StructuralValidator.ValidateGlbFile(glbPath);
                Assert.True(validation.IsValid, string.Join(Environment.NewLine, validation.Errors));

                // Verify HDRP coherence between Preview and glTF Export
                var hdrpExportDiag = Assert.Single(stats.MaterialDiagnostics, d => d.MaterialName == "HdrpLitAsset");
                Assert.Equal(MaterialConversionMode.PbrApproximation, hdrpExportDiag.Mode);
                Assert.Equal("MASK", hdrpExportDiag.AlphaMode);
                Assert.Equal(MaterialPbrAlphaMode.Mask, hdrpPreviewSurface.AlphaMode);
                Assert.Contains("baseColorTexture", hdrpExportDiag.PreservedChannels);
                Assert.Contains("metallicRoughnessTexture", hdrpExportDiag.PreservedChannels);
                Assert.Contains("occlusionTexture", hdrpExportDiag.PreservedChannels);
                Assert.Contains("normalTexture", hdrpExportDiag.PreservedChannels);
                Assert.Contains("emissiveTexture", hdrpExportDiag.PreservedChannels);
                Assert.Contains("hdrpMaskMap", hdrpExportDiag.PreservedChannels);
                Assert.Contains("doubleSided", hdrpExportDiag.PreservedChannels);
                Assert.True(hdrpPreviewSurface.IsDoubleSided);
                Assert.Empty(hdrpExportDiag.IgnoredTextureSlots);
                Assert.Contains(hdrpExportDiag.Approximations, a => a.Contains("HDRP", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(hdrpExportDiag.Approximations, a => a.Contains("ClearCoat", StringComparison.OrdinalIgnoreCase));

                // Verify URP Complex Lit coherence between Preview and glTF Export
                var urpExportDiag = Assert.Single(stats.MaterialDiagnostics, d => d.MaterialName == "UrpComplexAsset");
                Assert.Equal(MaterialConversionMode.PbrApproximation, urpExportDiag.Mode);
                Assert.Equal("BLEND", urpExportDiag.AlphaMode);
                Assert.Equal(MaterialPbrAlphaMode.Blend, urpPreviewSurface.AlphaMode);
                Assert.Contains(urpExportDiag.Approximations, a => a.Contains("URP Complex Lit", StringComparison.OrdinalIgnoreCase));
                Assert.Contains(urpExportDiag.Approximations, a => a.Contains("ClearCoat", StringComparison.OrdinalIgnoreCase));

                // Inspect exported GLB JSON directly to confirm HDRP _MaskMap produced both metallicRoughnessTexture and occlusionTexture
                Assert.True(Gltf2StructuralValidator.TryExtractGlbParts(File.ReadAllBytes(glbPath), out var json, out _));
                using var doc = JsonDocument.Parse(json);
                var glbHdrpMat = doc.RootElement.GetProperty("materials")[0];
                Assert.Equal("MASK", glbHdrpMat.GetProperty("alphaMode").GetString());
                Assert.Equal(0.4f, glbHdrpMat.GetProperty("alphaCutoff").GetSingle(), 4);
                Assert.True(glbHdrpMat.GetProperty("doubleSided").GetBoolean());
                Assert.True(glbHdrpMat.GetProperty("pbrMetallicRoughness").TryGetProperty("metallicRoughnessTexture", out _));
                Assert.True(glbHdrpMat.TryGetProperty("occlusionTexture", out _));
                Assert.True(glbHdrpMat.TryGetProperty("normalTexture", out _));
                Assert.Equal(1.3f, glbHdrpMat.GetProperty("normalTexture").GetProperty("scale").GetSingle(), 4);
                Assert.True(glbHdrpMat.TryGetProperty("emissiveTexture", out _));
            }
            finally
            {
                try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); } catch { }
            }
        }

        [Fact]
        public void MaterialPreviewBuilder_PopulatesMultiChannelPbrTexturesAndSurface()
        {
            var baseTex = CreateNamedTexture("Wall_BaseColor", 10);
            var normalTex = CreateNamedTexture("Wall_Normal", 11);
            var maskTex = CreateNamedTexture("Wall_MaskMap", 12);
            var emissiveTex = CreateNamedTexture("Wall_Emissive", 13);

            var mat = CreateSyntheticMaterial(
                "HdrpWallMat",
                colors: new[] { ("_BaseColor", new Color(0.8f, 0.8f, 0.8f, 1f)) },
                floats: new[] { ("_SurfaceType", 0f), ("_Smoothness", 0.6f) },
                texSlots: new[] { "_BaseColorMap", "_NormalMap", "_MaskMap", "_EmissiveColorMap" });

            var slots = new Dictionary<string, Texture2D?>(StringComparer.OrdinalIgnoreCase)
            {
                ["_BaseColorMap"] = baseTex,
                ["_NormalMap"] = normalTex,
                ["_MaskMap"] = maskTex,
                ["_EmissiveColorMap"] = emissiveTex
            };

            var builder = new MaterialPreviewBuilder(
                new AssetsManager(),
                m => m,
                (_, key) => slots.TryGetValue(key, out var t) ? t : null,
                _ => null);

            var previewData = builder.Build(mat);
            Assert.Same(baseTex, previewData.PreviewTexture);
            Assert.Same(normalTex, previewData.NormalTexture);
            Assert.Same(maskTex, previewData.MaskOrMetallicRoughnessTexture);
            Assert.Same(emissiveTex, previewData.EmissionTexture);
            Assert.NotNull(previewData.PbrSurface);
            Assert.True(previewData.PbrSurface!.CanRenderVisualPreview);
            Assert.Equal(MaskMapPackingKind.HdrpMaskMapRgba, previewData.PbrSurface.MaskPacking);
        }

        private static Material CreateSyntheticMaterial(
            string name,
            (string Key, Color Value)[]? colors = null,
            (string Key, float Value)[]? floats = null,
            string[]? texSlots = null,
            string[]? keywords = null)
        {
            var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
            mat.m_Name = name;
            mat.m_CustomRenderQueue = -1;
            mat.m_ValidKeywords = keywords ?? Array.Empty<string>();
            mat.stringTagMap = Array.Empty<KeyValuePair<string, string>>();

            var texList = new List<KeyValuePair<string, UnityTexEnv>>();
            if (texSlots != null)
            {
                long nextId = 100;
                foreach (var slot in texSlots)
                {
                    var ptr = new PPtr<Texture>(0, nextId++, null!);
                    texList.Add(new KeyValuePair<string, UnityTexEnv>(
                        slot,
                        new UnityTexEnv(ptr, new Vector2(1f, 1f), new Vector2(0f, 0f))));
                }
            }

            mat.m_SavedProperties = new UnityPropertySheet
            {
                m_Colors = colors?.Select(c => new KeyValuePair<string, Color>(c.Key, c.Value)).ToArray()
                    ?? Array.Empty<KeyValuePair<string, Color>>(),
                m_Floats = floats?.Select(f => new KeyValuePair<string, float>(f.Key, f.Value)).ToArray()
                    ?? Array.Empty<KeyValuePair<string, float>>(),
                m_Ints = Array.Empty<KeyValuePair<string, int>>(),
                m_TexEnvs = texList.ToArray()
            };
            return mat;
        }

        private static Shader CreateSyntheticShader(string shaderName, SerializedProperty[] props)
        {
            var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
            shader.m_Name = shaderName;
            shader.version = new[] { 6000, 3, 18, 1 };

            var parsed = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
            parsed.m_Name = shaderName;
            parsed.m_SubShaders = Array.Empty<SerializedSubShader>();
            var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
            propInfo.m_Props = props;
            parsed.m_PropInfo = propInfo;

            shader.m_ParsedForm = parsed;
            return shader;
        }

        private static SerializedProperty CreateSerializedProp(string name, SerializedPropertyType type, params float[] defValues)
        {
            var prop = (SerializedProperty)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperty));
            prop.m_Name = name;
            prop.m_Description = name;
            prop.m_Attributes = Array.Empty<string>();
            prop.m_Type = type;
            prop.m_Flags = 0;
            var def = new float[4];
            for (int i = 0; i < Math.Min(4, defValues.Length); i++)
            {
                def[i] = defValues[i];
            }
            prop.m_DefValue = def;
            return prop;
        }

        private static Texture2D CreateNamedTexture(string name, long pathId)
        {
            var tex = (Texture2D)RuntimeHelpers.GetUninitializedObject(typeof(Texture2D));
            tex.m_Name = name;
            tex.m_PathID = pathId;
            tex.m_Width = 64;
            tex.m_Height = 64;
            tex.m_TextureFormat = TextureFormat.RGBA32;
            return tex;
        }

        private static PbrTextureImage CreateCheckerTexture(
            int width,
            int height,
            (byte R, byte G, byte B, byte A) c0,
            (byte R, byte G, byte B, byte A) c1)
        {
            var data = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                for (int x = 0; x < width; x++)
                {
                    bool alt = (((x / 8) + (y / 8)) & 1) == 1;
                    var c = alt ? c1 : c0;
                    int off = (y * width + x) * 4;
                    data[off + 0] = c.R;
                    data[off + 1] = c.G;
                    data[off + 2] = c.B;
                    data[off + 3] = c.A;
                }
            }
            return new PbrTextureImage(width, height, data);
        }

        private static PbrTextureImage CreateWavyNormalTexture(int width, int height, float amplitude)
        {
            var data = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                float fy = (float)y / height * MathF.Tau * 4f;
                for (int x = 0; x < width; x++)
                {
                    float fx = (float)x / width * MathF.Tau * 4f;
                    float nx = MathF.Sin(fx) * amplitude;
                    float ny = MathF.Cos(fy) * amplitude;
                    float nz = MathF.Sqrt(Math.Max(0.05f, 1f - Math.Min(0.95f, nx * nx + ny * ny)));
                    int off = (y * width + x) * 4;
                    data[off + 0] = (byte)Math.Clamp((int)MathF.Round((nx * 0.5f + 0.5f) * 255f), 0, 255);
                    data[off + 1] = (byte)Math.Clamp((int)MathF.Round((ny * 0.5f + 0.5f) * 255f), 0, 255);
                    data[off + 2] = (byte)Math.Clamp((int)MathF.Round((nz * 0.5f + 0.5f) * 255f), 0, 255);
                    data[off + 3] = 255;
                }
            }
            return new PbrTextureImage(width, height, data);
        }

        private static PbrTextureImage CreateAlphaStripeCutoutTexture(int width, int height)
        {
            var data = new byte[width * height * 4];
            for (int y = 0; y < height; y++)
            {
                bool opaqueRow = ((y / 4) & 1) == 0;
                for (int x = 0; x < width; x++)
                {
                    bool opaqueCol = ((x / 4) & 1) == 0;
                    byte alpha = (opaqueRow && opaqueCol) ? (byte)255 : (byte)0;
                    int off = (y * width + x) * 4;
                    data[off + 0] = 160;
                    data[off + 1] = 210;
                    data[off + 2] = 110;
                    data[off + 3] = alpha;
                }
            }
            return new PbrTextureImage(width, height, data);
        }

        private static byte[] CreateSolidPngBytes(int width, int height, SKColor color)
        {
            using var bmp = new SKBitmap(width, height, SKColorType.Bgra8888, SKAlphaType.Unpremul);
            bmp.Erase(color);
            using var img = SKImage.FromBitmap(bmp);
            using var data = img.Encode(SKEncodedImageFormat.Png, 100);
            return data.ToArray();
        }

        private sealed class SyntheticModel : IImported
        {
            public ImportedFrame RootFrame { get; set; } = new ImportedFrame();
            public List<ImportedMesh> MeshList { get; set; } = new();
            public List<ImportedMaterial> MaterialList { get; set; } = new();
            public List<ImportedTexture> TextureList { get; set; } = new();
            public List<ImportedKeyframedAnimation> AnimationList { get; set; } = new();
            public List<ImportedMorph> MorphList { get; set; } = new();
            public List<ImportedCamera> CameraList { get; set; } = new();
            public List<ImportedLight> LightList { get; set; } = new();
        }
    }
}
