#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Microsoft.Data.Sqlite;
using Xunit;
using NMatrix = System.Numerics.Matrix4x4;
using NQuaternion = System.Numerics.Quaternion;
using NVector2 = System.Numerics.Vector2;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class UrpParityMetadataTests
{
    private const string UniversalNamespace = PlayerRenderPipelineSettings.UniversalNamespace;
    private const string VolumeNamespace = "UnityEngine.Rendering";
    private const string StrippedGraphics6000Hash = "B256A381CA4E71209D4957BC77A56694";
    private const string StrippedGraphics2022Hash = "3B625F7E2F02835439539045922904A4";
    private const string CustomOldTypeHashHex = "AABBCCDDEEFF00112233445566778899";

    // =========================================================================
    // 1. Stripped IL2CPP Decoders Across URP 10/12/14/17 & Variant Type Hashes
    // =========================================================================

    [Fact]
    public void StrippedUniversalPipelineAsset_DecodesVariantHashesAndUrp17DefaultProfile()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets", majorVersion: 6000, minorVersion: 0);
        var script = AddMonoScript(file, 1001L, UniversalNamespace, "UniversalRenderPipelineAsset");

        var asset = CreateStrippedUrpPipelineAsset(
            file,
            pathId: 2001L,
            scriptPathId: script.m_PathID,
            name: "URP-HighQuality-Variant",
            assetVersion: 12,
            renderers: [(0, 3001L), (0, 3002L)],
            defaultRendererIndex: 1,
            requireDepthTexture: true,
            requireOpaqueTexture: true,
            supportsHdr: true,
            colorGradingMode: 1,
            probeBlending: true,
            probeBoxProjection: false,
            probeAtlas: true,
            defaultVolumeProfile: (0, 4001L),
            oldTypeHashHex: CustomOldTypeHashHex);

        // Two-arg legacy overload still rejects unrecognized hashes; three-arg MonoScript overload decodes cleanly.
        Assert.False(PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(asset, out _));
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(asset, script, out var decoded));
        Assert.Equal(2, decoded.Renderers.Length);
        Assert.Equal(3001L, decoded.Renderers[0].m_PathID);
        Assert.Equal(3002L, decoded.Renderers[1].m_PathID);
        Assert.Equal(1, decoded.DefaultRendererIndex);
        Assert.True(decoded.RequireDepthTexture);
        Assert.True(decoded.RequireOpaqueTexture);
        Assert.True(decoded.SupportsHdr);
        Assert.Equal(1, decoded.ColorGradingMode);
        Assert.True(decoded.ReflectionProbeBlending);
        Assert.False(decoded.ReflectionProbeBoxProjection);
        Assert.True(decoded.ReflectionProbeAtlas);
        Assert.NotNull(decoded.DefaultVolumeProfile);
        Assert.Equal(4001L, decoded.DefaultVolumeProfile!.m_PathID);
    }

    [Theory]
    [InlineData(2022, 12, 20, 0)]
    [InlineData(2022, 12, 20, 1)]
    [InlineData(6000, 24, 28, 2)]
    public void StrippedUniversalRendererFeaturesCameraAndGlobalSettings_DecodeAcrossUrpVersions(
        int unityMajor,
        int featurePrefixBytes,
        int renderingModeTailOffset,
        int expectedRenderingMode)
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets", majorVersion: unityMajor, minorVersion: 0);

        var rendererScript = AddMonoScript(file, 100L, UniversalNamespace, "UniversalRendererData");
        var decalFeatScript = AddMonoScript(file, 101L, UniversalNamespace, "DecalRendererFeature");
        var ssaoFeatScript = AddMonoScript(file, 102L, UniversalNamespace, "ScreenSpaceAmbientOcclusion");
        var camDataScript = AddMonoScript(file, 103L, UniversalNamespace, "UniversalAdditionalCameraData");
        var globalsScript = AddMonoScript(file, 104L, UniversalNamespace, "UniversalRenderPipelineGlobalSettings");

        var renderer = CreateStrippedUniversalRendererData(
            file,
            pathId: 200L,
            scriptPathId: rendererScript.m_PathID,
            name: "ActiveRenderer",
            prefixBytes: featurePrefixBytes,
            features: [(0, 201L), (0, 202L)],
            renderingMode: expectedRenderingMode,
            tailOffsetBytes: renderingModeTailOffset);

        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererData(renderer, rendererScript, out var decodedRenderer));
        Assert.Equal(expectedRenderingMode, decodedRenderer.RenderingMode);
        Assert.Equal(2, decodedRenderer.RendererFeatures.Length);
        Assert.Equal(201L, decodedRenderer.RendererFeatures[0].m_PathID);
        Assert.Equal(202L, decodedRenderer.RendererFeatures[1].m_PathID);

        // DecalRendererFeature: 48B (URP 14) and 24B (URP 17)
        var decal14 = CreateStrippedDecalRendererFeature(
            file, 201L, decalFeatScript.m_PathID, bodySize: 48,
            active: true, technique: 1, maxDrawDistance: 450f, decalLayers: true, surfaceData: 2, normalBlend: 1);
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUrpDecalRendererFeature(decal14, decalFeatScript, out var decodedDecal14));
        Assert.True(decodedDecal14.Active);
        Assert.Equal(1, decodedDecal14.Technique);
        Assert.Equal(450f, decodedDecal14.MaxDrawDistance, 3);
        Assert.True(decodedDecal14.DecalLayers);
        Assert.Equal(2, decodedDecal14.DBufferSurfaceData);
        Assert.Equal(1, decodedDecal14.ScreenSpaceNormalBlend);

        var decal17 = CreateStrippedDecalRendererFeature(
            file, 203L, decalFeatScript.m_PathID, bodySize: 24,
            active: true, technique: 2, maxDrawDistance: 250f, decalLayers: false, surfaceData: 0, normalBlend: 2);
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUrpDecalRendererFeature(decal17, decalFeatScript, out var decodedDecal17));
        Assert.True(decodedDecal17.Active);
        Assert.Equal(2, decodedDecal17.Technique);
        Assert.Equal(250f, decodedDecal17.MaxDrawDistance, 3);
        Assert.False(decodedDecal17.DecalLayers);
        Assert.Equal(2, decodedDecal17.ScreenSpaceNormalBlend);

        // ScreenSpaceAmbientOcclusion: URP 12 (32B) and URP 14-17 (48B)
        var ssao14 = CreateStrippedSsaoFeature(
            file, 202L, ssaoFeatScript.m_PathID, urp14Layout: true,
            active: true, intensity: 1.25f, radius: 0.45f, directLightingStrength: 0.35f);
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUrpSsaoFeature(ssao14, ssaoFeatScript, out var decodedSsao14));
        Assert.True(decodedSsao14.Active);
        Assert.Equal(1.25f, decodedSsao14.Intensity, 4);
        Assert.Equal(0.45f, decodedSsao14.Radius, 4);
        Assert.Equal(0.35f, decodedSsao14.DirectLightingStrength, 4);

        var ssao12 = CreateStrippedSsaoFeature(
            file, 204L, ssaoFeatScript.m_PathID, urp14Layout: false,
            active: true, intensity: 0.85f, radius: 0.25f, directLightingStrength: 0.15f);
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUrpSsaoFeature(ssao12, ssaoFeatScript, out var decodedSsao12));
        Assert.True(decodedSsao12.Active);
        Assert.Equal(0.85f, decodedSsao12.Intensity, 4);
        Assert.Equal(0.25f, decodedSsao12.Radius, 4);
        Assert.Equal(0.15f, decodedSsao12.DirectLightingStrength, 4);

        // UniversalAdditionalCameraData with variant hash
        var camData = CreateStrippedUniversalCameraData(
            file, 205L, gameObjectPathId: 0L, scriptFileId: 0, scriptPathId: camDataScript.m_PathID,
            isOverlay: false, rendererIndex: 1, volumeLayerMask: 0x00000015u,
            volumeTrigger: (0, 999L), renderPostProcessing: true, postCamerasBodyBytes: 140, oldTypeHashHex: CustomOldTypeHashHex);
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalCameraData(camData, camDataScript, out var decodedCam));
        Assert.False(decodedCam.IsOverlay);
        Assert.Equal(1, decodedCam.RendererIndex);
        Assert.Equal(0x00000015u, decodedCam.VolumeLayerMask);
        Assert.NotNull(decodedCam.VolumeTrigger);
        Assert.Equal(999L, decodedCam.VolumeTrigger!.m_PathID);
        Assert.True(decodedCam.RenderPostProcessing);

        // UniversalRenderPipelineGlobalSettings URP 17 DefaultVolumeProfile
        var globals = CreateStrippedUrp17GlobalSettings(file, 206L, globalsScript.m_PathID, defaultProfilePathId: 777L);
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUrpGlobalSettingsDefaultProfile(globals, globalsScript, out var globalProfilePtr));
        Assert.Equal(777L, globalProfilePtr.m_PathID);
    }

    [Fact]
    public void SceneCameraReader_DecodesStrippedUrp17SceneVolumesAllComponentsDefaultProfileAndDecals()
    {
        using var manager = new AssetsManager();
        var gga = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets", majorVersion: 6000, minorVersion: 0);
        var ggm = CreateSyntheticSerializedFile(manager, "globalgamemanagers", majorVersion: 6000, minorVersion: 0);
        ggm.m_Externals.Add(new FileIdentifier { fileName = gga.fileName, pathName = gga.fileName });

        var scene = CreateSyntheticSerializedFile(manager, "level0", majorVersion: 6000, minorVersion: 0);
        scene.m_Externals.Add(new FileIdentifier { fileName = gga.fileName, pathName = gga.fileName });
        scene.m_Types =
        [
            new SerializedType { classID = (int)ClassIDType.GameObject },
            new SerializedType { classID = (int)ClassIDType.Camera },
            new SerializedType { classID = (int)ClassIDType.MonoBehaviour }
        ];

        // MonoScripts
        var pipelineScript = AddMonoScript(gga, 1001L, UniversalNamespace, "UniversalRenderPipelineAsset");
        var globalsScript = AddMonoScript(gga, 1002L, UniversalNamespace, "UniversalRenderPipelineGlobalSettings");
        var rendererScript = AddMonoScript(gga, 1003L, UniversalNamespace, "UniversalRendererData");
        var decalFeatScript = AddMonoScript(gga, 1004L, UniversalNamespace, "DecalRendererFeature");
        var ssaoFeatScript = AddMonoScript(gga, 1005L, UniversalNamespace, "ScreenSpaceAmbientOcclusion");
        var camDataScript = AddMonoScript(gga, 1006L, UniversalNamespace, "UniversalAdditionalCameraData");
        var volumeScript = AddMonoScript(gga, 1007L, VolumeNamespace, "Volume");
        var profileScript = AddMonoScript(gga, 1008L, VolumeNamespace, "VolumeProfile");
        var tonemapScript = AddMonoScript(gga, 1009L, UniversalNamespace, "Tonemapping");
        var colorAdjScript = AddMonoScript(gga, 1010L, UniversalNamespace, "ColorAdjustments");
        var bloomScript = AddMonoScript(gga, 1011L, UniversalNamespace, "Bloom");
        var vignetteScript = AddMonoScript(gga, 1012L, UniversalNamespace, "Vignette");
        var wbScript = AddMonoScript(gga, 1013L, UniversalNamespace, "WhiteBalance");
        var lggScript = AddMonoScript(gga, 1014L, UniversalNamespace, "LiftGammaGain");
        var smhScript = AddMonoScript(gga, 1015L, UniversalNamespace, "ShadowsMidtonesHighlights");
        var decalProjScript = AddMonoScript(gga, 1016L, UniversalNamespace, "DecalProjector");

        // GlobalSettings DefaultVolumeProfile: Tonemapping 12B (Neutral) + Bloom 100B (URP 12)
        CreateStrippedTonemapping(gga, 2001L, tonemapScript.m_PathID, bodySize: 12, mode: (int)Scene3DTonemapping.Neutral);
        CreateStrippedBloom(gga, 2002L, bloomScript.m_PathID, bodySize: 100, threshold: 0.9f, intensity: 0.25f, scatter: 0.6f, clamp: 1000f, tintSrgb: new NVector3(1f, 0.9f, 0.8f));
        CreateStrippedVolumeProfile(gga, 2010L, profileScript.m_PathID, "GlobalDefaultProfile", [(0, 2001L), (0, 2002L)]);

        // URP Asset override VolumeProfile: ColorAdjustments 96B (URP 10 layout) setting HueShift = 12f
        CreateStrippedColorAdjustmentsUrp10(gga, 2011L, colorAdjScript.m_PathID, postExposure: 0.2f, contrast: null, colorFilter: null, hueShift: 12f, saturation: null);
        CreateStrippedVolumeProfile(gga, 2012L, profileScript.m_PathID, "AssetDefaultProfile", [(0, 2011L)]);

        var globalsAsset = CreateStrippedUrp17GlobalSettings(gga, 2020L, globalsScript.m_PathID, defaultProfilePathId: 2010L);
        var decalFeat = CreateStrippedDecalRendererFeature(gga, 2021L, decalFeatScript.m_PathID, bodySize: 24, active: true, technique: 1, maxDrawDistance: 350f, decalLayers: true, surfaceData: 2, normalBlend: 1);
        var ssaoFeat = CreateStrippedSsaoFeature(gga, 2022L, ssaoFeatScript.m_PathID, urp14Layout: true, active: true, intensity: 0.7f, radius: 0.4f, directLightingStrength: 0.2f);
        var rendererAsset = CreateStrippedUniversalRendererData(gga, 2023L, rendererScript.m_PathID, "ForwardPlusRenderer", prefixBytes: 24, features: [(0, decalFeat.m_PathID), (0, ssaoFeat.m_PathID)], renderingMode: 2, tailOffsetBytes: 28);
        var pipelineAsset = CreateStrippedUrpPipelineAsset(
            gga, 2024L, pipelineScript.m_PathID, "URP-ForwardPlus", assetVersion: 12,
            renderers: [(0, rendererAsset.m_PathID)], defaultRendererIndex: 0,
            requireDepthTexture: true, requireOpaqueTexture: false, supportsHdr: true, colorGradingMode: 1,
            probeBlending: true, probeBoxProjection: true, probeAtlas: true, defaultVolumeProfile: (0, 2012L),
            oldTypeHashHex: CustomOldTypeHashHex);

        PopulateStripped6000PlayerSettings(ggm, pipelineFileId: 1, pipelinePathId: pipelineAsset.m_PathID, globalSettingsFileId: 1, globalSettingsPathId: globalsAsset.m_PathID);

        // Camera with stripped UniversalAdditionalCameraData (renderPostProcessing = true)
        AddSceneCamera(scene, baseId: 3000L, name: "Main Camera", scriptFileId: 1, scriptPathId: camDataScript.m_PathID, rendererIndex: -1, renderPostProcessing: true);

        // Scene Global Volume #1 (priority 1): Tonemapping 76B (ACES), ColorAdjustments 56B, Bloom 116B, Vignette 60B, WhiteBalance 20B, LiftGammaGain 64B, SMH 96B
        CreateStrippedTonemapping(scene, 4001L, tonemapScript.m_PathID, bodySize: 76, mode: (int)Scene3DTonemapping.Aces, scriptFileId: 1);
        CreateStrippedColorAdjustments56(scene, 4002L, colorAdjScript.m_PathID, scriptFileId: 1,
            postExposure: 0.75f, contrast: 15f, colorFilter: new NVector3(0.95f, 0.9f, 0.85f), hueShift: -10f, saturation: 20f);
        CreateStrippedBloom(scene, 4003L, bloomScript.m_PathID, bodySize: 116, scriptFileId: 1,
            threshold: 1.1f, intensity: 0.65f, scatter: 0.72f, clamp: 32000f, tintSrgb: new NVector3(1f, 0.5f, 0.25f));
        CreateStrippedVignette(scene, 4004L, vignetteScript.m_PathID, scriptFileId: 1,
            colorSrgb: new NVector3(0.2f, 0.1f, 0.05f), center: new NVector2(0.45f, 0.55f), intensity: 0.35f, smoothness: 0.4f, rounded: true);
        CreateStrippedWhiteBalance(scene, 4005L, wbScript.m_PathID, scriptFileId: 1, temperature: 18f, tint: -6f);
        CreateStrippedLiftGammaGain(scene, 4006L, lggScript.m_PathID, scriptFileId: 1,
            lift: new NVector4(0.9f, 0.95f, 1.0f, -0.05f), gamma: new NVector4(1.02f, 1.0f, 0.98f, 0.03f), gain: new NVector4(1.1f, 1.05f, 1.0f, 0.1f));
        CreateStrippedShadowsMidtonesHighlights(scene, 4007L, smhScript.m_PathID, scriptFileId: 1,
            shadows: new NVector4(0.92f, 0.94f, 1.0f, -0.02f), midtones: new NVector4(1.0f, 1.01f, 0.99f, 0.01f), highlights: new NVector4(1.05f, 1.02f, 0.98f, 0.04f),
            shadowsStart: 0.05f, shadowsEnd: 0.35f, highlightsStart: 0.6f, highlightsEnd: 0.95f);
        CreateStrippedVolumeProfile(scene, 4010L, profileScript.m_PathID, "GlobalProfile1",
            [(0, 4001L), (0, 4002L), (0, 4003L), (0, 4004L), (0, 4005L), (0, 4006L), (0, 4007L)], scriptFileId: 1);
        AddSceneVolume(scene, baseId: 4100L, name: "GlobalVolume", scriptFileId: 1, volumeScriptPathId: volumeScript.m_PathID,
            isGlobal: true, priority: 1f, blendDistance: 0f, weight: 1f, profilePathId: 4010L);

        // Scene Global Volume #2 (priority 2): Bloom 124B (URP 17.3-17.4 layout) overriding intensity only
        CreateStrippedBloom(scene, 4020L, bloomScript.m_PathID, bodySize: 124, scriptFileId: 1,
            threshold: null, intensity: 0.9f, scatter: null, clamp: null, tintSrgb: null);
        CreateStrippedVolumeProfile(scene, 4021L, profileScript.m_PathID, "GlobalProfile2", [(0, 4020L)], scriptFileId: 1);
        AddSceneVolume(scene, baseId: 4200L, name: "GlobalVolumeUrp174Bloom", scriptFileId: 1, volumeScriptPathId: volumeScript.m_PathID,
            isGlobal: true, priority: 2f, blendDistance: 0f, weight: 1f, profilePathId: 4021L);

        // Two DecalProjectors: 80B (URP 14) + 88B (URP 17)
        AddStubMaterial(scene, 5001L, "DecalMat14");
        AddStubMaterial(scene, 5002L, "DecalMat17");
        AddSceneDecalProjector(scene, baseId: 5100L, name: "Decal14", scriptFileId: 1, scriptPathId: decalProjScript.m_PathID,
            bodySize: 80, materialPathId: 5001L, drawDistance: 120f, fadeScale: 0.85f, startAngleFade: 45f, endAngleFade: 90f,
            uvScale: new NVector2(2f, 3f), uvBias: new NVector2(0.1f, 0.2f), layerMask: 0x00000003u, scaleMode: 0,
            offset: new NVector3(0f, 0f, 0.5f), size: new NVector3(4f, 4f, 2f), fadeFactor: 0.8f);
        AddSceneDecalProjector(scene, baseId: 5200L, name: "Decal17", scriptFileId: 1, scriptPathId: decalProjScript.m_PathID,
            bodySize: 88, materialPathId: 5002L, drawDistance: 200f, fadeScale: 0.9f, startAngleFade: 60f, endAngleFade: 110f,
            uvScale: new NVector2(1f, 1f), uvBias: new NVector2(0f, 0f), layerMask: 0x00000005u, scaleMode: 1,
            offset: new NVector3(0f, 0f, 1f), size: new NVector3(3f, 2f, 1.5f), fadeFactor: 0.65f);

        var result = SceneCameraReader.Read([scene], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);

        Assert.Null(result.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.Universal, result.ActiveRenderPipeline);
        Assert.NotNull(result.UrpSettings);
        var urp = result.UrpSettings!.Value;
        Assert.Equal(2, urp.RenderingMode);
        Assert.True(urp.IsForwardPlus);
        Assert.Equal(1, urp.DecalTechnique);
        Assert.Equal(2, urp.DBufferSurfaceData);
        Assert.True(urp.DecalLayers);
        Assert.Equal(1, urp.DecalNormalBlend);
        Assert.Equal(350f, urp.DecalMaxDrawDistance, 3);
        Assert.True(urp.SsaoEnabled);
        Assert.Equal(0.7f, urp.SsaoIntensity, 4);
        Assert.Equal(0.4f, urp.SsaoRadius, 4);
        Assert.Equal(0.2f, urp.SsaoDirectLightingStrength, 4);
        Assert.True(urp.ReflectionProbeBlending);
        Assert.True(urp.ReflectionProbeBoxProjection);
        Assert.True(urp.ReflectionProbeAtlas);

        // Verify DefaultProfile merged GlobalSettings (Tonemapping=Neutral, Bloom 100B) + Asset override (URP10 ColorAdjustments HueShift=12)
        Assert.NotNull(result.Volumes);
        Assert.NotNull(result.Volumes!.DefaultProfile);
        Assert.Equal(Scene3DTonemapping.Neutral, result.Volumes.DefaultProfile!.Tonemapping);
        Assert.Equal(0.2f, result.Volumes.DefaultProfile.PostExposure!.Value, 4);
        Assert.Equal(12f, result.Volumes.DefaultProfile.HueShift!.Value, 4);
        Assert.NotNull(result.Volumes.DefaultProfile.Bloom);
        Assert.Equal(0.25f, result.Volumes.DefaultProfile.Bloom!.Intensity!.Value, 4);

        // Evaluate combined stack at origin -> priority 1 + priority 2 (124B bloom intensity 0.9)
        var evaluated = result.Volumes.Evaluate(NVector3.Zero);
        Assert.Equal(Scene3DTonemapping.Aces, evaluated.Tonemapping);
        Assert.Equal(0.75f, evaluated.PostExposure, 4);
        Assert.Equal(15f, evaluated.Contrast, 4);
        Assert.Equal(-10f, evaluated.HueShift, 4);
        Assert.Equal(20f, evaluated.Saturation, 4);
        Assert.Equal(0.95f, evaluated.ColorFilter.X, 4);
        Assert.True(evaluated.Bloom.Enabled);
        Assert.Equal(1.1f, evaluated.Bloom.Threshold, 4);
        Assert.Equal(0.9f, evaluated.Bloom.Intensity, 4);
        Assert.Equal(0.72f, evaluated.Bloom.Scatter, 4);
        Assert.True(evaluated.Vignette.Enabled);
        Assert.Equal(0.35f, evaluated.Vignette.Intensity, 4);
        Assert.Equal(0.4f, evaluated.Vignette.Smoothness, 4);
        Assert.True(evaluated.Vignette.Rounded);
        Assert.Equal(18f, evaluated.WhiteBalance.Temperature, 4);
        Assert.Equal(-6f, evaluated.WhiteBalance.Tint, 4);
        Assert.Equal(1.1f, evaluated.LiftGammaGain.Gain.X, 4);
        Assert.Equal(0.35f, evaluated.ShadowsMidtonesHighlights.ShadowsEnd, 4);

        // Verify both 80B (URP 14) and 88B (URP 17) DecalProjectors decoded
        Assert.NotNull(result.UrpDecalProjectors);
        Assert.Equal(2, result.UrpDecalProjectors!.Length);
        var d14 = result.UrpDecalProjectors.Single(d => d.Name == "Decal14");
        Assert.Equal("DecalMat14", d14.MaterialName);
        Assert.Equal(120f, d14.DrawDistance, 3);
        Assert.Equal(45f, d14.StartAngleFade, 3);
        Assert.Equal(90f, d14.EndAngleFade, 3);
        Assert.Equal(new NVector2(2f, 3f), d14.UVScale);
        Assert.Equal(new NVector2(0.1f, 0.2f), d14.UVBias);
        Assert.Equal(0x00000003u, d14.DecalLayerMask);
        Assert.Equal(0.8f, d14.FadeFactor, 4);

        var d17 = result.UrpDecalProjectors.Single(d => d.Name == "Decal17");
        Assert.Equal("DecalMat17", d17.MaterialName);
        Assert.Equal(200f, d17.DrawDistance, 3);
        Assert.Equal(60f, d17.StartAngleFade, 3);
        Assert.Equal(110f, d17.EndAngleFade, 3);
        Assert.Equal(0x00000005u, d17.DecalLayerMask);
        Assert.Equal(1, d17.ScaleMode);
        Assert.Equal(0.65f, d17.FadeFactor, 4);
    }

    [Fact]
    public void SceneCameraReader_SkipsUnsupportedMeshColliderPerVolumeWithoutWipingVolumes()
    {
        using var manager = new AssetsManager();
        var gga = CreateSyntheticSerializedFile(manager, "globalgamemanagers.assets", majorVersion: 2022, minorVersion: 3);
        var ggm = CreateSyntheticSerializedFile(manager, "globalgamemanagers", majorVersion: 2022, minorVersion: 3);
        ggm.m_Externals.Add(new FileIdentifier { fileName = gga.fileName, pathName = gga.fileName });

        var scene = CreateSyntheticSerializedFile(manager, "level1", majorVersion: 2022, minorVersion: 3);
        scene.m_Externals.Add(new FileIdentifier { fileName = gga.fileName, pathName = gga.fileName });
        scene.m_Types =
        [
            new SerializedType { classID = (int)ClassIDType.GameObject },
            new SerializedType { classID = (int)ClassIDType.Camera },
            new SerializedType { classID = (int)ClassIDType.MonoBehaviour }
        ];

        var pipelineScript = AddMonoScript(gga, 1001L, UniversalNamespace, "UniversalRenderPipelineAsset");
        var rendererScript = AddMonoScript(gga, 1002L, UniversalNamespace, "UniversalRendererData");
        var camDataScript = AddMonoScript(gga, 1003L, UniversalNamespace, "UniversalAdditionalCameraData");
        var volumeScript = AddMonoScript(gga, 1004L, VolumeNamespace, "Volume");
        var profileScript = AddMonoScript(gga, 1005L, VolumeNamespace, "VolumeProfile");
        var colorAdjScript = AddMonoScript(gga, 1006L, UniversalNamespace, "ColorAdjustments");

        var renderer = CreateStrippedUniversalRendererData(gga, 2001L, rendererScript.m_PathID, "Forward", prefixBytes: 12, features: [], renderingMode: 0, tailOffsetBytes: 20);
        var pipeline = CreateStrippedUrpPipelineAsset(gga, 2002L, pipelineScript.m_PathID, "URP14", assetVersion: 11,
            renderers: [(0, renderer.m_PathID)], defaultRendererIndex: 0, requireDepthTexture: false, requireOpaqueTexture: false,
            supportsHdr: true, colorGradingMode: 1, probeBlending: true, probeBoxProjection: true, probeAtlas: false, defaultVolumeProfile: null);
        PopulateStripped2022PlayerSettings(ggm, 1, pipeline.m_PathID);

        AddSceneCamera(scene, baseId: 3000L, name: "Main Camera", scriptFileId: 1, scriptPathId: camDataScript.m_PathID, rendererIndex: 0, renderPostProcessing: true);

        // Global Volume
        CreateStrippedColorAdjustments56(scene, 4001L, colorAdjScript.m_PathID, scriptFileId: 1, postExposure: 0.5f, contrast: null, colorFilter: null, hueShift: null, saturation: null);
        CreateStrippedVolumeProfile(scene, 4002L, profileScript.m_PathID, "Global", [(0, 4001L)], scriptFileId: 1);
        AddSceneVolume(scene, baseId: 4100L, name: "GlobalVolume", scriptFileId: 1, volumeScriptPathId: volumeScript.m_PathID,
            isGlobal: true, priority: 0f, blendDistance: 0f, weight: 1f, profilePathId: 4002L);

        // Local Volume #1 with ONLY MeshCollider -> must be skipped without wiping Volumes = null!
        CreateStrippedColorAdjustments56(scene, 4011L, colorAdjScript.m_PathID, scriptFileId: 1, postExposure: -4f, contrast: null, colorFilter: null, hueShift: null, saturation: null);
        CreateStrippedVolumeProfile(scene, 4012L, profileScript.m_PathID, "MeshOnlyProfile", [(0, 4011L)], scriptFileId: 1);
        AddSceneVolume(scene, baseId: 4200L, name: "MeshOnlyLocalVolume", scriptFileId: 1, volumeScriptPathId: volumeScript.m_PathID,
            isGlobal: false, priority: 5f, blendDistance: 2f, weight: 1f, profilePathId: 4012L, addMeshCollider: true, addBoxCollider: false);

        // Local Volume #2 with BOTH MeshCollider AND BoxCollider -> MeshCollider skipped, BoxCollider kept!
        CreateStrippedColorAdjustments56(scene, 4021L, colorAdjScript.m_PathID, scriptFileId: 1, postExposure: null, contrast: 30f, colorFilter: null, hueShift: null, saturation: null);
        CreateStrippedVolumeProfile(scene, 4022L, profileScript.m_PathID, "MixedProfile", [(0, 4021L)], scriptFileId: 1);
        AddSceneVolume(scene, baseId: 4300L, name: "MixedLocalVolume", scriptFileId: 1, volumeScriptPathId: volumeScript.m_PathID,
            isGlobal: false, priority: 2f, blendDistance: 4f, weight: 1f, profilePathId: 4022L, addMeshCollider: true, addBoxCollider: true);

        var result = SceneCameraReader.Read([scene], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);

        Assert.NotNull(result.Volumes);
        // Global + MixedLocal survived; MeshOnlyLocal was skipped cleanly.
        Assert.Equal(2, result.Volumes!.Volumes.Count);

        var atOrigin = result.Volumes.Evaluate(NVector3.Zero);
        Assert.Equal(0.5f, atOrigin.PostExposure, 4);
        Assert.Equal(30f, atOrigin.Contrast, 4);

        var farAway = result.Volumes.Evaluate(new NVector3(100f, 0f, 0f));
        Assert.Equal(0.5f, farAway.PostExposure, 4);
        Assert.Equal(0f, farAway.Contrast, 4);
    }

    // =========================================================================
    // 2. Volume Stack Blending Across DefaultProfile + Global + Local
    // =========================================================================

    [Fact]
    public void CameraVolumeStack_EvaluatesDefaultGlobalAndLocalBlendDistanceAcrossAllPostFxFields()
    {
        // Default Scene3DCameraColor identity checks
        var identity = default(Scene3DCameraColor);
        Assert.Equal(NVector3.One, identity.ColorFilter);
        Assert.Equal(0f, identity.HueShift);
        Assert.False(identity.Bloom.Enabled);
        Assert.False(identity.Vignette.Enabled);
        Assert.Equal(0f, identity.WhiteBalance.Temperature);
        Assert.Equal(Scene3DUrpLiftGammaGainState.NeutralTrackball, identity.LiftGammaGain.Lift);
        Assert.Equal(Scene3DUrpShadowsMidtonesHighlightsState.Default, identity.ShadowsMidtonesHighlights);
        Assert.False(identity.HasExtendedPostFx);

        var defaultProfile = new Scene3DColorVolume(
            Weight: 1f, BlendDistance: 0f, Colliders: null,
            PostExposure: 0.2f, Contrast: 5f, Saturation: -10f, Tonemapping: Scene3DTonemapping.Neutral)
        {
            ColorFilter = new NVector3(0.8f, 0.9f, 1.0f),
            HueShift = 10f,
            Bloom = new Scene3DUrpBloomOverride(true, Threshold: 1.0f, Intensity: 0.4f, Scatter: 0.6f, Clamp: 1000f, TintLinear: new NVector3(1f, 0.8f, 0.6f)),
            Vignette = new Scene3DUrpVignetteOverride(true, ColorLinear: new NVector3(0.1f, 0.1f, 0.1f), Center: new NVector2(0.5f, 0.5f), Intensity: 0.2f, Smoothness: 0.2f, Rounded: false),
            WhiteBalance = new Scene3DUrpWhiteBalanceOverride(Temperature: 10f, Tint: 4f),
            LiftGammaGain = new Scene3DUrpLiftGammaGainOverride(
                Lift: new NVector4(0f, 0f, 0f, 0f), Gamma: new NVector4(0f, 0f, 0f, 0f), Gain: new NVector4(1f, 1f, 1f, 0f)),
            ShadowsMidtonesHighlights = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                Shadows: new NVector4(1f, 1f, 1f, 0f), Midtones: new NVector4(1f, 1f, 1f, 0f), Highlights: new NVector4(1f, 1f, 1f, 0f),
                ShadowsStart: 0f, ShadowsEnd: 0.3f, HighlightsStart: 0.55f, HighlightsEnd: 1.0f)
        };

        var globalVol = new Scene3DColorVolume(
            Weight: 1f, BlendDistance: 0f, Colliders: null,
            PostExposure: 0.6f, Contrast: null, Saturation: 0f, Tonemapping: Scene3DTonemapping.Aces)
        {
            Bloom = new Scene3DUrpBloomOverride(true, Threshold: null, Intensity: 0.8f, Scatter: null, Clamp: null, TintLinear: null)
        };

        // Local unit box centered at origin [-1..1]^3 with BlendDistance = 4.
        // VolumeManager uses the ratio of squared distances to the collider and blend boundary.
        var localBox = new Scene3DVolumeCollider(
            Center: NVector3.Zero,
            Rotation: NQuaternion.Identity,
            Extents: new NVector3(1f, 1f, 1f),
            Radius: 0f);
        var localVol = new Scene3DColorVolume(
            Weight: 1f, BlendDistance: 4f, Colliders: [localBox],
            PostExposure: 1.4f, Contrast: 25f, Saturation: 40f, Tonemapping: Scene3DTonemapping.Neutral)
        {
            ColorFilter = new NVector3(0.4f, 0.5f, 0.6f),
            HueShift = 50f,
            Bloom = new Scene3DUrpBloomOverride(true, Threshold: 2.0f, Intensity: 1.6f, Scatter: 0.8f, Clamp: 5000f, TintLinear: new NVector3(0.2f, 0.4f, 0.6f)),
            Vignette = new Scene3DUrpVignetteOverride(true, ColorLinear: new NVector3(0.5f, 0.3f, 0.1f), Center: new NVector2(0.1f, 0.9f), Intensity: 0.6f, Smoothness: 0.8f, Rounded: true),
            WhiteBalance = new Scene3DUrpWhiteBalanceOverride(Temperature: 50f, Tint: -16f),
            LiftGammaGain = new Scene3DUrpLiftGammaGainOverride(
                Lift: new NVector4(0.4f, 0.4f, 0.4f, 0.4f), Gamma: new NVector4(0.8f, 0.8f, 0.8f, 0.8f), Gain: new NVector4(2f, 2f, 2f, 0.4f)),
            ShadowsMidtonesHighlights = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                Shadows: new NVector4(0.6f, 0.6f, 0.6f, -0.4f), Midtones: new NVector4(1.4f, 1.4f, 1.4f, 0.4f), Highlights: new NVector4(1.8f, 1.8f, 1.8f, 0.8f),
                ShadowsStart: 0.2f, ShadowsEnd: 0.5f, HighlightsStart: 0.75f, HighlightsEnd: 0.8f)
        };

        var stack = new Scene3DCameraVolumeStack(
            HdrGrading: true,
            InspectionGrading: new Scene3DCameraGrading(uint.MaxValue, null),
            Volumes: [globalVol, localVol])
        {
            DefaultProfile = defaultProfile
        };

        // Outside local blend range (x = 10 -> factor = 0): DefaultProfile + Global only
        var outside = stack.Evaluate(new NVector3(10f, 0f, 0f));
        Assert.Equal(0.6f, outside.PostExposure, 4);
        Assert.Equal(5f, outside.Contrast, 4);
        Assert.Equal(0f, outside.Saturation, 4);
        Assert.Equal(Scene3DTonemapping.Aces, outside.Tonemapping);
        Assert.Equal(0.8f, outside.Bloom.Intensity, 4);
        Assert.Equal(1.0f, outside.Bloom.Threshold, 4);
        Assert.Equal(10f, outside.HueShift, 4);

        // Mid-blend (x = 3 -> dist = 2, factor = 0.75)
        var mid = stack.Evaluate(new NVector3(3f, 0f, 0f));
        Assert.Equal(0.6f + 0.75f * (1.4f - 0.6f), mid.PostExposure, 4);
        Assert.Equal(5f + 0.75f * (25f - 5f), mid.Contrast, 4);
        Assert.Equal(0f + 0.75f * 40f, mid.Saturation, 4);
        Assert.Equal(10f + 0.75f * (50f - 10f), mid.HueShift, 4);
        Assert.Equal(0.8f + 0.75f * (0.4f - 0.8f), mid.ColorFilter.X, 4);
        Assert.Equal(0.8f + 0.75f * (1.6f - 0.8f), mid.Bloom.Intensity, 4);
        Assert.Equal(1.0f + 0.75f * (2.0f - 1.0f), mid.Bloom.Threshold, 4);
        Assert.Equal(0.2f + 0.75f * (0.6f - 0.2f), mid.Vignette.Intensity, 4);
        Assert.Equal(0.5f + 0.75f * (0.1f - 0.5f), mid.Vignette.Center.X, 4);
        Assert.True(mid.Vignette.Rounded);
        Assert.Equal(10f + 0.75f * (50f - 10f), mid.WhiteBalance.Temperature, 4);
        Assert.Equal(4f + 0.75f * (-16f - 4f), mid.WhiteBalance.Tint, 4);
        Assert.Equal(0.3f, mid.LiftGammaGain.Lift.X, 4);
        Assert.Equal(0.6f, mid.LiftGammaGain.Gamma.X, 4);
        Assert.Equal(1.75f, mid.LiftGammaGain.Gain.X, 4);
        Assert.Equal(0.15f, mid.ShadowsMidtonesHighlights.ShadowsStart, 4);
        Assert.Equal(0.45f, mid.ShadowsMidtonesHighlights.ShadowsEnd, 4);
        Assert.Equal(Scene3DTonemapping.Neutral, mid.Tonemapping);
        Assert.True(mid.HasExtendedPostFx);

        // Closer blend (x = 2 -> dist = 1, factor = 0.9375)
        var near = stack.Evaluate(new NVector3(2f, 0f, 0f));
        Assert.Equal(0.6f + 0.9375f * (1.4f - 0.6f), near.PostExposure, 4);
        Assert.Equal(5f + 0.9375f * (25f - 5f), near.Contrast, 4);
        Assert.Equal(0f + 0.9375f * 40f, near.Saturation, 4);
        Assert.Equal(10f + 0.9375f * (50f - 10f), near.HueShift, 4);
        Assert.Equal(0.8f + 0.9375f * (0.4f - 0.8f), near.ColorFilter.X, 4);
        Assert.Equal(0.8f + 0.9375f * (1.6f - 0.8f), near.Bloom.Intensity, 4);
        Assert.Equal(1.0f + 0.9375f * (2.0f - 1.0f), near.Bloom.Threshold, 4);
        Assert.Equal(0.2f + 0.9375f * (0.6f - 0.2f), near.Vignette.Intensity, 4);
        Assert.Equal(0.5f + 0.9375f * (0.1f - 0.5f), near.Vignette.Center.X, 4);
        Assert.True(near.Vignette.Rounded);
        Assert.Equal(10f + 0.9375f * (50f - 10f), near.WhiteBalance.Temperature, 4);
        Assert.Equal(4f + 0.9375f * (-16f - 4f), near.WhiteBalance.Tint, 4);
        Assert.Equal(0.375f, near.LiftGammaGain.Lift.X, 4);
        Assert.Equal(0.75f, near.LiftGammaGain.Gamma.X, 4);
        Assert.Equal(1.9375f, near.LiftGammaGain.Gain.X, 4);
        Assert.Equal(0.1875f, near.ShadowsMidtonesHighlights.ShadowsStart, 4);
        Assert.Equal(0.4875f, near.ShadowsMidtonesHighlights.ShadowsEnd, 4);
        Assert.Equal(Scene3DTonemapping.Neutral, near.Tonemapping);
        Assert.True(near.HasExtendedPostFx);
    }

    // =========================================================================
    // 3. SQLite v31 Scene Cache Round-Trip
    // =========================================================================

    [Fact]
    public void SqliteSceneCacheV31_RoundTripsUrpSettingsDecalsDefaultProfileAndExtendedVolumes()
    {
        Assert.Equal(43, SQLiteProjectIndexCache.Scene3DLayoutCacheFormatVersion);

        string tempDir = Path.Combine(Path.GetTempPath(), $"urp_v31_cache_{Guid.NewGuid():N}");
        string cacheDir = Path.Combine(tempDir, "cache");
        string projectDir = Path.Combine(tempDir, "project");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(projectDir);
        File.WriteAllBytes(Path.Combine(projectDir, "level0"), new byte[64]);
        try
        {
            var scan = ProjectScanner.ScanFolder(projectDir);
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            string signature = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "6000.0.25f1", new List<AssetHandle>(), preserveSemanticRelations: false));

            var customFeature = new Scene3DRendererFeatureDescriptor(
                "Outline", "OutlineRendererFeature", "Custom.Rendering", Scene3DUrpFeatureKind.UnknownCustom,
                true, 550, 3, Scene3DRendererFeatureSupportKind.UnavailableCustomLogic, "Custom script required.");
            var shadowFeature = new Scene3DRendererFeatureDescriptor(
                "Screen Space Shadows", "ScreenSpaceShadows", UniversalNamespace, Scene3DUrpFeatureKind.ScreenSpaceShadows,
                true, 200, 0, Scene3DRendererFeatureSupportKind.Supported, "Screen space shadows enabled.");
            var objectFeature = new Scene3DRendererFeatureDescriptor(
                "Layer objects", "RenderObjects", UniversalNamespace, Scene3DUrpFeatureKind.RenderObjects,
                true, 350, 1, Scene3DRendererFeatureSupportKind.PartiallySupported, "Layer and depth override.",
                LayerMask: 0x80000009u, RenderQueueType: 1, OverrideDepthState: true, WriteDepth: false,
                DepthCompareFunction: 6, OverrideStencil: true, StencilRef: 37,
                OverrideMaterial: new Scene3DAssetRef("objects.assets", 70001L, "object-override"));
            var fullScreenFeature = new Scene3DRendererFeatureDescriptor(
                "Composite", "FullScreenPassRendererFeature", UniversalNamespace, Scene3DUrpFeatureKind.FullScreenPass,
                false, 600, 4, Scene3DRendererFeatureSupportKind.Disabled, "Disabled by renderer.",
                FullScreenRequirements: 5, OverrideMaterial: new Scene3DAssetRef("composite.assets", 70002L, "composite"),
                FullScreenPassIndex: 2);
            var urpSettings = new Scene3DUrpRendererSettings(
                RenderingMode: 2,
                DecalTechnique: 1,
                DBufferSurfaceData: 2,
                DecalLayers: true,
                DecalNormalBlend: 2,
                DecalMaxDrawDistance: 525.5f,
                SsaoEnabled: true,
                SsaoIntensity: 1.35f,
                SsaoRadius: 0.42f,
                SsaoDirectLightingStrength: 0.28f,
                ReflectionProbeBlending: true,
                ReflectionProbeBoxProjection: false,
                ReflectionProbeAtlas: true)
            {
                ScreenSpaceShadowsEnabled = true,
                SsaoAfterOpaque = true,
                SsaoSource = 1,
                SsaoDownsample = false,
                SsaoSampleCount = 8,
                UrpGeneration = 17,
                RendererFeatures = [shadowFeature, objectFeature]
            };
            var camera = new Scene3DCameraInfo(
                new Scene3DAssetRef("level0", 400L), "Camera", NVector3.Zero, -NVector3.UnitZ, NVector3.UnitY,
                0.1f, 1000f, 60f, null, uint.MaxValue, true, true, false, null, null)
            {
                RendererIndex = 3,
                GameObjectLayer = 31
            };
            var highlight = new Scene3DHighlightEffectInfo
            {
                Source = new("level0", 91), Owner = new("level0", 17), Name = "Handle",
                Enabled = true, ActiveInHierarchy = true, Highlighted = true,
                CamerasLayerMask = 1u << 31, SubMeshMask = 2, ConstantWidth = true,
                CullBackFaces = true, AlphaCutOff = 0.25f,
                Outline = 0.75f, OutlineWidth = 0.3f, OutlineColor = NVector4.UnitX,
                OutlineQuality = 3, OutlineVisibility = 2,
                Glow = 1.5f, GlowWidth = 0.15f, GlowColor = NVector4.UnitY,
                GlowQuality = 2, GlowVisibility = 1, GlowBlendMode = 1,
                GlowMagicNumber1 = 0.2f, GlowMagicNumber2 = 0.8f,
                GlowPasses = [new(0.1f, 0.6f, NVector4.One), new(0.2f, 0.3f, NVector4.UnitZ)],
                InnerGlow = 0.45f, InnerGlowWidth = 0.12f, InnerGlowColor = NVector4.UnitW,
                Overlay = 0.05f, OverlayColor = NVector4.UnitZ,
                Targets = [new("level0", 17), new("level0", 44)]
            };
            var cameraSettings = urpSettings with
            {
                SsaoAfterOpaque = false,
                SsaoSampleCount = 4,
                RendererFeatures = [shadowFeature, customFeature, fullScreenFeature]
            };

            var urpDecal = new Scene3DHdrpDecalProjectorInfo(
                Name: "RoadDecal",
                GameObjectPathId: 500L,
                Layer: 4,
                MaterialName: "RoadDecalMat",
                MaterialSourceFileName: "sharedassets0.assets",
                MaterialOriginalPath: Path.Combine(projectDir, "sharedassets0.assets"),
                MaterialPathId: 900L,
                DecalToWorldLH: NMatrix.CreateTranslation(1f, 2f, 3f),
                ResolvedRotationLH: NQuaternion.Identity,
                WorldBoundsMinLH: new NVector3(-1f, 0f, 1f),
                WorldBoundsMaxLH: new NVector3(3f, 4f, 5f),
                BoundingCenterLH: new NVector3(1f, 2f, 3f),
                BoundingRadius: 3.5f,
                DrawDistance: 250f,
                FadeScale: 0.9f,
                StartAngleFade: 40f,
                EndAngleFade: 85f,
                UVScale: new NVector2(2f, 1.5f),
                UVBias: new NVector2(0.25f, -0.1f),
                FadeFactor: 0.77f,
                DecalLayerMask: 0x0000000Au,
                AffectsTransparency: false,
                ScaleMode: 1,
                Size: new NVector3(4f, 2f, 1f),
                Offset: new NVector3(0f, 0f, 0.5f),
                SourceFileName: "level0");

            var defaultVol = new Scene3DColorVolume(1f, 0f, null, 0.3f, 8f, -5f, Scene3DTonemapping.Neutral)
            {
                ColorFilter = new NVector3(0.9f, 0.85f, 0.8f),
                HueShift = -14f,
                Bloom = new Scene3DUrpBloomOverride(true, 1.2f, 0.55f, 0.65f, 12000f, new NVector3(1f, 0.9f, 0.7f)),
                Vignette = new Scene3DUrpVignetteOverride(true, new NVector3(0.15f, 0.1f, 0.05f), new NVector2(0.4f, 0.6f), 0.3f, 0.5f, true),
                WhiteBalance = new Scene3DUrpWhiteBalanceOverride(15f, -8f),
                LiftGammaGain = new Scene3DUrpLiftGammaGainOverride(
                    new NVector4(0.1f, 0.2f, 0.3f, 0.4f),
                    new NVector4(0.5f, 0.6f, 0.7f, 0.8f),
                    new NVector4(1.1f, 1.2f, 1.3f, 0.2f)),
                ShadowsMidtonesHighlights = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                    new NVector4(0.9f, 0.95f, 1.0f, -0.1f),
                    new NVector4(1.0f, 1.0f, 1.0f, 0.05f),
                    new NVector4(1.1f, 1.05f, 0.95f, 0.15f),
                    0.04f, 0.33f, 0.58f, 0.96f)
            };

            var urpEnv = new Scene3DEnvironmentInfo
            {
                HasRenderSettings = true,
                AmbientMode = 0,
                AmbientIntensity = 1f,
                AmbientSkyColor = NVector3.One,
                AmbientEquatorColor = NVector3.One,
                AmbientGroundColor = NVector3.One,
                SubtractiveShadowColor = new NVector3(0.4f, 0.45f, 0.5f),
                ReflectionIntensity = 1f,
                CameraVolumes = new Scene3DCameraVolumeStack(true, new Scene3DCameraGrading(uint.MaxValue, null), [defaultVol])
                {
                    DefaultProfile = defaultVol
                },
                UrpSettings = urpSettings,
                Cameras = [camera],
                HighlightEffects = [highlight],
                RendererFeatures = [customFeature],
                UrpRenderersByIndex = new Dictionary<int, Scene3DUrpRendererSettings>
                {
                    [camera.RendererIndex] = cameraSettings,
                    [4] = urpSettings with { RendererFeatures = [] },
                    [5] = urpSettings with { RendererFeatures = null }
                },
                UrpDecalProjectors = [urpDecal]
            };

            var snapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "UrpV31Scene",
                BoundsMin = new NVector3(-1f),
                BoundsMax = new NVector3(1f),
                FocusBoundsMin = new NVector3(-1f),
                FocusBoundsMax = new NVector3(1f),
                Environment = urpEnv
            };

            const string sceneKey = "path:Assets/Scenes/UrpV31.unity|orig:1111111111111111";
            Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, sceneKey, snapshot));
            Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, sceneKey, out var loaded));
            Assert.NotNull(loaded?.Environment);
            var env = loaded!.Environment!;

            Assert.Equal(urpSettings, env.UrpSettings);
            Assert.Equal(customFeature, Assert.Single(env.RendererFeatures));
            Assert.Equal(customFeature, Assert.Single(env.GetUnavailableCustomFeatures()));
            Assert.Equal(urpSettings.RendererFeatures, env.GetRendererFeaturesForCamera(null));
            var loadedCamera = Assert.Single(env.Cameras);
            Assert.Equal(camera.GameObjectLayer, loadedCamera.GameObjectLayer);
            var restored = Assert.Single(env.HighlightEffects);
            Assert.Equal(highlight.Targets, restored.Targets);
            Assert.Equal(highlight.GlowPasses, restored.GlowPasses);
            Assert.Equal(highlight with { Targets = restored.Targets, GlowPasses = restored.GlowPasses }, restored);
            Assert.Equal(camera.RendererIndex, loadedCamera.RendererIndex);
            Assert.Equal(cameraSettings, env.ResolveUrpSettingsForCamera(loadedCamera));
            Assert.Equal(cameraSettings.RendererFeatures, env.GetRendererFeaturesForCamera(loadedCamera));
            Assert.NotNull(env.UrpRenderersByIndex);
            Assert.Empty(env.UrpRenderersByIndex[4].RendererFeatures!);
            Assert.Null(env.UrpRenderersByIndex[5].RendererFeatures);
            Assert.NotNull(env.UrpDecalProjectors);
            Assert.Single(env.UrpDecalProjectors!);
            Assert.Equal("RoadDecal", env.UrpDecalProjectors[0].Name);
            Assert.Equal(0x0000000Au, env.UrpDecalProjectors[0].DecalLayerMask);
            Assert.Equal(new NVector2(2f, 1.5f), env.UrpDecalProjectors[0].UVScale);
            Assert.Equal(0.77f, env.UrpDecalProjectors[0].FadeFactor, 4);

            Assert.NotNull(env.CameraVolumes?.DefaultProfile);
            var dp = env.CameraVolumes!.DefaultProfile!;
            Assert.Equal(defaultVol.ColorFilter, dp.ColorFilter);
            Assert.Equal(defaultVol.HueShift, dp.HueShift);
            Assert.Equal(defaultVol.Bloom, dp.Bloom);
            Assert.Equal(defaultVol.Vignette, dp.Vignette);
            Assert.Equal(defaultVol.WhiteBalance, dp.WhiteBalance);
            Assert.Equal(defaultVol.LiftGammaGain, dp.LiftGammaGain);
            Assert.Equal(defaultVol.ShadowsMidtonesHighlights, dp.ShadowsMidtonesHighlights);

            // Null URP fields backwards-compatibility round-trip
            var minimalSnapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "MinimalBuiltin",
                BoundsMin = new NVector3(-1f),
                BoundsMax = new NVector3(1f),
                FocusBoundsMin = new NVector3(-1f),
                FocusBoundsMax = new NVector3(1f),
                Environment = new Scene3DEnvironmentInfo
                {
                    HasRenderSettings = true,
                    AmbientMode = 0,
                    AmbientIntensity = 1f,
                    AmbientSkyColor = NVector3.One,
                    AmbientEquatorColor = NVector3.One,
                    AmbientGroundColor = NVector3.One,
                    SubtractiveShadowColor = new NVector3(0.4f, 0.45f, 0.5f),
                    ReflectionIntensity = 1f,
                    CameraVolumes = null,
                    UrpSettings = null,
                    UrpDecalProjectors = null
                }
            };
            const string minKey = "path:Assets/Scenes/MinimalV31.unity|orig:2222222222222222";
            Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, minKey, minimalSnapshot));
            Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, minKey, out var loadedMin));
            Assert.Null(loadedMin!.Environment!.UrpSettings);
            Assert.Empty(loadedMin.Environment.RendererFeatures);
            Assert.Null(loadedMin.Environment.UrpRenderersByIndex);
            Assert.Null(loadedMin.Environment.UrpDecalProjectors);
            Assert.Null(loadedMin.Environment.CameraVolumes);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    // =========================================================================
    // 4. URP Keywords, Forward+ Clustering, Decals, DepthNormals, Dual-Probes, Custom LightMode
    // =========================================================================

    [Fact]
    public void BuildScene3DPassKeywords_SelectsForwardPlusDecalsSsaoAndProbeKeywordsCleanly()
    {
        var allUrpKeywords = new[]
        {
            "_ADDITIONAL_LIGHTS",
            "_CLUSTER_LIGHT_LOOP",
            "_FORWARD_PLUS",
            "_REFLECTION_PROBE_ATLAS",
            "_REFLECTION_PROBE_BLENDING",
            "_REFLECTION_PROBE_BOX_PROJECTION",
            "REFLECTION_PROBE_ROTATION",
            "_DBUFFER_MRT1",
            "_DBUFFER_MRT2",
            "_DBUFFER_MRT3",
            "_DECAL_LAYERS",
            "_WRITE_RENDERING_LAYERS",
            "_SCREEN_SPACE_OCCLUSION"
        };

        var dummyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var passDef = new SyntheticPassDef(
            "ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], dummyStage)],
            allUrpKeywords.Select(k => (new[] { k }, dummyStage)).Prepend((Array.Empty<string>(), dummyStage)).ToArray());
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [subShader]);

        // Case A: Forward+ with DBuffer MRT3, DecalLayers, SSAO, Probes
        var fpUrp = new Scene3DUrpRendererSettings(
            RenderingMode: 2, DecalTechnique: 1, DBufferSurfaceData: 2, DecalLayers: true,
            DecalNormalBlend: 1, DecalMaxDrawDistance: 1000f,
            SsaoEnabled: true, SsaoIntensity: 1f, SsaoRadius: 0.35f, SsaoDirectLightingStrength: 0.25f,
            ReflectionProbeBlending: true, ReflectionProbeBoxProjection: true, ReflectionProbeAtlas: true);
        var fpOptions = new Scene3DShaderPrepareOptions(EnableAdditionalLights: true)
        {
            UrpSettings = fpUrp,
            AdditionalLightCount = 12,
            ReflectionProbeCount = 4
        };
        var emptyValues = new Dictionary<string, NVector4>(StringComparer.Ordinal);

        var (fpKeywords, _) = ShaderPreviewService.BuildScene3DPassKeywords(
            reader, passDef, RenderPipelineKind.Urp, new HashSet<string>(StringComparer.Ordinal), emptyValues, fpOptions);

        Assert.Contains("_CLUSTER_LIGHT_LOOP", fpKeywords);
        Assert.DoesNotContain("_ADDITIONAL_LIGHTS", fpKeywords);
        Assert.Contains("_REFLECTION_PROBE_ATLAS", fpKeywords);
        Assert.Contains("_REFLECTION_PROBE_BLENDING", fpKeywords);
        Assert.Contains("_REFLECTION_PROBE_BOX_PROJECTION", fpKeywords);
        Assert.Contains("REFLECTION_PROBE_ROTATION", fpKeywords);
        Assert.Contains("_DBUFFER_MRT3", fpKeywords);
        Assert.DoesNotContain("_DBUFFER_MRT1", fpKeywords);
        Assert.DoesNotContain("_DBUFFER_MRT2", fpKeywords);
        Assert.Contains("_DECAL_LAYERS", fpKeywords);
        Assert.Contains("_WRITE_RENDERING_LAYERS", fpKeywords);
        Assert.Contains("_SCREEN_SPACE_OCCLUSION", fpKeywords);

        // Case A2: URP 14 shader declaring _FORWARD_PLUS (without _CLUSTER_LIGHT_LOOP) selects _FORWARD_PLUS
        var urp14PassDef = new SyntheticPassDef(
            "ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], dummyStage)],
            [([], dummyStage), (["_ADDITIONAL_LIGHTS"], dummyStage), (["_FORWARD_PLUS"], dummyStage)]);
        var urp14Reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit",
            [new ShaderPreviewSubShader(new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" }, "", [urp14PassDef])]);
        var (urp14FpKeywords, _) = ShaderPreviewService.BuildScene3DPassKeywords(
            urp14Reader, urp14PassDef, RenderPipelineKind.Urp, new HashSet<string>(StringComparer.Ordinal), emptyValues, fpOptions);
        Assert.Contains("_FORWARD_PLUS", urp14FpKeywords);
        Assert.DoesNotContain("_ADDITIONAL_LIGHTS", urp14FpKeywords);

        // Case B: Forward mode with <= 8 lights, <= 2 probes, decals & SSAO disabled
        var fwdUrp = new Scene3DUrpRendererSettings(
            RenderingMode: 0, DecalTechnique: 0, DBufferSurfaceData: 0, DecalLayers: false,
            DecalNormalBlend: 0, DecalMaxDrawDistance: 0f,
            SsaoEnabled: false, SsaoIntensity: 0f, SsaoRadius: 0.35f, SsaoDirectLightingStrength: 0f,
            ReflectionProbeBlending: true, ReflectionProbeBoxProjection: true, ReflectionProbeAtlas: false);
        var fwdOptions = new Scene3DShaderPrepareOptions(EnableAdditionalLights: true)
        {
            UrpSettings = fwdUrp,
            AdditionalLightCount = 4,
            ReflectionProbeCount = 2
        };

        var (fwdKeywords, _) = ShaderPreviewService.BuildScene3DPassKeywords(
            reader, passDef, RenderPipelineKind.Urp,
            new HashSet<string>(["_DBUFFER_MRT3", "_SCREEN_SPACE_OCCLUSION", "_DECAL_LAYERS"], StringComparer.Ordinal),
            emptyValues,
            fwdOptions);

        Assert.Contains("_ADDITIONAL_LIGHTS", fwdKeywords);
        Assert.DoesNotContain("_CLUSTER_LIGHT_LOOP", fwdKeywords);
        Assert.DoesNotContain("_FORWARD_PLUS", fwdKeywords);
        Assert.Contains("_REFLECTION_PROBE_BLENDING", fwdKeywords);
        Assert.Contains("_REFLECTION_PROBE_BOX_PROJECTION", fwdKeywords);
        Assert.DoesNotContain("_DBUFFER_MRT3", fwdKeywords);
        Assert.DoesNotContain("_DECAL_LAYERS", fwdKeywords);
        Assert.DoesNotContain("_SCREEN_SPACE_OCCLUSION", fwdKeywords);
    }

    [Fact]
    public void ForwardPlusClusterBuilder_PacksMultiClusterZBinsAndTilesAndKeepsSmallSceneFallback()
    {
        // Camera at origin looking down +Z in Unity LH space (view space looks down -Z, so world (x,y,z) -> view (x,y,-z)).
        // ProjectionLH maps view (-z > 0) into NDC with 90-degree FOV (aspect 16:9).
        var viewLH = new NMatrix(
            1, 0, 0, 0,
            0, 1, 0, 0,
            0, 0, -1, 0,
            0, 0, 0, 1);
        float near = 0.5f;
        float far = 200f;
        var projLH = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 2f, 16f / 9f, near, far);
        var clusterCam = new ForwardPlusClusterCamera(viewLH, projLH, near, far, IsOrthographic: false, FlipScreenY: false, TileCountX: 16, TileCountY: 9, MaxZBins: 64);

        // 1) Small scene (<= 8 entities): keeps conservative 1-cluster fallback
        var fewLights = Enumerable.Range(0, 4).Select(i => MakePointLightRH(x: 0f, y: 0f, z: 5f + i * 5f, range: 4f)).ToArray();
        var packedSmall = UrpRenderPipelineProvider.PackAdditionalLights(
            fewLights, linearColorSpace: true, reflectionProbeCount: 1, additionalLightStride: 84,
            clusterCamera: clusterCam, probeBounds: [new ForwardPlusProbeBounds(new NVector3(-2, -2, 2), new NVector3(2, 2, 6))]);
        Assert.Equal(new NVector4(1f, 1f, 0f, 0f), packedSmall.FpParams2);

        // 2) Large scene (10 punctual lights + 3 reflection probes = 13 > 8 entities)
        // Note: MakePointLightRH negates X to convert RH -> LH; so RH (+X) => LH (-X, left side of screen)!
        var manyLights = new List<Scene3DLightInfo>
        {
            // Light 0: near-left (LH x = -4, y = 0, z = 4, radius = 1.5)
            MakePointLightRH(x: +4f, y: 0f, z: 4f, range: 1.5f),
            // Light 1: far-right (LH x = +40, y = 0, z = 60, radius = 3.0)
            MakePointLightRH(x: -40f, y: 0f, z: 60f, range: 3.0f)
        };
        for (int i = 2; i < 10; i++)
        {
            manyLights.Add(MakePointLightRH(x: 0f, y: 5f, z: 15f + i * 2f, range: 2f));
        }

        var probes = new[]
        {
            // Probe 0: near center [z = 2..5]
            new ForwardPlusProbeBounds(new NVector3(-1f, -1f, 2f), new NVector3(1f, 1f, 5f)),
            // Probe 1: far center [z = 90..110]
            new ForwardPlusProbeBounds(new NVector3(-5f, -5f, 90f), new NVector3(5f, 5f, 110f)),
            // Probe 2: mid upper-right [x = 15..25, y = 10..20, z = 30..40]
            new ForwardPlusProbeBounds(new NVector3(15f, 10f, 30f), new NVector3(25f, 20f, 40f))
        };

        var packed = UrpRenderPipelineProvider.PackAdditionalLights(
            manyLights, linearColorSpace: true, reflectionProbeCount: probes.Length, additionalLightStride: 84,
            clusterCamera: clusterCam, probeBounds: probes);

        Assert.True(packed.FpParams0.X > 0f); // positive zBinScale
        Assert.Equal(10f, packed.FpParams0.Z); // punctualCount
        Assert.Equal(16f, packed.FpParams1.X);
        Assert.Equal(9f, packed.FpParams1.Y);
        Assert.Equal(16f, packed.FpParams1.Z);
        Assert.Equal(1f, packed.FpParams1.W); // 13 entities -> 1 word
        Assert.Equal(64f, packed.FpParams2.X);
        Assert.Equal(144f, packed.FpParams2.Y);

        // Near-left query (viewZ = 4, u ~ 0.22, v = 0.5): must contain light 0 and NOT light 1 or far probe 1!
        var (nearLeftLights, nearLeftProbes) = UrpRenderPipelineProvider.EvaluateForwardPlusClusterAtPoint(
            packed, viewZ: 4f, screenU: 0.22f, screenV: 0.5f, isOrthographic: false);
        Assert.Contains(0, nearLeftLights);
        Assert.DoesNotContain(1, nearLeftLights);
        Assert.DoesNotContain(1, nearLeftProbes);

        // Far-right query (viewZ = 60, u ~ 0.69, v = 0.5): must contain light 1 and NOT light 0!
        var (farRightLights, _) = UrpRenderPipelineProvider.EvaluateForwardPlusClusterAtPoint(
            packed, viewZ: 60f, screenU: 0.69f, screenV: 0.5f, isOrthographic: false);
        Assert.Contains(1, farRightLights);
        Assert.DoesNotContain(0, farRightLights);

        // Far-center query (viewZ = 100, u = 0.5, v = 0.5): must contain probe 1 and NOT probe 0!
        var (_, farCenterProbes) = UrpRenderPipelineProvider.EvaluateForwardPlusClusterAtPoint(
            packed, viewZ: 100f, screenU: 0.5f, screenV: 0.5f, isOrthographic: false);
        Assert.Contains(1, farCenterProbes);
        Assert.DoesNotContain(0, farCenterProbes);
    }

    [Fact]
    public void UrpDecalAngleFadePassesDepthNormalsDynamicTexturesAndDualProbes_MatchContracts()
    {
        // 1. Squared URP angle-fade formula & _DecalLayerMaskFromDecal & unity_LightData
        var decalInfo = new Scene3DHdrpDecalProjectorInfo(
            Name: "TestDecal", GameObjectPathId: 1L, Layer: 0,
            MaterialName: "M", MaterialSourceFileName: "f", MaterialOriginalPath: "p", MaterialPathId: 2L,
            DecalToWorldLH: NMatrix.Identity, ResolvedRotationLH: NQuaternion.Identity,
            WorldBoundsMinLH: -NVector3.One, WorldBoundsMaxLH: NVector3.One, BoundingCenterLH: NVector3.Zero, BoundingRadius: 2f,
            DrawDistance: 100f, FadeScale: 0.8f, StartAngleFade: 36f, EndAngleFade: 90f,
            UVScale: new NVector2(2f, 3f), UVBias: new NVector2(0.1f, 0.2f), FadeFactor: 0.75f,
            DecalLayerMask: 0x0000000Cu, AffectsTransparency: false, ScaleMode: 0,
            Size: NVector3.One, Offset: NVector3.Zero, SourceFileName: "level0");

        Assert.True(UrpRenderPipelineProvider.ComputeDecalProjectorDrawParams(
            in decalInfo, new NVector3(0f, 0f, -10f), globalMaxDrawDistance: 500f, materialDecalBlend: 1f, out var drawParams));
        float angleStart = 36f / 180f;
        float angleEnd = 90f / 180f;
        float range = MathF.Max(0.0001f, angleEnd - angleStart);
        float expectedAngleX = 1f - (0.25f - angleStart) / range;
        float expectedAngleY = -0.25f / range;
        Assert.Equal(expectedAngleX, drawParams.NormalToWorld.M42, 5);
        Assert.Equal(expectedAngleY, drawParams.NormalToWorld.M43, 5);
        Assert.Equal(BitConverter.UInt32BitsToSingle(0x0000000Cu), drawParams.DecalLayerMaskFloat);
        Assert.Equal(new NVector4(1f, 1f, 1f, 0f), drawParams.UnityLightData);

        var disabledAngleFade = decalInfo with { StartAngleFade = 180f, EndAngleFade = 180f };
        Assert.True(UrpRenderPipelineProvider.ComputeDecalProjectorDrawParams(
            in disabledAngleFade, new NVector3(0f, 0f, -10f), globalMaxDrawDistance: 500f, materialDecalBlend: 1f, out var noAngleParams));
        Assert.Equal(0f, noAngleParams.NormalToWorld.M42);
        Assert.Equal(0f, noAngleParams.NormalToWorld.M43);

        // 2. PrepareUrpDecalProjectorFromReader (DBuffer + Emissive vs ScreenSpace + NormalBlend)
        var dummyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var dBufferPass = new SyntheticPassDef("DBufferProjector", "DBufferProjector", new ShaderPreviewState(),
            [([], dummyStage)], [([], dummyStage), (["_DECAL_LAYERS"], dummyStage)]);
        var emissivePass = new SyntheticPassDef("DecalProjectorForwardEmissive", "DecalProjectorForwardEmissive", new ShaderPreviewState(),
            [([], dummyStage)], [([], dummyStage)]);
        var ssPass = new SyntheticPassDef("DecalScreenSpaceProjector", "DecalScreenSpaceProjector", new ShaderPreviewState(),
            [([], dummyStage)],
            [
                ([], dummyStage),
                (["_DECAL_NORMAL_BLEND_LOW"], dummyStage),
                (["_DECAL_NORMAL_BLEND_MEDIUM"], dummyStage),
                (["_DECAL_NORMAL_BLEND_HIGH"], dummyStage)
            ]);
        var decalSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [dBufferPass, emissivePass, ssPass]);
        var decalReader = new SyntheticShaderPreviewReader("Shader Graphs/URPDecal", [decalSub]);

        var dBufferSettings = new Scene3DUrpRendererSettings(0, DecalTechnique: 1, DBufferSurfaceData: 2, DecalLayers: true, DecalNormalBlend: 1, 500f, false, 0f, 0.35f, 0f, true, true, false);
        var preparedDBuffer = ShaderPreviewService.PrepareUrpDecalProjectorFromReader(
            decalReader, sceneOptions: new Scene3DShaderPrepareOptions { UrpSettings = dBufferSettings });
        var dBufferMainDraw = preparedDBuffer.Operations.OfType<ShaderPreviewDraw>().First();
        Assert.Equal("DBufferProjector", dBufferMainDraw.Pass.LightMode);
        Assert.NotNull(preparedDBuffer.UrpDecalEmissiveDraw);
        Assert.Equal("DecalProjectorForwardEmissive", preparedDBuffer.UrpDecalEmissiveDraw!.Pass.LightMode);

        var ssSettings = dBufferSettings with { DecalTechnique = 2, DecalNormalBlend = 2 };
        var preparedSS = ShaderPreviewService.PrepareUrpDecalProjectorFromReader(
            decalReader, sceneOptions: new Scene3DShaderPrepareOptions { UrpSettings = ssSettings });
        var ssMainDraw = preparedSS.Operations.OfType<ShaderPreviewDraw>().First();
        Assert.Equal("DecalScreenSpaceProjector", ssMainDraw.Pass.LightMode);
        Assert.Contains("_DECAL_NORMAL_BLEND_HIGH", ssMainDraw.Pass.Keywords);
        Assert.Null(preparedSS.UrpDecalEmissiveDraw);

        // 3. Opaque URP material DepthNormals pass prepared only when UrpSettings.RequiresDepthNormalsPrepass is true
        var fwdPass = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(), [([], dummyStage)], [([], dummyStage)]);
        var depthNormalsPass = new SyntheticPassDef("DepthNormals", "DepthNormals", new ShaderPreviewState(), [([], dummyStage)], [([], dummyStage)]);
        var litSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [fwdPass, depthNormalsPass]);
        var litReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [litSub]);

        var litNoPrepass = ShaderPreviewService.PrepareFromReader(litReader,
            sceneOptions: new Scene3DShaderPrepareOptions { UrpSettings = dBufferSettings with { DecalTechnique = 0, SsaoEnabled = false } });
        Assert.Null(litNoPrepass.UrpDepthNormalsDraw);

        var litWithPrepass = ShaderPreviewService.PrepareFromReader(litReader,
            sceneOptions: new Scene3DShaderPrepareOptions { UrpSettings = dBufferSettings with { DecalTechnique = 0, SsaoEnabled = true } });
        Assert.NotNull(litWithPrepass.UrpDepthNormalsDraw);
        Assert.Equal("DepthNormals", litWithPrepass.UrpDepthNormalsDraw!.Pass.LightMode);

        // 4. Distinct UrpDynamicTextureKind classifications
        Assert.Equal(UrpDynamicTextureKind.UrpDBuffer0, ShaderPreviewService.ClassifyUrpDynamicTexture("_DBufferTexture0", ShaderPreviewTextureDimension.Texture2D));
        Assert.Equal(UrpDynamicTextureKind.UrpDBuffer1, ShaderPreviewService.ClassifyUrpDynamicTexture("_DBufferTexture1", ShaderPreviewTextureDimension.Texture2D));
        Assert.Equal(UrpDynamicTextureKind.UrpDBuffer2, ShaderPreviewService.ClassifyUrpDynamicTexture("_DBufferTexture2", ShaderPreviewTextureDimension.Texture2D));
        Assert.Equal(UrpDynamicTextureKind.CameraNormalsTexture, ShaderPreviewService.ClassifyUrpDynamicTexture("_CameraNormalsTexture", ShaderPreviewTextureDimension.Texture2D));
        Assert.Equal(UrpDynamicTextureKind.RenderingLayersTexture, ShaderPreviewService.ClassifyUrpDynamicTexture("_RenderingLayersTexture", ShaderPreviewTextureDimension.Texture2D));
        Assert.Equal(UrpDynamicTextureKind.ScreenSpaceOcclusion, ShaderPreviewService.ClassifyUrpDynamicTexture("_ScreenSpaceOcclusionTexture", ShaderPreviewTextureDimension.Texture2D));
        Assert.Equal(UrpDynamicTextureKind.SpecCube0, ShaderPreviewService.ClassifyUrpDynamicTexture("unity_SpecCube0", ShaderPreviewTextureDimension.Cube));
        Assert.Equal(UrpDynamicTextureKind.SpecCube1, ShaderPreviewService.ClassifyUrpDynamicTexture("unity_SpecCube1", ShaderPreviewTextureDimension.Cube));
        Assert.Equal(UrpDynamicTextureKind.GlossyEnvironmentCube, ShaderPreviewService.ClassifyUrpDynamicTexture("_GlossyEnvironmentCubeMap", ShaderPreviewTextureDimension.Cube));
        Assert.Equal(UrpDynamicTextureKind.ReflectionProbeAtlas, ShaderPreviewService.ClassifyUrpDynamicTexture("urp_ReflProbes_Atlas", ShaderPreviewTextureDimension.Texture2D));

        // 5. Dual reflection probe uniform packing
        var dual = UrpRenderPipelineProvider.PackDualReflectionProbeUniforms(
            boxMin0LH: new NVector3(-5f, -5f, -5f),
            boxMax0LH: new NVector3(5f, 5f, 5f),
            probePos0LH: new NVector3(0f, 1f, 0f),
            rotation0: NQuaternion.Identity,
            blendDistance0: 1f,
            boxProjection0: true,
            importance0: 2,
            hdr0: new NVector4(1f, 1f, 0f, 0f),
            hasSecondProbe: true,
            boxMin1LH: new NVector3(-10f, -10f, -10f),
            boxMax1LH: new NVector3(10f, 10f, 10f),
            probePos1LH: new NVector3(8f, 1f, 0f),
            rotation1: new NQuaternion(0f, 0.70710677f, 0f, 0.70710677f),
            blendDistance1: 0f,
            boxProjection1: true,
            importance1: 1,
            hdr1: new NVector4(1.2f, 1f, 0f, 0f),
            blendWeight0: 0.65f);

        Assert.Equal(0.65f, dual.SpecCube0BoxMin.W, 4);
        Assert.Equal(1f, dual.SpecCube1BoxMin.W, 4); // importance0 >= importance1 -> +1
        Assert.True(dual.SpecCube0BoxMax.W >= 1e-4f);
        Assert.True(dual.SpecCube1BoxMax.W >= 1e-4f);
        Assert.Equal(0.70710677f, dual.SpecCube1Rotation.Y, 4);
    }

    [Fact]
    public void UrpIsColorPass_FallsBackToCustomLightModeOnlyWhenNoStandardColorPassExists()
    {
        var dummyStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var customPass = new SyntheticPassDef("CustomColor", "UseColorTexture", new ShaderPreviewState(), [([], dummyStage)], [([], dummyStage)]);
        var shadowPass = new SyntheticPassDef("ShadowCaster", "ShadowCaster", new ShaderPreviewState(), [([], dummyStage)], [([], dummyStage)]);
        var depthPass = new SyntheticPassDef("DepthOnly", "DepthOnly", new ShaderPreviewState(), [([], dummyStage)], [([], dummyStage)]);
        var forwardPass = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(), [([], dummyStage)], [([], dummyStage)]);

        var customOnlySub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [customPass, shadowPass, depthPass]);
        var customReader = new SyntheticShaderPreviewReader("Custom/UseColorTexture", [customOnlySub]);

        Assert.True(UrpRenderPipelineProvider.Instance.IsColorPass(customReader, customPass, customOnlySub.Passes, BuiltInLightingPass.None, 0));
        Assert.False(UrpRenderPipelineProvider.Instance.IsColorPass(customReader, shadowPass, customOnlySub.Passes, BuiltInLightingPass.None, 1));
        Assert.False(UrpRenderPipelineProvider.Instance.IsColorPass(customReader, depthPass, customOnlySub.Passes, BuiltInLightingPass.None, 2));

        var standardPlusCustomSub = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [forwardPass, customPass, shadowPass]);
        var standardReader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [standardPlusCustomSub]);

        Assert.True(UrpRenderPipelineProvider.Instance.IsColorPass(standardReader, forwardPass, standardPlusCustomSub.Passes, BuiltInLightingPass.None, 0));
        Assert.False(UrpRenderPipelineProvider.Instance.IsColorPass(standardReader, customPass, standardPlusCustomSub.Passes, BuiltInLightingPass.None, 1));
        Assert.False(UrpRenderPipelineProvider.Instance.IsColorPass(standardReader, shadowPass, standardPlusCustomSub.Passes, BuiltInLightingPass.None, 2));
    }

    // =========================================================================
    // 5. RenderTexture 2D Fallback + Standalone .assets LRU Floor + Concurrency
    // =========================================================================

    [Fact]
    public void PrepareMaterial_WithRenderTextureSlot_UsesNeutral2DFallbackWithoutThrowing()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "sharedassets0.assets", majorVersion: 2022, minorVersion: 3);

        // Register a ClassIDType.RenderTexture (id = 84) as plain AssetStudio.Object (exact runtime representation).
        var rtInfo = new ObjectInfo { m_PathID = 8400L, classID = (int)ClassIDType.RenderTexture };
        file.m_Objects.Add(rtInfo);
        file.ObjectInfoDic[8400L] = rtInfo;
        var rtObject = (AssetStudio.Object)RuntimeHelpers.GetUninitializedObject(typeof(AssetStudio.Object));
        rtObject.assetsFile = file;
        rtObject.m_PathID = 8400L;
        rtObject.type = ClassIDType.RenderTexture;
        file.AddObject(rtObject);

        var material = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        material.assetsFile = file;
        material.m_PathID = 8401L;
        material.type = ClassIDType.Material;
        material.m_Name = "SnowSurfaceWithRenderTexture";
        material.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs =
            [
                new KeyValuePair<string, UnityTexEnv>("_BaseMap", new UnityTexEnv(
                    new PPtr<Texture>(0, 8400L, file),
                    new AssetStudio.Vector2(1f, 1f),
                    new AssetStudio.Vector2(0f, 0f)))
            ],
            m_Floats = [],
            m_Ints = [],
            m_Colors = []
        };
        material.m_ValidKeywords = [];
        file.AddObject(material);

        var psStage = new ShaderPreviewStage(
            "DXBC"u8.ToArray(),
            [],
            [new ShaderPreviewTextureBinding("_BaseMap", 0, 0, ShaderPreviewTextureDimension.Texture2D)]);
        var vsStage = new ShaderPreviewStage("DXBC"u8.ToArray(), [], []);
        var passDef = new SyntheticPassDef("ForwardLit", "UniversalForward", new ShaderPreviewState(),
            [([], vsStage)], [([], psStage)]);
        var subShader = new ShaderPreviewSubShader(
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase) { ["RenderPipeline"] = "UniversalPipeline" },
            "",
            [passDef]);
        var reader = new SyntheticShaderPreviewReader("Universal Render Pipeline/Lit", [subShader]);

        // Must NOT throw Scene3DMaterialTextureException; binds a safe neutral 2D fallback texture!
        var scene = ShaderPreviewService.PrepareFromReader(reader, material);
        Assert.True(scene.Textures.TryGetValue("_BaseMap", out var boundTex));
        Assert.Equal(ShaderPreviewTextureDimension.Texture2D, boundTex.Dimension);
        Assert.True(boundTex.Width >= 1 && boundTex.Height >= 1);
        Assert.NotEmpty(boundTex.Pixels);
    }

    [Fact]
    public void StandaloneFileStreamAssetsLruFloor_ExemptsUpToThreeFilesAndEvictsFourthSafelyUnderConcurrency()
    {
        Assert.Equal(3, Scene3DShaderAssetSession.StandaloneFileStreamAssetsLruFloor);

        string tempDir = Path.Combine(Path.GetTempPath(), $"urp_assets_lru_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            // Create 4 standalone FileStream-backed .assets files, each with ~400 objects (~102 KB estimated header > 80 KB byte cap).
            var paths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var assetsPayload = Enumerable.Range(1, 400).Select(i => ((long)i, $"Doc_{i}", "payload")).ToArray();
            byte[] sfBytes = SyntheticSerializedFile.BuildTextAssets(assetsPayload, out _);
            for (int f = 0; f < 4; f++)
            {
                string fileName = $"standalone_{f}.assets";
                string fullPath = Path.Combine(tempDir, fileName);
                File.WriteAllBytes(fullPath, sfBytes);
                paths[fileName] = fullPath;
            }

            using var mainManager = new AssetsManager { LazyLoading = true };
            var snapshot = new Scene3DPreviewSnapshot { SceneTitle = "StandaloneLruFloorScene" };
            var cache = new ShaderPreviewSceneCache();
            const long tightByteCap = 80L * 1024;

            using var session = new Scene3DShaderAssetSession(
                mainManager,
                fileName => paths.TryGetValue(fileName, out var p) ? p : null,
                maxOpenBundles: 8,
                maxOpenBundleBytes: tightByteCap);

            Scene3DRenderItem MakeProbeItem(int fileIdx) => new()
            {
                Index = fileIdx,
                Name = $"Probe_{fileIdx}",
                MaterialName = $"MissingMat_{fileIdx}",
                MaterialSourceFileName = $"standalone_{fileIdx}.assets",
                MaterialPathId = 999999L
            };

            // Open standalone .assets #0, #1, #2: all 3 exceed tightByteCap, yet all 3 are exempt from byte-cap eviction!
            for (int f = 0; f < 3; f++)
            {
                _ = session.TryPrepareMaterial(snapshot, MakeProbeItem(f), cache, CancellationToken.None);
            }

            Assert.Equal(3, session.OpenBundleCount);
            Assert.Equal(0, session.TotalEvictedBundleCount);
            Assert.Equal(0L, session.OpenByteCapUsedBytes);
            Assert.True(session.OpenBundleEstimatedBytes > tightByteCap);

            // Opening standalone .assets #3 exceeds the 3-file floor -> oldest standalone .assets is evicted cleanly.
            _ = session.TryPrepareMaterial(snapshot, MakeProbeItem(3), cache, CancellationToken.None);
            session.TrimToCapacity();
            Assert.True(session.TotalEvictedBundleCount >= 1);
            Assert.Equal(3, session.OpenBundleCount);

            // Concurrent parallel lookups across all 4 files must never throw ArgumentOutOfRangeException or race.
            Parallel.For(0, 64, i =>
            {
                _ = session.TryPrepareMaterial(snapshot, MakeProbeItem(i % 4), cache, CancellationToken.None);
            });
        }
        finally
        {
            if (Directory.Exists(tempDir))
                Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void Scene3DTerrainMaterial_UsesStandardTerrainControlSplat_DetectsCustomTerrainShadersOmittingControlProperty()
    {
        var cache = new ShaderPreviewSceneCache();

        static Shader CreateParsedShader(string[] propNames, string[] passBindingNames)
        {
            var shader = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
            var parsed = (SerializedShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedShader));
            var propInfo = (SerializedProperties)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperties));
            propInfo.m_Props = propNames.Select(name =>
            {
                var prop = (SerializedProperty)RuntimeHelpers.GetUninitializedObject(typeof(SerializedProperty));
                prop.m_Name = name;
                return prop;
            }).ToArray();

            var pass = (SerializedPass)RuntimeHelpers.GetUninitializedObject(typeof(SerializedPass));
            pass.m_NameIndices = passBindingNames.Select((name, idx) => new KeyValuePair<string, int>(name, idx)).ToArray();

            var subShader = (SerializedSubShader)RuntimeHelpers.GetUninitializedObject(typeof(SerializedSubShader));
            subShader.m_Passes = [pass];

            parsed.m_PropInfo = propInfo;
            parsed.m_SubShaders = [subShader];
            shader.m_ParsedForm = parsed;
            return shader;
        }

        // Standard URP/Built-in terrain shader declares _Control in m_PropInfo.
        var standardTerrain = CreateParsedShader(["_Control", "_Splat0", "_Splat1"], ["_Control", "_Splat0"]);
        Assert.True(Scene3DShaderAssetSession.UsesStandardTerrainControlSplat(standardTerrain, cache));

        // Custom terrain shader omits _Control from m_PropInfo (injected by Unity MaterialPropertyBlock)
        // while declaring _Splat0.._Splat3.
        var customSplatPropOnly = CreateParsedShader(["_Splat0", "_Splat1", "_Splat2", "_Splat3"], ["_BaseColor"]);
        Assert.True(Scene3DShaderAssetSession.UsesStandardTerrainControlSplat(customSplatPropOnly, cache));

        // Custom terrain shader omits both from m_PropInfo but binds _Control or _Splat0 in compiled pass name indices.
        var controlInPassOnly = CreateParsedShader(["_BaseColor"], ["_Control", "_Control_TexelSize"]);
        Assert.True(Scene3DShaderAssetSession.UsesStandardTerrainControlSplat(controlInPassOnly, cache));

        var splatInPassOnly = CreateParsedShader(["_BaseColor"], ["_Splat0"]);
        Assert.True(Scene3DShaderAssetSession.UsesStandardTerrainControlSplat(splatInPassOnly, cache));

        // Non-splat custom material applied to a Terrain must not be forced through control/splat binding.
        var nonSplatCustom = CreateParsedShader(["_BaseMap", "_BaseColor"], ["_BaseMap", "_BaseColor"]);
        Assert.False(Scene3DShaderAssetSession.UsesStandardTerrainControlSplat(nonSplatCustom, cache));

        // Legacy text-script shader fallback resolves through ShaderPreviewSceneCache.GetOrAddReader.
        using var manager = new AssetsManager();
        var syntheticFile = CreateSyntheticSerializedFile(manager, "legacy_terrain.assets", majorVersion: 5, minorVersion: 4);

        var scriptWithSplat = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        scriptWithSplat.assetsFile = syntheticFile;
        scriptWithSplat.m_PathID = 9001L;
        scriptWithSplat.m_Script = [1];
        Assert.True(ShaderPreviewSceneCache.TryCreateReaderKey(scriptWithSplat, out var splatKey));
        cache.GetOrAddReader(
            splatKey,
            () => new SyntheticShaderPreviewReader(
                "Custom/LegacyTerrain",
                [],
                new Dictionary<string, string>(StringComparer.Ordinal) { ["_Splat0"] = "white" }));
        Assert.True(Scene3DShaderAssetSession.UsesStandardTerrainControlSplat(scriptWithSplat, cache));

        var scriptNonTerrain = (Shader)RuntimeHelpers.GetUninitializedObject(typeof(Shader));
        scriptNonTerrain.assetsFile = syntheticFile;
        scriptNonTerrain.m_PathID = 9002L;
        scriptNonTerrain.m_Script = [1];
        Assert.True(ShaderPreviewSceneCache.TryCreateReaderKey(scriptNonTerrain, out var plainKey));
        cache.GetOrAddReader(
            plainKey,
            () => new SyntheticShaderPreviewReader(
                "Custom/PlainUnlit",
                [],
                new Dictionary<string, string>(StringComparer.Ordinal) { ["_MainTex"] = "white" }));
        Assert.False(Scene3DShaderAssetSession.UsesStandardTerrainControlSplat(scriptNonTerrain, cache));
    }

    [Fact]
    public void UrpBloomParameters_ScatterLerpAndLuminanceNormalizedTint_MatchUnityUrp()
    {
        Assert.Equal(0.05f, D3D11ShaderPreviewRenderer.SceneRenderer.ComputeUrpBloomScatterLerp(0f), 5);
        Assert.Equal(0.95f, D3D11ShaderPreviewRenderer.SceneRenderer.ComputeUrpBloomScatterLerp(1f), 5);
        Assert.Equal(0.68f, D3D11ShaderPreviewRenderer.SceneRenderer.ComputeUrpBloomScatterLerp(0.7f), 5);
        Assert.Equal(0.68f, D3D11ShaderPreviewRenderer.SceneRenderer.ComputeUrpBloomScatterLerp(float.NaN), 5);
        Assert.Equal(0.05f, D3D11ShaderPreviewRenderer.SceneRenderer.ComputeUrpBloomScatterLerp(-0.5f), 5);
        Assert.Equal(0.95f, D3D11ShaderPreviewRenderer.SceneRenderer.ComputeUrpBloomScatterLerp(2.0f), 5);

        var whiteNorm = D3D11ShaderPreviewRenderer.SceneRenderer.NormalizeUrpBloomTintLinear(NVector3.One);
        Assert.Equal(1f, whiteNorm.X, 4);
        Assert.Equal(1f, whiteNorm.Y, 4);
        Assert.Equal(1f, whiteNorm.Z, 4);

        var warmNorm = D3D11ShaderPreviewRenderer.SceneRenderer.NormalizeUrpBloomTintLinear(new NVector3(0.966f, 1.0f, 0.714f));
        float warmLuma = warmNorm.X * 0.2126729f + warmNorm.Y * 0.7151522f + warmNorm.Z * 0.0721750f;
        Assert.Equal(1f, warmLuma, 4);

        var blueNorm = D3D11ShaderPreviewRenderer.SceneRenderer.NormalizeUrpBloomTintLinear(new NVector3(0f, 0f, 0.5f));
        float blueLuma = blueNorm.X * 0.2126729f + blueNorm.Y * 0.7151522f + blueNorm.Z * 0.0721750f;
        Assert.Equal(1f, blueLuma, 4);
        Assert.True(blueNorm.Z > 10f);

        var zeroFallback = D3D11ShaderPreviewRenderer.SceneRenderer.NormalizeUrpBloomTintLinear(NVector3.Zero);
        Assert.Equal(NVector3.One, zeroFallback);
    }

    // =========================================================================
    // Synthetic Unity Asset Builders (Zero External Dependencies)
    // =========================================================================

    private static SerializedFile CreateSyntheticSerializedFile(
        AssetsManager manager,
        string fileName,
        int majorVersion = 2022,
        int minorVersion = 3)
    {
        var file = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        file.assetsManager = manager;
        file.fileName = fileName;
        file.originalPath = fileName;
        file.fullName = fileName;
        file.version = [majorVersion, minorVersion, 0, 1];
        file.buildType = new BuildType("f");
        file.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        file.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        file.m_Objects = [];
        file.m_Types = [];
        file.m_Externals = [];
        file.Objects = [];
        file.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        file.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        file.reader = new FileReader(fileName, new MemoryStream()) { Endian = EndianType.LittleEndian };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(file, new object());
        manager.assetsFileList.Add(file);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return file;
    }

    private static MonoScript AddMonoScript(SerializedFile file, long pathId, string ns, string className)
    {
        var script = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        script.assetsFile = file;
        script.m_PathID = pathId;
        script.type = ClassIDType.MonoScript;
        script.m_Name = className;
        script.m_Namespace = ns;
        script.m_ClassName = className;
        script.m_AssemblyName = "Unity.RenderPipelines.Universal.Runtime.dll";
        file.AddObject(script);
        var info = new ObjectInfo { m_PathID = pathId, classID = (int)ClassIDType.MonoScript };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
        return script;
    }

    private static Material AddStubMaterial(SerializedFile file, long pathId, string name)
    {
        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.assetsFile = file;
        mat.m_PathID = pathId;
        mat.type = ClassIDType.Material;
        mat.m_Name = name;
        file.AddObject(mat);
        var info = new ObjectInfo { m_PathID = pathId, classID = (int)ClassIDType.Material };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
        return mat;
    }

    private static MonoBehaviour CreateStrippedUrpPipelineAsset(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        string name,
        int assetVersion,
        (int FileId, long PathId)[] renderers,
        int defaultRendererIndex,
        bool requireDepthTexture,
        bool requireOpaqueTexture,
        bool supportsHdr,
        int colorGradingMode,
        bool probeBlending,
        bool probeBoxProjection,
        bool probeAtlas,
        (int FileId, long PathId)? defaultVolumeProfile,
        string oldTypeHashHex = PlayerRenderPipelineSettings.Urp14PipelineAssetTypeHash)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        WriteMonoBehaviourHeader(w, gameObjectPathId: 0, scriptFileId: 0, scriptPathId: scriptPathId, name: name);
        w.Write(assetVersion);
        w.Write(assetVersion);
        w.Write(1);
        WritePPtr(w, 0, 0);
        w.Write(renderers.Length);
        foreach (var (fid, pid) in renderers)
            WritePPtr(w, fid, pid);

        int postLen = assetVersion >= 12 ? 320 : 284;
        byte[] post = new byte[postLen];
        BitConverter.TryWriteBytes(post.AsSpan(0, 4), defaultRendererIndex);
        post[4] = requireDepthTexture ? (byte)1 : (byte)0;
        post[8] = requireOpaqueTexture ? (byte)1 : (byte)0;
        post[20] = supportsHdr ? (byte)1 : (byte)0;

        // AdditionalLightsShadowResolutionTierLow/Medium/High at +64, followed by probeBlending/boxProjection/atlas
        BitConverter.TryWriteBytes(post.AsSpan(64, 4), 256);
        BitConverter.TryWriteBytes(post.AsSpan(68, 4), 512);
        BitConverter.TryWriteBytes(post.AsSpan(72, 4), 1024);
        BitConverter.TryWriteBytes(post.AsSpan(76, 4), probeBlending ? 1 : 0);
        BitConverter.TryWriteBytes(post.AsSpan(80, 4), probeBoxProjection ? 1 : 0);
        if (assetVersion >= 12)
            BitConverter.TryWriteBytes(post.AsSpan(84, 4), probeAtlas ? 1 : 0);

        BitConverter.TryWriteBytes(post.AsSpan(212, 4), colorGradingMode);
        BitConverter.TryWriteBytes(post.AsSpan(216, 4), 32); // LUT size

        if (assetVersion >= 12 && defaultVolumeProfile.HasValue)
        {
            // Tail: m_VolumeFrameworkUpdateMode (4) + m_VolumeProfile PPtr (12) at postLen - 16
            BitConverter.TryWriteBytes(post.AsSpan(postLen - 16, 4), 0);
            BitConverter.TryWriteBytes(post.AsSpan(postLen - 12, 4), defaultVolumeProfile.Value.FileId);
            BitConverter.TryWriteBytes(post.AsSpan(postLen - 8, 8), defaultVolumeProfile.Value.PathId);
        }

        w.Write(post);
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), oldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedUniversalRendererData(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        string name,
        int prefixBytes,
        (int FileId, long PathId)[] features,
        int renderingMode,
        int tailOffsetBytes)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        WriteMonoBehaviourHeader(w, 0, 0, scriptPathId, name);
        if (prefixBytes > 0)
            w.Write(new byte[prefixBytes]);

        w.Write(features.Length);
        foreach (var (fid, pid) in features)
            WritePPtr(w, fid, pid);
        w.Write(features.Length);
        for (int i = 0; i < features.Length; i++)
            w.Write((long)(i + 10));

        // m_DefaultStencilState (24B) + m_ShadowTransparentReceive (4B)
        w.Write(0); // overrideStencilState
        w.Write(0); // stencilReference
        w.Write(8); // stencilCompareFunction
        w.Write(0); // passOperation
        w.Write(0); // failOperation
        w.Write(0); // zFailOperation
        w.Write(1); // m_ShadowTransparentReceive

        // m_RenderingMode .. m_IntermediateTextureMode (20B)
        w.Write(renderingMode);
        w.Write(1); // depthPrimingMode
        w.Write(0); // copyDepthMode
        w.Write(0); // accurateGbufferNormals
        w.Write(0); // intermediateTextureMode

        int extraTail = tailOffsetBytes - 20;
        if (extraTail > 0)
            w.Write(new byte[extraTail]);

        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedDecalRendererFeature(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        int bodySize,
        bool active,
        int technique,
        float maxDrawDistance,
        bool decalLayers,
        int surfaceData,
        int normalBlend)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, 0, scriptPathId, "DecalRendererFeature");

        w.Write(active ? (byte)1 : (byte)0);
        AlignWriter(w);
        w.Write(technique);
        w.Write(maxDrawDistance);
        w.Write(decalLayers ? (byte)1 : (byte)0);
        AlignWriter(w);
        w.Write(surfaceData);
        w.Write(normalBlend);
        if (bodySize > 24)
            w.Write(new byte[bodySize - 24]);

        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedSsaoFeature(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        bool urp14Layout,
        bool active,
        float intensity,
        float radius,
        float directLightingStrength)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, 0, scriptPathId, "ScreenSpaceAmbientOcclusion");

        w.Write(active ? (byte)1 : (byte)0);
        AlignWriter(w);
        if (urp14Layout)
            w.Write(1); // AOMethod = InterleavedGradient
        w.Write(0); // Downsample
        w.Write(0); // AfterOpaque
        w.Write(1); // Source = DepthNormals
        w.Write(1); // NormalSamples = Medium
        w.Write(intensity);
        w.Write(directLightingStrength);
        w.Write(radius);
        if (urp14Layout)
            w.Write(new byte[12]); // trailing 12B -> total 48B

        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedUniversalCameraData(
        SerializedFile file,
        long pathId,
        long gameObjectPathId,
        int scriptFileId,
        long scriptPathId,
        bool isOverlay,
        int rendererIndex,
        uint volumeLayerMask,
        (int FileId, long PathId) volumeTrigger,
        bool renderPostProcessing,
        int postCamerasBodyBytes,
        string oldTypeHashHex)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, gameObjectPathId, scriptFileId, scriptPathId, string.Empty);

        w.Write(1); // m_RenderShadows
        w.Write(2); // m_RequiresDepthTextureOption
        w.Write(2); // m_RequiresOpaqueTextureOption
        w.Write(isOverlay ? 1 : 0);
        w.Write(0); // m_Cameras count

        byte[] post = new byte[postCamerasBodyBytes];
        BitConverter.TryWriteBytes(post.AsSpan(0, 4), rendererIndex);
        BitConverter.TryWriteBytes(post.AsSpan(4, 4), volumeLayerMask);
        BitConverter.TryWriteBytes(post.AsSpan(8, 4), volumeTrigger.FileId);
        BitConverter.TryWriteBytes(post.AsSpan(12, 8), volumeTrigger.PathId);
        BitConverter.TryWriteBytes(post.AsSpan(20, 4), 0); // m_VolumeFrameworkUpdateModeOption
        post[24] = renderPostProcessing ? (byte)1 : (byte)0;
        w.Write(post);

        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), oldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedUrp17GlobalSettings(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        long defaultProfilePathId)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, 0, scriptPathId, "UniversalRenderPipelineGlobalSettings");

        // Synthetic ManagedReferencesRegistry entry matching Unity serialization
        w.Write(0); // m_AssetVersion
        WriteAlignedString(w, "URPDefaultVolumeProfileSettings");
        WriteAlignedString(w, UniversalNamespace);
        WriteAlignedString(w, "Unity.RenderPipelines.Universal.Runtime");
        w.Write(0); // m_Version inside URPDefaultVolumeProfileSettings
        WritePPtr(w, 0, defaultProfilePathId);

        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedVolumeProfile(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        string name,
        (int FileId, long PathId)[] components,
        int scriptFileId = 0)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, scriptFileId, scriptPathId, name);
        w.Write(components.Length);
        foreach (var (fid, pid) in components)
            WritePPtr(w, fid, pid);
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedTonemapping(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        int bodySize,
        int mode,
        int scriptFileId = 0)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, scriptFileId, scriptPathId, "Tonemapping");
        WriteAlignedBool(w, true);
        WriteAlignedBool(w, true);
        w.Write(mode);
        if (bodySize > 12)
            w.Write(new byte[bodySize - 12]);
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedColorAdjustments56(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        int scriptFileId,
        float? postExposure,
        float? contrast,
        NVector3? colorFilter,
        float? hueShift,
        float? saturation)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, scriptFileId, scriptPathId, "ColorAdjustments");
        WriteAlignedBool(w, true);
        WriteFloatParam(w, postExposure);
        WriteFloatParam(w, contrast);
        WriteColorParam(w, colorFilter);
        WriteFloatParam(w, hueShift);
        WriteFloatParam(w, saturation);
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedColorAdjustmentsUrp10(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        float? postExposure,
        float? contrast,
        NVector3? colorFilter,
        float? hueShift,
        float? saturation)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, 0, scriptPathId, "ColorAdjustments");
        WriteAlignedBool(w, true); // +4
        WriteFloatParam(w, postExposure); // +8 = 12
        WriteFloatParam(w, contrast); // +8 = 20
        w.Write(-100f);
        w.Write(100f); // +8 = 28
        WriteColorParam(w, colorFilter); // +20 = 48
        w.Write(new byte[16]); // URP 10 ColorParameter flags padding -> +16 = 64
        WriteFloatParam(w, hueShift); // +8 = 72
        w.Write(-180f);
        w.Write(180f); // +8 = 80
        WriteFloatParam(w, saturation); // +8 = 88
        w.Write(-100f);
        w.Write(100f); // +8 = 96B
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedBloom(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        int bodySize,
        float? threshold,
        float? intensity,
        float? scatter,
        float? clamp,
        NVector3? tintSrgb,
        int scriptFileId = 0)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, scriptFileId, scriptPathId, "Bloom");
        long bodyStart = ms.Position;
        WriteAlignedBool(w, true);
        if (bodySize is 116 or 124)
            WriteFloatParam(w, null); // obsolete skipIterations (8B)
        WriteFloatParam(w, threshold);
        WriteFloatParam(w, intensity);
        WriteFloatParam(w, scatter);
        WriteFloatParam(w, clamp);
        WriteColorParam(w, tintSrgb);
        int written = (int)(ms.Position - bodyStart);
        if (bodySize > written)
            w.Write(new byte[bodySize - written]);
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedVignette(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        int scriptFileId,
        NVector3? colorSrgb,
        NVector2? center,
        float? intensity,
        float? smoothness,
        bool? rounded)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, scriptFileId, scriptPathId, "Vignette");
        WriteAlignedBool(w, true); // 4
        WriteColorParam(w, colorSrgb); // 20
        WriteAlignedBool(w, center.HasValue); // 4
        w.Write(center?.X ?? 0.5f); // 4
        w.Write(center?.Y ?? 0.5f); // 4 -> 36
        WriteFloatParam(w, intensity); // 8 -> 44
        WriteFloatParam(w, smoothness); // 8 -> 52
        WriteAlignedBool(w, rounded.HasValue); // 4
        WriteAlignedBool(w, rounded ?? false); // 4 -> 60B
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedWhiteBalance(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        int scriptFileId,
        float? temperature,
        float? tint)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, scriptFileId, scriptPathId, "WhiteBalance");
        WriteAlignedBool(w, true);
        WriteFloatParam(w, temperature);
        WriteFloatParam(w, tint);
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedLiftGammaGain(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        int scriptFileId,
        NVector4? lift,
        NVector4? gamma,
        NVector4? gain)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, scriptFileId, scriptPathId, "LiftGammaGain");
        WriteAlignedBool(w, true);
        WriteVec4Param(w, lift);
        WriteVec4Param(w, gamma);
        WriteVec4Param(w, gain);
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static MonoBehaviour CreateStrippedShadowsMidtonesHighlights(
        SerializedFile file,
        long pathId,
        long scriptPathId,
        int scriptFileId,
        NVector4? shadows,
        NVector4? midtones,
        NVector4? highlights,
        float? shadowsStart,
        float? shadowsEnd,
        float? highlightsStart,
        float? highlightsEnd)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, 0, scriptFileId, scriptPathId, "ShadowsMidtonesHighlights");
        WriteAlignedBool(w, true);
        WriteVec4Param(w, shadows);
        WriteVec4Param(w, midtones);
        WriteVec4Param(w, highlights);
        WriteFloatParam(w, shadowsStart);
        WriteFloatParam(w, shadowsEnd);
        WriteFloatParam(w, highlightsStart);
        WriteFloatParam(w, highlightsEnd);
        return RegisterRawMonoBehaviour(file, pathId, ms.ToArray(), CustomOldTypeHashHex);
    }

    private static void AddSceneCamera(
        SerializedFile scene,
        long baseId,
        string name,
        int scriptFileId,
        long scriptPathId,
        int rendererIndex,
        bool renderPostProcessing)
    {
        long goId = baseId;
        long trId = baseId + 1;
        long camId = baseId + 2;
        long dataId = baseId + 3;

        var (go, tr) = CreateGameObjectAndTransform(scene, goId, trId, name, NVector3.Zero);
        var cam = (Camera)RuntimeHelpers.GetUninitializedObject(typeof(Camera));
        cam.assetsFile = scene;
        cam.m_PathID = camId;
        cam.type = ClassIDType.Camera;
        cam.m_GameObject = new PPtr<GameObject>(0, goId, scene);
        cam.m_Enabled = 1;
        cam.m_NearClipPlane = 0.3f;
        cam.m_FarClipPlane = 1000f;
        cam.m_FieldOfView = 60f;
        cam.m_CullingMask = uint.MaxValue;

        CreateStrippedUniversalCameraData(
            scene, dataId, goId, scriptFileId, scriptPathId,
            isOverlay: false, rendererIndex: rendererIndex, volumeLayerMask: uint.MaxValue,
            volumeTrigger: (0, 0L), renderPostProcessing: renderPostProcessing,
            postCamerasBodyBytes: 128, oldTypeHashHex: CustomOldTypeHashHex);

        go.m_Components =
        [
            new PPtr<Component>(0, trId, scene),
            new PPtr<Component>(0, camId, scene),
            new PPtr<Component>(0, dataId, scene)
        ];
        scene.AddObject(cam);
        var camInfo = new ObjectInfo { m_PathID = camId, classID = (int)ClassIDType.Camera };
        scene.m_Objects.Add(camInfo);
        scene.ObjectInfoDic[camId] = camInfo;
    }

    private static void AddSceneVolume(
        SerializedFile scene,
        long baseId,
        string name,
        int scriptFileId,
        long volumeScriptPathId,
        bool isGlobal,
        float priority,
        float blendDistance,
        float weight,
        long profilePathId,
        bool addMeshCollider = false,
        bool addBoxCollider = false)
    {
        long goId = baseId;
        long trId = baseId + 1;
        long volId = baseId + 2;
        var (go, _) = CreateGameObjectAndTransform(scene, goId, trId, name, NVector3.Zero);

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, goId, scriptFileId, volumeScriptPathId, string.Empty);
        // Volume 28B body: isGlobal(4B), priority(4F), blendDistance(4F), weight(4F), sharedProfile(12B PPtr)
        WriteAlignedBool(w, isGlobal);
        w.Write(priority);
        w.Write(blendDistance);
        w.Write(weight);
        WritePPtr(w, 0, profilePathId);
        RegisterRawMonoBehaviour(scene, volId, ms.ToArray(), CustomOldTypeHashHex);

        var comps = new List<PPtr<Component>>
        {
            new(0, trId, scene),
            new(0, volId, scene)
        };

        if (addMeshCollider)
        {
            long meshColId = baseId + 3;
            var meshColInfo = new ObjectInfo
            {
                m_PathID = meshColId,
                classID = (int)ClassIDType.MeshCollider,
                byteStart = 0,
                byteSize = 16,
                serializedType = new SerializedType { classID = (int)ClassIDType.MeshCollider, m_Type = new TypeTree { m_Nodes = [] } }
            };
            scene.m_Objects.Add(meshColInfo);
            scene.ObjectInfoDic[meshColId] = meshColInfo;
            comps.Add(new PPtr<Component>(0, meshColId, scene));
        }

        if (addBoxCollider)
        {
            long boxColId = baseId + 4;
            using var boxMs = new MemoryStream();
            using var bw = new BinaryWriter(boxMs, Encoding.UTF8, leaveOpen: true);
            WritePPtr(bw, 0, goId); // m_GameObject (12B)
            WritePPtr(bw, 0, 0L);   // m_Material (12B)
            bw.Write(0u);           // m_IncludeLayers (4B)
            bw.Write(0u);           // m_ExcludeLayers (4B)
            bw.Write(0);            // m_LayerOverridePriority (4B)
            bw.Write((byte)1);      // m_IsTrigger
            bw.Write((byte)0);      // m_ProvidesContacts
            AlignWriter(bw);
            WriteAlignedBool(bw, true); // m_Enabled (4B)
            // m_Size (12B) + m_Center (12B) at tail (total 68B)
            bw.Write(2f); bw.Write(2f); bw.Write(2f);
            bw.Write(0f); bw.Write(0f); bw.Write(0f);
            RegisterRawObject(scene, boxColId, ClassIDType.BoxCollider, boxMs.ToArray(), CustomOldTypeHashHex);
            comps.Add(new PPtr<Component>(0, boxColId, scene));
        }

        go.m_Components = comps.ToArray();
    }

    private static void AddSceneDecalProjector(
        SerializedFile scene,
        long baseId,
        string name,
        int scriptFileId,
        long scriptPathId,
        int bodySize,
        long materialPathId,
        float drawDistance,
        float fadeScale,
        float startAngleFade,
        float endAngleFade,
        NVector2 uvScale,
        NVector2 uvBias,
        uint layerMask,
        int scaleMode,
        NVector3 offset,
        NVector3 size,
        float fadeFactor)
    {
        long goId = baseId;
        long trId = baseId + 1;
        long decId = baseId + 2;
        var (go, _) = CreateGameObjectAndTransform(scene, goId, trId, name, new NVector3(1f, 2f, 3f));

        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        WriteMonoBehaviourHeader(w, goId, scriptFileId, scriptPathId, string.Empty);

        WritePPtr(w, 0, materialPathId);
        w.Write(drawDistance);
        w.Write(fadeScale);
        w.Write(startAngleFade);
        w.Write(endAngleFade);
        w.Write(uvScale.X); w.Write(uvScale.Y);
        w.Write(uvBias.X); w.Write(uvBias.Y);
        w.Write(layerMask);
        w.Write(scaleMode);
        w.Write(offset.X); w.Write(offset.Y); w.Write(offset.Z);
        w.Write(size.X); w.Write(size.Y); w.Write(size.Z);
        w.Write(fadeFactor);
        if (bodySize == 88)
        {
            w.Write(1); // m_Version
            w.Write(layerMask); // legacy decalLayerMask
        }

        RegisterRawMonoBehaviour(scene, decId, ms.ToArray(), CustomOldTypeHashHex);
        go.m_Components = [new PPtr<Component>(0, trId, scene), new PPtr<Component>(0, decId, scene)];
    }

    private static (GameObject Go, Transform Tr) CreateGameObjectAndTransform(
        SerializedFile scene, long goId, long trId, string name, NVector3 pos)
    {
        var go = (GameObject)RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = scene;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = true;
        go.m_Layer = 0;

        var tr = (Transform)RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = scene;
        tr.m_PathID = trId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, goId, scene);
        tr.m_LocalPosition = new AssetStudio.Vector3(pos.X, pos.Y, pos.Z);
        tr.m_LocalRotation = new AssetStudio.Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = new AssetStudio.Vector3(1f, 1f, 1f);
        tr.m_Father = new PPtr<Transform>(0, 0, scene);
        tr.m_Children = [];
        go.m_Transform = tr;

        scene.AddObject(go);
        scene.AddObject(tr);
        var goInfo = new ObjectInfo { m_PathID = goId, classID = (int)ClassIDType.GameObject };
        var trInfo = new ObjectInfo { m_PathID = trId, classID = (int)ClassIDType.Transform };
        scene.m_Objects.Add(goInfo);
        scene.ObjectInfoDic[goId] = goInfo;
        scene.m_Objects.Add(trInfo);
        scene.ObjectInfoDic[trId] = trInfo;
        return (go, tr);
    }

    private static void PopulateStripped2022PlayerSettings(SerializedFile ggm, int pipelineFileId, long pipelinePathId)
    {
        using var bytes = new MemoryStream();
        using var w = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        w.Write(new byte[7 * 16 + 4]);
        w.Write(0);
        w.Write(0);
        w.Write(0);
        WritePPtr(w, 0, 0);
        WritePPtr(w, pipelineFileId, pipelinePathId);
        RegisterRawObject(ggm, 1L, ClassIDType.GraphicsSettings, bytes.ToArray(), StrippedGraphics2022Hash);
    }

    private static void PopulateStripped6000PlayerSettings(
        SerializedFile ggm,
        int pipelineFileId,
        long pipelinePathId,
        int globalSettingsFileId,
        long globalSettingsPathId)
    {
        using var bytes = new MemoryStream();
        using var w = new BinaryWriter(bytes, Encoding.UTF8, leaveOpen: true);
        w.Write(new byte[7 * 16 + 4]); // built-in shaders + m_VideoShadersIncludeMode
        w.Write(0); // m_AlwaysIncludedShaders
        w.Write(0); // m_PreloadedShaders
        w.Write(0); // preloading time limit
        WritePPtr(w, 0, 0); // default sprite material
        WritePPtr(w, pipelineFileId, pipelinePathId); // m_CustomRenderPipeline
        w.Write(new byte[16 + 3 * 16]); // transparency sorting + TierGraphicsSettings
        w.Write(0); // platforms count
        w.Write(new byte[8]); // aligned flags
        WritePPtr(w, globalSettingsFileId, globalSettingsPathId); // m_CurrentRenderPipelineGlobalSettings
        RegisterRawObject(ggm, 1L, ClassIDType.GraphicsSettings, bytes.ToArray(), StrippedGraphics6000Hash);
    }

    private static MonoBehaviour RegisterRawMonoBehaviour(SerializedFile file, long pathId, byte[] payload, string oldTypeHashHex)
    {
        var info = RegisterRawObject(file, pathId, ClassIDType.MonoBehaviour, payload, oldTypeHashHex);
        var objReader = new ObjectReader(file.reader, file, info);
        var behaviour = new MonoBehaviour(objReader);
        file.AddObject(behaviour);
        return behaviour;
    }

    private static ObjectInfo RegisterRawObject(SerializedFile file, long pathId, ClassIDType classId, byte[] payload, string oldTypeHashHex)
    {
        byte[] existing = file.reader?.BaseStream is MemoryStream prevMs ? prevMs.ToArray() : [];
        long offset = existing.Length;
        byte[] combined = new byte[existing.Length + payload.Length];
        Buffer.BlockCopy(existing, 0, combined, 0, existing.Length);
        Buffer.BlockCopy(payload, 0, combined, existing.Length, payload.Length);
        file.reader = new FileReader(file.fileName, new MemoryStream(combined)) { Endian = EndianType.LittleEndian };

        var info = new ObjectInfo
        {
            m_PathID = pathId,
            classID = (int)classId,
            byteStart = offset,
            byteSize = (uint)payload.Length,
            serializedType = new SerializedType
            {
                classID = (int)classId,
                m_OldTypeHash = Convert.FromHexString(oldTypeHashHex),
                m_Type = new TypeTree { m_Nodes = [] }
            }
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
        return info;
    }

    private static Scene3DLightInfo MakePointLightRH(float x, float y, float z, float range) =>
        new(
            Name: $"Point_{x}_{y}_{z}",
            Kind: LightType.Point,
            DirectionOrPositionRH: new NVector3(x, y, z),
            ColorRgb: NVector3.One,
            Intensity: 2f,
            Range: range,
            IsEnabled: true,
            DirectionRH: new NVector3(0f, -1f, 0f),
            RenderingLayerMask: uint.MaxValue);

    private static void WriteMonoBehaviourHeader(BinaryWriter w, long gameObjectPathId, int scriptFileId, long scriptPathId, string name)
    {
        WritePPtr(w, 0, gameObjectPathId);
        WriteAlignedBool(w, true);
        WritePPtr(w, scriptFileId, scriptPathId);
        WriteAlignedString(w, name);
    }

    private static void WriteFloatParam(BinaryWriter w, float? value)
    {
        WriteAlignedBool(w, value.HasValue);
        w.Write(value ?? 0f);
    }

    private static void WriteColorParam(BinaryWriter w, NVector3? rgb)
    {
        WriteAlignedBool(w, rgb.HasValue);
        w.Write(rgb?.X ?? 1f);
        w.Write(rgb?.Y ?? 1f);
        w.Write(rgb?.Z ?? 1f);
        w.Write(1f);
    }

    private static void WriteVec4Param(BinaryWriter w, NVector4? v)
    {
        WriteAlignedBool(w, v.HasValue);
        w.Write(v?.X ?? 0f);
        w.Write(v?.Y ?? 0f);
        w.Write(v?.Z ?? 0f);
        w.Write(v?.W ?? 0f);
    }

    private static void WriteAlignedBool(BinaryWriter w, bool value)
    {
        w.Write(value ? (byte)1 : (byte)0);
        AlignWriter(w);
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(value);
        w.Write(utf8.Length);
        w.Write(utf8);
        AlignWriter(w);
    }

    private static void AlignWriter(BinaryWriter w)
    {
        int rem = (int)(w.BaseStream.Position % 4);
        if (rem != 0)
            w.Write(new byte[4 - rem]);
    }

    private sealed record SyntheticPassDef(
        string PassName,
        string Mode,
        ShaderPreviewState State,
        (string[] Keywords, ShaderPreviewStage Stage)[] VertexVariants,
        (string[] Keywords, ShaderPreviewStage Stage)[] PixelVariants)
        : ShaderPreviewPassDefinition(PassType.Normal, PassName, Mode, "", [0], [0])
    {
        public override bool HasDirect3D11 => VertexVariants.Length > 0 && PixelVariants.Length > 0;
    }

    private sealed class SyntheticShaderPreviewReader(
        string name,
        IReadOnlyList<ShaderPreviewSubShader> subShaders,
        IReadOnlyDictionary<string, string>? textureDefaults = null) : ShaderPreviewReader
    {
        public override string Name { get; } = name;
        public override IReadOnlyDictionary<string, NVector4> Values { get; } = new Dictionary<string, NVector4>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> TextureDefaults { get; } =
            textureDefaults ?? new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlyDictionary<string, string> Dependencies { get; } = new Dictionary<string, string>(StringComparer.Ordinal);
        public override IReadOnlySet<string> PropertyKeywords { get; } = new HashSet<string>(StringComparer.Ordinal);
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders { get; } = subShaders;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(ShaderPreviewPassDefinition pass, ShaderPreviewProgramKind kind)
        {
            if (pass is not SyntheticPassDef def)
                return [];
            return kind switch
            {
                ShaderPreviewProgramKind.Vertex => def.VertexVariants.Select(static v => (IReadOnlyList<string>)v.Keywords),
                ShaderPreviewProgramKind.Pixel => def.PixelVariants.Select(static p => (IReadOnlyList<string>)p.Keywords),
                _ => []
            };
        }

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NVector4> values)
        {
            if (pass is not SyntheticPassDef def)
                throw new NotSupportedException("Expected SyntheticPassDef.");
            var vMatch = MatchVariants(def.VertexVariants, static v => v.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Vertex)[0];
            var pMatch = MatchVariants(def.PixelVariants, static p => p.Keywords, enabledKeywords, pass, ShaderPreviewProgramKind.Pixel)[0];
            var mergedKeywords = vMatch.Keywords.Concat(pMatch.Keywords).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            return new LegacyShaderPreviewPass(Name, def.PassName, def.Mode, mergedKeywords, def.State, vMatch.Stage, pMatch.Stage);
        }
    }
}
