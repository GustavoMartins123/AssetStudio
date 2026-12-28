#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Frozen;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Preview;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.Scene3DLoading;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Rules;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Microsoft.Data.Sqlite;
using Xunit;
using NMatrix4x4 = System.Numerics.Matrix4x4;
using NVector2 = System.Numerics.Vector2;
using NVector3 = System.Numerics.Vector3;
using NVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class RenderPipelineIdentificationTests
{
    private const string Urp14PipelineAssetTypeHash = "BF362E053D05D8A86558BC2BE3E03493";
    private const string UniversalPipelineAssetScriptHash = "4569BF26ECCBF4E40C98378E038BA4D0";
    private const string Urp14CameraDataTypeHashA = "A2154A786229879B389EE3FF120FDE58";
    private const string UniversalCameraDataScriptHash = "7F127FED55657DC181275154E610AC08";
    private const string LwrpPipelineAssetTypeHash = "1B78A74E82D9BB702AAF61FEDD85544E";
    private const string Hdrp14PipelineHash = "E04B3D7EFB7B6B41B6C1FF110D89E84C";
    private const string Quality2022Hash = "278DC3B90DDE2A3E54E7477B461107AA";
    private const string Graphics2022Hash = "3B625F7E2F02835439539045922904A4";
    private const string Graphics6000Hash = "B256A381CA4E71209D4957BC77A56694";

    [Fact]
    public void Camera_BinaryTail_Unity2022_ReadsAllFieldsAndFlags()
    {
        byte[] payload = BuildBytes(w =>
        {
            WritePPtr(w, 0, 100L);
            WriteAlignedBool(w, true);
            w.Write(2u);
            w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1.0f);
            w.Write(2);
            w.Write(3);
            w.Write(200);
            w.Write(0.005f);
            w.Write(2.8f);
            w.Write(12f);
            w.Write(35f);
            w.Write(6);
            w.Write(0.1f); w.Write(0.9f);
            w.Write(0.2f);
            w.Write(0.05f);
            w.Write(36f); w.Write(24f);
            w.Write(0.01f); w.Write(-0.02f);
            w.Write(0.1f); w.Write(0.2f); w.Write(0.8f); w.Write(0.6f);
            w.Write(0.25f);
            w.Write(750f);
            w.Write(55f);
            WriteAlignedBool(w, true);
            w.Write(12.5f);
            w.Write(3.0f);
            w.Write(0x00FF00FFu);
            w.Write(3);
            WritePPtr(w, 2, 777L);
            w.Write(4);
            w.Write(2);
            w.Write((byte)1);
            w.Write((byte)0);
            w.Write((byte)1);
            w.Write((byte)1);
            w.Write((byte)0);
        });

        using var reader = CreateObjectReader(payload, ClassIDType.Camera, "2022.3.20f1", BuildTarget.StandaloneWindows64, typeTree: null);
        var camera = new Camera(reader);

        Assert.False(camera.IsTruncated);
        Assert.True(camera.Enabled);
        Assert.Equal(2u, camera.m_ClearFlags);
        Assert.Equal(35f, camera.m_FocalLength);
        Assert.True(camera.m_Orthographic);
        Assert.Equal(12.5f, camera.m_OrthographicSize);
        Assert.Equal(3.0f, camera.m_Depth);
        Assert.Equal(0x00FF00FFu, camera.m_CullingMask);
        Assert.True(camera.HasSerializedRenderingPath);
        Assert.Equal(3, camera.m_RenderingPath);
        Assert.True(camera.HasSerializedTargetTexture);
        Assert.True(camera.HasTargetTexture);
        Assert.Equal(2, camera.TargetTextureFileId);
        Assert.Equal(777L, camera.TargetTexturePathId);
        Assert.True(camera.HasSerializedTargetDisplay);
        Assert.Equal(4, camera.m_TargetDisplay);
        Assert.True(camera.HasSerializedTargetEye);
        Assert.Equal(2, camera.m_TargetEye);
        Assert.True(camera.HasSerializedHdr);
        Assert.True(camera.m_HDR);
        Assert.True(camera.m_AllowHDR);
        Assert.True(camera.HasSerializedMsaa);
        Assert.False(camera.m_AllowMSAA);
        Assert.True(camera.HasSerializedAllowDynamicResolution);
        Assert.True(camera.m_AllowDynamicResolution);
        Assert.True(camera.HasSerializedForceIntoRt);
        Assert.True(camera.m_ForceIntoRT);
        Assert.True(camera.HasSerializedOcclusionCulling);
        Assert.False(camera.m_OcclusionCulling);
        Assert.True(camera.HasSerializedCameraFlags);
    }

    [Fact]
    public void Camera_BinaryLegacyTargetDisplay_ClampsUInt32Overflow()
    {
        byte[] payload = BuildBytes(w =>
        {
            WritePPtr(w, 0, 10L);
            WriteAlignedBool(w, true);
            w.Write(1u);
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
            w.Write(0f); w.Write(0f); w.Write(1f); w.Write(1f);
            w.Write(0.3f);
            w.Write(1000f);
            w.Write(60f);
            WriteAlignedBool(w, false);
            w.Write(5f);
            w.Write(0f);
            w.Write(uint.MaxValue);
            w.Write(1);
            WritePPtr(w, 0, 0L);
            w.Write(uint.MaxValue);
            w.Write((byte)1);
            w.Write((byte)0);
        });

        using var reader = CreateObjectReader(payload, ClassIDType.Camera, "4.7.2f1", BuildTarget.StandaloneWindows64, typeTree: null);
        var camera = new Camera(reader);

        Assert.False(camera.IsTruncated);
        Assert.True(camera.HasSerializedTargetDisplay);
        Assert.Equal(int.MaxValue, camera.m_TargetDisplay);
        Assert.False(camera.HasSerializedTargetEye);
        Assert.True(camera.HasSerializedHdr);
        Assert.True(camera.m_HDR);
        Assert.False(camera.HasSerializedMsaa);
        Assert.False(camera.HasSerializedAllowDynamicResolution);
        Assert.False(camera.HasSerializedForceIntoRt);
        Assert.True(camera.HasSerializedOcclusionCulling);
        Assert.False(camera.m_OcclusionCulling);
    }

    [Fact]
    public void Camera_BinaryTruncation_HandlesMissingTailAndTruncatedHeaderSafely()
    {
        byte[] missingTail = BuildBytes(w =>
        {
            WritePPtr(w, 0, 5L);
            WriteAlignedBool(w, true);
            w.Write(1u);
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
            w.Write(0);
            w.Write(2);
            w.Write(new byte[56]);
            w.Write(0f); w.Write(0f); w.Write(1f); w.Write(1f);
            w.Write(0.3f); w.Write(1000f); w.Write(60f);
            WriteAlignedBool(w, false);
            w.Write(5f); w.Write(0f);
            w.Write(uint.MaxValue);
            w.Write(1);
        });

        using (var reader = CreateObjectReader(missingTail, ClassIDType.Camera, "2022.3.20f1", BuildTarget.StandaloneWindows64, typeTree: null))
        {
            var cam = new Camera(reader);
            Assert.False(cam.IsTruncated);
            Assert.True(cam.HasSerializedRenderingPath);
            Assert.False(cam.HasSerializedTargetTexture);
            Assert.False(cam.HasSerializedTargetDisplay);
            Assert.False(cam.HasSerializedTargetEye);
            Assert.False(cam.HasSerializedCameraFlags);
        }

        byte[] truncatedHeader = BuildBytes(w =>
        {
            WritePPtr(w, 0, 5L);
            WriteAlignedBool(w, true);
            w.Write(1u);
            w.Write(0.1f);
        });

        using (var reader = CreateObjectReader(truncatedHeader, ClassIDType.Camera, "2022.3.20f1", BuildTarget.StandaloneWindows64, typeTree: null))
        {
            var cam = new Camera(reader);
            Assert.True(cam.IsTruncated);
        }
    }

    [Theory]
    [InlineData("m_HDR", true, false, 3L)]
    [InlineData("m_AllowHDR", false, true, uint.MaxValue)]
    public void Camera_TypeTreeTail_ReadsHdrAliasesAndAllFlags(
        string hdrFieldName,
        bool hdrValue,
        bool msaaValue,
        long rawDisplay)
    {
        var tree = BuildCameraTypeTree(hdrFieldName);
        byte[] payload = BuildBytes(w =>
        {
            WritePPtr(w, 0, 12L);
            WriteAlignedBool(w, true);
            w.Write(2u);
            w.Write(0.2f); w.Write(0.3f); w.Write(0.4f); w.Write(1.0f);
            w.Write(2);
            w.Write(1);
            w.Write(36f); w.Write(24f);
            w.Write(0.1f); w.Write(-0.1f);
            w.Write(50f);
            w.Write(0f); w.Write(0f); w.Write(1f); w.Write(1f);
            w.Write(0.5f); w.Write(500f); w.Write(45f);
            WriteAlignedBool(w, false);
            w.Write(5f); w.Write(1.5f);
            w.Write(0x12345678u);
            w.Write(3);
            WritePPtr(w, 1, 900L);
            w.Write((uint)rawDisplay);
            w.Write(1);
            WriteAlignedBool(w, hdrValue);
            WriteAlignedBool(w, msaaValue);
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, false);
        });

        using var reader = CreateObjectReader(payload, ClassIDType.Camera, "2022.3.20f1", BuildTarget.StandaloneWindows64, tree);
        var cam = new Camera(reader);

        Assert.False(cam.IsTruncated);
        Assert.Equal(0x12345678u, cam.m_CullingMask);
        Assert.True(cam.HasSerializedRenderingPath);
        Assert.Equal(3, cam.m_RenderingPath);
        Assert.True(cam.HasSerializedTargetTexture);
        Assert.True(cam.HasTargetTexture);
        Assert.Equal(1, cam.TargetTextureFileId);
        Assert.Equal(900L, cam.TargetTexturePathId);
        Assert.True(cam.HasSerializedTargetDisplay);
        Assert.Equal(rawDisplay > int.MaxValue ? int.MaxValue : (int)rawDisplay, cam.m_TargetDisplay);
        Assert.True(cam.HasSerializedTargetEye);
        Assert.Equal(1, cam.m_TargetEye);
        Assert.True(cam.HasSerializedHdr);
        Assert.Equal(hdrValue, cam.m_HDR);
        Assert.Equal(hdrValue, cam.m_AllowHDR);
        Assert.True(cam.HasSerializedMsaa);
        Assert.Equal(msaaValue, cam.m_AllowMSAA);
        Assert.True(cam.HasSerializedAllowDynamicResolution);
        Assert.True(cam.m_AllowDynamicResolution);
        Assert.True(cam.HasSerializedForceIntoRt);
        Assert.True(cam.m_ForceIntoRT);
        Assert.True(cam.HasSerializedOcclusionCulling);
        Assert.False(cam.m_OcclusionCulling);
        Assert.True(cam.HasSerializedCameraFlags);
    }

    [Theory]
    [InlineData(0, "Gamma", BuildTarget.Android, true, false)]
    [InlineData(1, "Linear", BuildTarget.StandaloneWindows64, false, true)]
    public void PlayerSettings_TypeTree_ReadsColorSpacePlatformGraphicsJobsAndHdrDisplay(
        int colorSpace,
        string expectedName,
        BuildTarget platform,
        bool graphicsJobs,
        bool hdrDisplay)
    {
        var tree = BuildPlayerSettingsTypeTree();
        byte[] payload = BuildBytes(w =>
        {
            WriteAlignedString(w, "SampleOrg");
            WriteAlignedString(w, "SampleApp");
            w.Write(colorSpace);
            w.Write(1920);
            w.Write(1080);
            WriteAlignedBool(w, graphicsJobs);
            WriteAlignedBool(w, hdrDisplay);
        });

        using var reader = CreateObjectReader(payload, ClassIDType.PlayerSettings, "2022.3.20f1", platform, tree);
        var settings = new PlayerSettings(reader);

        Assert.False(settings.IsTruncated);
        Assert.Equal("SampleOrg", settings.companyName);
        Assert.Equal("SampleApp", settings.productName);
        Assert.True(settings.HasSerializedColorSpace);
        Assert.Equal(colorSpace, settings.m_ActiveColorSpace);
        Assert.Equal(expectedName, settings.ActiveColorSpaceName);
        Assert.Equal(platform, settings.TargetPlatform);
        Assert.True(settings.HasSerializedScreenResolution);
        Assert.Equal(1920, settings.defaultScreenWidth);
        Assert.Equal(1080, settings.defaultScreenHeight);
        Assert.True(settings.HasSerializedGraphicsJobs);
        Assert.Equal(graphicsJobs, settings.m_GraphicsJobs);
        Assert.True(settings.HasSerializedUseHdrDisplay);
        Assert.Equal(hdrDisplay, settings.m_UseHDRDisplay);
    }

    [Theory]
    [InlineData(0, "Gamma")]
    [InlineData(1, "Linear")]
    public void PlayerSettings_Binary_Unity2022_ReadsColorSpaceAndResolution(int colorSpace, string expectedName)
    {
        byte[] payload = BuildBytes(w =>
        {
            w.Write(new byte[16]);
            WriteAlignedBool(w, false);
            w.Write(0);
            w.Write(0);
            WriteAlignedBool(w, false);
            w.Write(60);
            WriteAlignedString(w, "BinaryOrg");
            WriteAlignedString(w, "BinaryApp");
            WritePPtr(w, 0, 0L);
            w.Write(0f); w.Write(0f);
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
            w.Write((byte)1); w.Write((byte)0); Align4(w);
            w.Write(0.5f);
            w.Write(1);
            w.Write(0);
            w.Write(1);
            w.Write(1f);
            w.Write(1f);
            w.Write(1.77f);
            w.Write(0.56f);
            w.Write(new byte[32]);
            w.Write(0);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            w.Write(1280);
            w.Write(720);
            w.Write(960);
            w.Write(600);
            w.Write(0);
            w.Write(colorSpace);
        });

        using var reader = CreateObjectReader(payload, ClassIDType.PlayerSettings, "2022.3.20f1", BuildTarget.StandaloneWindows64, typeTree: null);
        var settings = new PlayerSettings(reader);

        Assert.False(settings.IsTruncated);
        Assert.Equal("BinaryOrg", settings.companyName);
        Assert.Equal("BinaryApp", settings.productName);
        Assert.True(settings.HasSerializedColorSpace);
        Assert.Equal(colorSpace, settings.m_ActiveColorSpace);
        Assert.Equal(expectedName, settings.ActiveColorSpaceName);
        Assert.True(settings.HasSerializedScreenResolution);
        Assert.Equal(1280, settings.defaultScreenWidth);
        Assert.Equal(720, settings.defaultScreenHeight);
        Assert.Equal(BuildTarget.StandaloneWindows64, settings.TargetPlatform);
    }

    [Fact]
    public void PlayerSettings_TruncationAndInvalidFileId_RemainSafe()
    {
        using (var truncatedReader = CreateObjectReader(new byte[8], ClassIDType.PlayerSettings, "2022.3.20f1", BuildTarget.StandaloneWindows64, typeTree: null))
        {
            var truncated = new PlayerSettings(truncatedReader);
            Assert.True(truncated.IsTruncated);
            Assert.False(truncated.HasSerializedColorSpace);
            Assert.Equal("Unknown", truncated.ActiveColorSpaceName);
        }

        byte[] invalidFileId = BuildBytes(w =>
        {
            w.Write(new byte[16]);
            WriteAlignedBool(w, false);
            w.Write(0);
            w.Write(0);
            WriteAlignedBool(w, false);
            w.Write(60);
            WriteAlignedString(w, "Org");
            WriteAlignedString(w, "App");
            WritePPtr(w, 99, 1L);
            w.Write(new byte[160]);
        });

        using (var invalidReader = CreateObjectReader(invalidFileId, ClassIDType.PlayerSettings, "2022.3.20f1", BuildTarget.StandaloneWindows64, typeTree: null))
        {
            var settings = new PlayerSettings(invalidReader);
            Assert.False(settings.IsTruncated);
            Assert.False(settings.HasSerializedColorSpace);
            Assert.Equal("Unknown", settings.ActiveColorSpaceName);
            Assert.False(settings.HasSerializedScreenResolution);
        }
    }

    [Theory]
    [InlineData(0, RenderPathKind.VertexLit, 0, false)]
    [InlineData(1, RenderPathKind.Forward, 1, true)]
    [InlineData(2, RenderPathKind.DeferredLegacy, 2, true)]
    [InlineData(3, RenderPathKind.Deferred, 2, false)]
    public void GraphicsSettings_TypeTree_BuiltInTiersAndDeferredShaders_ResolvesPerPlatformPath(
        int rawTierPath,
        RenderPathKind expectedPath,
        int deferredShaderMode,
        bool expectDeferredDiagnostic)
    {
        using var dir = new TempDir();
        WriteBuiltInGraphicsPlayer(
            dir.Path,
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            tierEntries:
            [
                (BuildTargetGroup: 1, Tier: 2, RenderingPath: rawTierPath, UseHdr: true, Cascaded: true, ProbeBlend: true, ProbeBox: false),
                (BuildTargetGroup: 7, Tier: 1, RenderingPath: 1, UseHdr: false, Cascaded: false, ProbeBlend: false, ProbeBox: false)
            ],
            deferredMode: deferredShaderMode,
            deferredShaderPathId: deferredShaderMode == 2 && expectDeferredDiagnostic ? 55L : 0L);

        var signatures = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var descriptor = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, signatures, warnings);

        Assert.Equal(RenderPipelineFamily.BuiltIn, descriptor.Family);
        Assert.Equal("Built-in", descriptor.DisplayName);
        Assert.Equal(expectedPath, descriptor.RenderingPath);
        Assert.Equal(GraphicsTierLevel.Tier3, descriptor.GraphicsTier);
        Assert.Equal(2, descriptor.GraphicsTiers.Count);
        Assert.All(descriptor.GraphicsTiers, t => Assert.Equal(SettingProvenance.SerializedProven, t.Provenance));
        Assert.True(descriptor.GraphicsTiers[0].UseHdr);
        Assert.True(descriptor.GraphicsTiers[0].UseCascadedShadowMaps);
        Assert.True(descriptor.GraphicsTiers[0].UseReflectionProbeBlending);
        Assert.False(descriptor.GraphicsTiers[0].UseReflectionProbeBoxProjection);
        Assert.Contains(descriptor.SignatureFiles, p => p.EndsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase));

        bool hasDeferredDiag = descriptor.Diagnostics.Any(d => d.Contains("deferred shaders are enabled", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(expectDeferredDiagnostic, hasDeferredDiag);

        var androidDescriptor = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], BuildTarget.Android);
        Assert.Equal(RenderPathKind.Forward, androidDescriptor.RenderingPath);
        Assert.Equal(GraphicsTierLevel.Tier2, androidDescriptor.GraphicsTier);
    }

    [Fact]
    public void GraphicsSettings_Stripped2022And6000_DetectsDeferredAndGlobalSettings()
    {
        byte[] g2022Bytes = BuildBytes(w =>
        {
            w.Write(1); WritePPtr(w, 0, 0L);
            for (int i = 1; i < 7; i++)
            {
                w.Write(0); WritePPtr(w, 0, 0L);
            }
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 1, 200L);
            w.Write(new byte[16 + 3 * 16]);
            w.Write(0);
            w.Write(new byte[12]);
            w.Write(1);
            WriteAlignedString(w, PlayerRenderPipelineSettings.UniversalPipelineType);
            WritePPtr(w, 1, 300L);
        });

        using (var manager = new AssetsManager())
        {
            var sf2022 = LoadSerializedFileBytes(manager, "globalgamemanagers", BuildStrippedSerializedFile(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [(ClassIDType.GraphicsSettings, Graphics2022Hash, -1)],
                [(1L, 0, g2022Bytes)],
                ["globalgamemanagers.assets"]));

            var snap = PlayerRenderPipelineSettings.ReadGraphicsSettingsSnapshot(sf2022, manager.TypeTreeStore, BuildTarget.StandaloneWindows64);
            Assert.True(snap.HasSerializedObject);
            Assert.True(snap.HasBuiltInDeferredShader);
            Assert.Equal(SettingProvenance.SerializedProven, snap.BuiltInDeferredProvenance);
            Assert.Equal(SettingProvenance.SerializedProven, snap.CustomRenderPipelineProvenance);
            Assert.Equal(200L, snap.CustomRenderPipeline!.m_PathID);
            Assert.Equal(SettingProvenance.SerializedProven, snap.GlobalSettingsProvenance);
            Assert.Equal(300L, snap.SrpDefaultSettings[PlayerRenderPipelineSettings.UniversalPipelineType].m_PathID);
        }

        byte[] g6000Bytes = BuildBytes(w =>
        {
            w.Write(2); WritePPtr(w, 1, 55L);
            for (int i = 1; i < 7; i++)
            {
                w.Write(0); WritePPtr(w, 0, 0L);
            }
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            w.Write(new byte[16 + 3 * 16]);
            w.Write(0);
            w.Write(new byte[8]);
            WritePPtr(w, 1, 400L);
        });

        using (var manager = new AssetsManager())
        {
            var sf6000 = LoadSerializedFileBytes(manager, "globalgamemanagers", BuildStrippedSerializedFile(
                "6000.0.28f1",
                BuildTarget.StandaloneWindows64,
                [(ClassIDType.GraphicsSettings, Graphics6000Hash, -1)],
                [(1L, 0, g6000Bytes)],
                ["globalgamemanagers.assets"]));

            var snap = PlayerRenderPipelineSettings.ReadGraphicsSettingsSnapshot(sf6000, manager.TypeTreeStore, BuildTarget.StandaloneWindows64);
            Assert.True(snap.HasSerializedObject);
            Assert.True(snap.HasBuiltInDeferredShader);
            Assert.Equal(SettingProvenance.SerializedProven, snap.BuiltInDeferredProvenance);
            Assert.NotNull(snap.CurrentGlobalSettings);
            Assert.Equal(400L, snap.CurrentGlobalSettings!.m_PathID);
            Assert.Equal(SettingProvenance.SerializedProven, snap.GlobalSettingsProvenance);
        }
    }

    [Fact]
    public void QualitySettings_TypeTree_ResolvesPerPlatformCurrentAndExplicitOverride()
    {
        using var dir = new TempDir();
        WriteQualityOnlyBuiltInPlayer(
            dir.Path,
            "2022.3.20f1",
            currentQuality: 1,
            levels:
            [
                new QualitySpec("Low", 0, 0L, PixelLightCount: 1, Shadows: 0, ShadowResolution: 0, ShadowCascades: 0, ShadowDistance: 15f, AntiAliasing: 0, LodBias: 0.4f, MaxLod: 2),
                new QualitySpec("Medium", 0, 0L, PixelLightCount: 2, Shadows: 1, ShadowResolution: 1, ShadowCascades: 2, ShadowDistance: 40f, AntiAliasing: 2, LodBias: 1.0f, MaxLod: 1),
                new QualitySpec("Ultra", 0, 0L, PixelLightCount: 8, Shadows: 2, ShadowResolution: 3, ShadowCascades: 4, ShadowDistance: 150f, AntiAliasing: 8, LodBias: 2.0f, MaxLod: 0)
            ],
            perPlatformDefaults:
            [
                ("StandaloneWindows64", 2),
                ("Android", 0),
                ("iPhone", 1)
            ]);

        var winDesc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], BuildTarget.StandaloneWindows64);
        Assert.Equal(2, winDesc.ActiveQualityLevelIndex);
        Assert.Equal("Ultra", winDesc.ActiveQualityLevelName);
        Assert.Equal(3, winDesc.QualityLevels.Count);
        Assert.Equal(8, winDesc.QualityLevels[2].PixelLightCount);
        Assert.Equal(3, winDesc.QualityLevels[2].ShadowResolution);
        Assert.Equal(4, winDesc.QualityLevels[2].ShadowCascades);
        Assert.Equal(150f, winDesc.QualityLevels[2].ShadowDistance);
        Assert.Equal(8, winDesc.QualityLevels[2].AntiAliasing);
        Assert.Equal(2.0f, winDesc.QualityLevels[2].LodBias);
        Assert.Equal(0, winDesc.QualityLevels[2].MaximumLodLevel);
        Assert.Equal(SettingProvenance.SerializedProven, winDesc.QualityLevels[2].Provenance);

        var androidDesc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], BuildTarget.Android);
        Assert.Equal(0, androidDesc.ActiveQualityLevelIndex);
        Assert.Equal("Low", androidDesc.ActiveQualityLevelName);

        var iosDesc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], BuildTarget.iOS);
        Assert.Equal(1, iosDesc.ActiveQualityLevelIndex);
        Assert.Equal("Medium", iosDesc.ActiveQualityLevelName);

        var webglDesc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], BuildTarget.WebGL);
        Assert.Equal(1, webglDesc.ActiveQualityLevelIndex);
        Assert.Equal("Medium", webglDesc.ActiveQualityLevelName);

        var overrideDesc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], BuildTarget.Android, qualityLevelOverride: 2);
        Assert.Equal(2, overrideDesc.ActiveQualityLevelIndex);
        Assert.Equal("Ultra", overrideDesc.ActiveQualityLevelName);

        var outOfRangeWarnings = new List<string>();
        var outOfRangeDesc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), outOfRangeWarnings, BuildTarget.Android, qualityLevelOverride: 99);
        Assert.Equal(0, outOfRangeDesc.ActiveQualityLevelIndex);
        Assert.Contains(outOfRangeDesc.Diagnostics, d => d.Contains("out of range", StringComparison.OrdinalIgnoreCase));
        Assert.NotEmpty(outOfRangeWarnings);
    }

    [Fact]
    public void QualitySettings_PipelineOverride_WinsAndRecordsConflictVsFallbackToGraphicsSettings()
    {
        using var dir = new TempDir();
        WriteUrpAndHdrpQualityOverridePlayer(dir.Path);

        var overrideDesc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], qualityLevelOverride: 1);
        Assert.Equal(RenderPipelineFamily.Hdrp, overrideDesc.Family);
        Assert.True(overrideDesc.QualityOverrideActive);
        Assert.Equal("HighHdrp", overrideDesc.ActiveQualityLevelName);
        Assert.Contains(overrideDesc.Conflicts, c => c.Category == "QualityPipelineOverride");
        Assert.Contains(overrideDesc.Conflicts, c => c.Category == "CompetingQualityPipeline");

        var fallbackDesc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), [], qualityLevelOverride: 0);
        Assert.Equal(RenderPipelineFamily.Urp, fallbackDesc.Family);
        Assert.False(fallbackDesc.QualityOverrideActive);
        Assert.Equal("LowDefault", fallbackDesc.ActiveQualityLevelName);
        Assert.Contains(fallbackDesc.Conflicts, c => c.Category == "CompetingQualityPipeline");

        byte[] strippedQuality = BuildBytes(w =>
        {
            w.Write(1);
            w.Write(2);
            WriteStrippedQualityLevel2022(w, "Fallback", 0, 0L, 1, 1, 1, 1, 25f, 0, 0.5f, 1);
            WriteStrippedQualityLevel2022(w, "Override", 1, 500L, 4, 2, 3, 4, 120f, 4, 1.5f, 0);
            w.Write(0);
            w.Write(1);
            WriteAlignedString(w, "Android");
            w.Write(0);
        });

        using var manager = new AssetsManager();
        var sf = LoadSerializedFileBytes(manager, "globalgamemanagers", BuildStrippedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [(ClassIDType.QualitySettings, Quality2022Hash, -1)],
            [(1L, 0, strippedQuality)],
            ["globalgamemanagers.assets"]));

        var snapDefault = PlayerRenderPipelineSettings.ReadQualitySettingsSnapshot(sf, manager.TypeTreeStore, BuildTarget.StandaloneWindows64);
        Assert.Equal(1, snapDefault.ActiveQualityIndex);
        Assert.Equal("Override", snapDefault.ActiveQualityName);
        Assert.True(snapDefault.QualityOverrideActive);
        Assert.Equal(500L, snapDefault.LevelPipelinePointers[1].m_PathID);
        Assert.Equal(4, snapDefault.Levels[1].ShadowCascades);
        Assert.Equal(120f, snapDefault.Levels[1].ShadowDistance);
        Assert.Equal(4, snapDefault.Levels[1].AntiAliasing);
        Assert.Equal(1.5f, snapDefault.Levels[1].LodBias);

        var snapAndroid = PlayerRenderPipelineSettings.ReadQualitySettingsSnapshot(sf, manager.TypeTreeStore, BuildTarget.Android);
        Assert.Equal(0, snapAndroid.ActiveQualityIndex);
        Assert.Equal("Fallback", snapAndroid.ActiveQualityName);
        Assert.False(snapAndroid.QualityOverrideActive);
    }

    [Fact]
    public void PlayerRenderPipelineProbe_BuiltIn_ReturnsDescriptorAndLegacyLabel()
    {
        using var dir = new TempDir();
        WriteBuiltInGraphicsPlayer(
            dir.Path,
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [(1, 2, 3, true, true, true, true)],
            deferredMode: 0,
            deferredShaderPathId: 0L);

        var sigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var warnings = new List<string>();
        var desc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, sigs, warnings);

        Assert.Equal(RenderPipelineFamily.BuiltIn, desc.Family);
        Assert.Equal(RenderPathKind.Deferred, desc.RenderingPath);
        Assert.Equal("Linear", desc.ColorSpace);
        Assert.Equal("Built-in", PlayerRenderPipelineProbe.Read(dir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), []));
        Assert.Contains(sigs, s => s.EndsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase));
        Assert.Equal(sigs.Count, desc.SignatureFiles.Count);
    }

    [Fact]
    public void PlayerRenderPipelineProbe_Lwrp_TypeTreeAndStripped_ResolveForwardAndSignatureFiles()
    {
        using (var typedDir = new TempDir())
        {
            WriteLwrpPlayer(typedDir.Path, stripped: false);
            var sigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var desc = PlayerRenderPipelineProbe.ReadDescriptor(typedDir.Path, sigs, []);
            Assert.Equal(RenderPipelineFamily.Lwrp, desc.Family);
            Assert.Equal(RenderPathKind.Forward, desc.RenderingPath);
            Assert.Equal("LWRP", PlayerRenderPipelineProbe.Read(typedDir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), []));
            Assert.Equal("4", desc.Generation);
            Assert.Contains(desc.SignatureFiles, p => p.EndsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase));
            Assert.Contains(desc.SignatureFiles, p => p.EndsWith("globalgamemanagers.assets", StringComparison.OrdinalIgnoreCase));
            Assert.Single(desc.Renderers);
            Assert.Equal(SettingProvenance.SerializedProven, desc.Renderers[0].Provenance);
        }

        using (var strippedDir = new TempDir())
        {
            WriteLwrpPlayer(strippedDir.Path, stripped: true);
            var sigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var desc = PlayerRenderPipelineProbe.ReadDescriptor(strippedDir.Path, sigs, []);
            Assert.Equal(RenderPipelineFamily.Lwrp, desc.Family);
            Assert.Equal(RenderPathKind.Forward, desc.RenderingPath);
            Assert.Equal("4", desc.Generation);
            Assert.Equal("LWRP", PlayerRenderPipelineProbe.FormatLegacyLabel(desc));
            Assert.Contains(sigs, p => p.EndsWith("globalgamemanagers.assets", StringComparison.OrdinalIgnoreCase));
        }
    }

    [Fact]
    public void PlayerRenderPipelineProbe_Urp_TypeTree_ResolvesAllModesMultipleRenderersAndFeatures()
    {
        using var dir = new TempDir();
        WriteMultiRendererUrpPlayer(dir.Path, defaultRendererIndex: 3);

        var sigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var desc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, sigs, []);

        Assert.Equal(RenderPipelineFamily.Urp, desc.Family);
        Assert.Equal("14", desc.Generation);
        Assert.Equal(3, desc.DefaultRendererIndex);
        Assert.Equal(RenderPathKind.DeferredPlus, desc.RenderingPath);
        Assert.Equal("DefaultUrpVolumeProfile", desc.DefaultVolumeProfileName);
        Assert.Equal(5, desc.Renderers.Count);
        Assert.Equal(RenderPathKind.Forward, desc.Renderers[0].RenderingPath);
        Assert.Equal(RenderPathKind.Deferred, desc.Renderers[1].RenderingPath);
        Assert.Equal(RenderPathKind.ForwardPlus, desc.Renderers[2].RenderingPath);
        Assert.Equal(RenderPathKind.DeferredPlus, desc.Renderers[3].RenderingPath);
        Assert.True(desc.Renderers[3].DecalsEnabled);
        Assert.Equal(1, desc.Renderers[3].DecalTechnique);
        Assert.True(desc.Renderers[3].SsaoEnabled);
        Assert.True(desc.Renderers[3].AccurateGbufferNormals);
        Assert.True(desc.Renderers[3].IntermediateTextureMode);
        Assert.Contains("DecalRendererFeature", desc.Renderers[3].FeatureClassNames);
        Assert.Contains("ScreenSpaceAmbientOcclusion", desc.Renderers[3].FeatureClassNames);
        Assert.Equal(RenderPathKind.Renderer2D, desc.Renderers[4].RenderingPath);
        Assert.True(desc.Renderers[4].Is2D);
        Assert.Equal("URP \u00B7 Universal Renderer", PlayerRenderPipelineProbe.FormatLegacyLabel(desc));
        Assert.Contains(desc.SignatureFiles, p => p.EndsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(desc.SignatureFiles, p => p.EndsWith("globalgamemanagers.assets", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void PlayerRenderPipelineProbe_Urp14Stripped_ResolvesDeferredPlusFeaturesAndGlobalProfile()
    {
        using var dir = new TempDir();
        WriteStrippedUrp14Player(dir.Path, renderingMode: 3);

        var sigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var desc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, sigs, []);

        Assert.Equal(RenderPipelineFamily.Urp, desc.Family);
        Assert.Equal("14", desc.Generation);
        Assert.Equal(RenderPathKind.DeferredPlus, desc.RenderingPath);
        Assert.Equal("Urp14Globals", desc.GlobalSettingsName);
        Assert.Equal("StrippedGlobalProfile", desc.DefaultVolumeProfileName);
        var renderer = Assert.Single(desc.Renderers);
        Assert.Equal(RenderPathKind.DeferredPlus, renderer.RenderingPath);
        Assert.True(renderer.DecalsEnabled);
        Assert.Equal(1, renderer.DecalTechnique);
        Assert.True(renderer.SsaoEnabled);
        Assert.True(renderer.AccurateGbufferNormals);
        Assert.True(renderer.IntermediateTextureMode);
        Assert.Equal(SettingProvenance.SerializedProven, renderer.Provenance);
        Assert.Contains("DecalRendererFeature", renderer.FeatureClassNames);
        Assert.Contains("ScreenSpaceAmbientOcclusion", renderer.FeatureClassNames);
        Assert.Contains(sigs, p => p.EndsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(sigs, p => p.EndsWith("globalgamemanagers.assets", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(0, RenderPathKind.Forward, false)]
    [InlineData(1, RenderPathKind.Deferred, false)]
    [InlineData(2, RenderPathKind.Both, false)]
    [InlineData(0, RenderPathKind.Forward, true)]
    [InlineData(1, RenderPathKind.Deferred, true)]
    [InlineData(2, RenderPathKind.Both, true)]
    public void PlayerRenderPipelineProbe_Hdrp_TypeTreeAndStripped_ResolveForwardDeferredAndBoth(
        int supportedLitShaderMode,
        RenderPathKind expectedPath,
        bool stripped)
    {
        using var dir = new TempDir();
        WriteHdrpPlayer(dir.Path, supportedLitShaderMode, stripped);

        var sigs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var desc = PlayerRenderPipelineProbe.ReadDescriptor(dir.Path, sigs, []);

        Assert.Equal(RenderPipelineFamily.Hdrp, desc.Family);
        Assert.Equal("14", desc.Generation);
        Assert.Equal(expectedPath, desc.RenderingPath);
        Assert.Equal("HDRP", PlayerRenderPipelineProbe.FormatLegacyLabel(desc));
        Assert.Contains(sigs, p => p.EndsWith("globalgamemanagers.assets", StringComparison.OrdinalIgnoreCase));
        if (!stripped)
        {
            Assert.Equal("HdrpDefaultProfile", desc.DefaultVolumeProfileName);
        }
    }

    [Fact]
    public void PlayerRenderPipelineProbe_CustomSrp_RecoversPartialFeaturesAndPath()
    {
        using (var typedDir = new TempDir())
        {
            WriteCustomSrpPlayer(typedDir.Path, stripped: false);
            var desc = PlayerRenderPipelineProbe.ReadDescriptor(typedDir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);

            Assert.Equal(RenderPipelineFamily.CustomSrp, desc.Family);
            Assert.Equal(RenderPathKind.Deferred, desc.RenderingPath);
            Assert.Contains("PlanarReflections", desc.RecoveredCustomFeatures);
            var renderer = Assert.Single(desc.Renderers);
            Assert.Equal(SettingProvenance.SerializedProven, renderer.Provenance);
            Assert.Equal(RenderPathKind.Deferred, renderer.RenderingPath);
            Assert.Equal(desc.DisplayName, PlayerRenderPipelineProbe.FormatLegacyLabel(desc));
        }

        using (var strippedDir = new TempDir())
        {
            WriteCustomSrpPlayer(strippedDir.Path, stripped: true);
            var desc = PlayerRenderPipelineProbe.ReadDescriptor(strippedDir.Path, new HashSet<string>(StringComparer.OrdinalIgnoreCase), []);

            Assert.Equal(RenderPipelineFamily.CustomSrp, desc.Family);
            Assert.Equal(RenderPathKind.Deferred, desc.RenderingPath);
            Assert.Empty(desc.Renderers);
        }
    }

    [Fact]
    public void ProjectRuntimeDetector_MultipleDataDirectories_ResolvesEachPlayerEvenWhenOnlyOneHasAnExecutable()
    {
        using var dir = new TempDir();
        string alphaData = Path.Combine(dir.Path, "Alpha_Data");
        string betaData = Path.Combine(dir.Path, "Beta_Data");
        Directory.CreateDirectory(alphaData);
        Directory.CreateDirectory(betaData);

        WriteBuiltInGraphicsPlayer(alphaData, "2022.3.20f1", BuildTarget.StandaloneWindows64, [(1, 2, 1, false, false, false, false)], 0, 0L);
        WriteMultiRendererUrpPlayer(betaData, defaultRendererIndex: 0);
        File.WriteAllBytes(Path.Combine(dir.Path, "Beta.exe"), [0x4D, 0x5A]);

        var detector = new ProjectRuntimeDetector();
        var result = detector.Detect(dir.Path);

        Assert.Null(result.RenderPipelineDescriptor);
        Assert.Empty(result.RenderPipeline);
        Assert.Collection(result.PlayerPipelines,
            alpha =>
            {
                Assert.Equal(alphaData, alpha.DataDirectory);
                Assert.Equal(RenderPipelineFamily.BuiltIn, alpha.Descriptor.Family);
                Assert.Equal("Built-in", alpha.RenderPipeline);
            },
            beta =>
            {
                Assert.Equal(betaData, beta.DataDirectory);
                Assert.Equal(RenderPipelineFamily.Urp, beta.Descriptor.Family);
                Assert.StartsWith("URP", beta.RenderPipeline, StringComparison.Ordinal);
            });
        Assert.DoesNotContain(result.Warnings, w => w.Contains("ignored", StringComparison.OrdinalIgnoreCase));

        string sigBefore = result.Signature;
        string alphaGgm = Path.Combine(alphaData, "globalgamemanagers");
        File.SetLastWriteTimeUtc(alphaGgm, File.GetLastWriteTimeUtc(alphaGgm).AddSeconds(5));
        var afterTouch = detector.Detect(dir.Path);
        Assert.NotEqual(sigBefore, afterTouch.Signature);

        string betaSettings = Path.Combine(betaData, "globalgamemanagers.assets");
        File.SetLastWriteTimeUtc(betaSettings, File.GetLastWriteTimeUtc(betaSettings).AddSeconds(5));
        Assert.NotEqual(afterTouch.Signature, detector.Detect(dir.Path).Signature);
    }

    [Fact]
    public async Task ProjectAnalysisService_PreservesNestedPlayersAndTheirRenderersAcrossCacheReloads()
    {
        using var dir = new TempDir();
        string root = Path.Combine(dir.Path, "Collection");
        string classic = Path.Combine(root, "Release_Data");
        string modern = Path.Combine(root, "Tools", "Editors", "Windows", "Release_Data");
        string classicLevel = Path.Combine(classic, "level0");
        string modernLevel = Path.Combine(modern, "level0");
        Directory.CreateDirectory(classic);
        Directory.CreateDirectory(modern);
        WriteBuiltInGraphicsPlayer(classic, "2022.3.20f1", BuildTarget.StandaloneWindows64, [(1, 2, 1, false, false, false, false)], 0, 0L);
        WriteMultiRendererUrpPlayer(modern, defaultRendererIndex: 0);
        Directory.CreateDirectory(Path.Combine(classic, "Managed"));
        Directory.CreateDirectory(Path.Combine(modern, "Managed"));
        File.WriteAllBytes(Path.Combine(classic, "Managed", "Assembly-CSharp.dll"), [1]);
        File.WriteAllBytes(Path.Combine(modern, "Managed", "Assembly-CSharp.dll"), [2]);
        File.WriteAllBytes(Path.Combine(modern, "Managed", "Renderer.dll"), [3]);
        string catalogDir = Path.Combine(modern, "StreamingAssets", "aa");
        Directory.CreateDirectory(catalogDir);
        File.WriteAllText(Path.Combine(catalogDir, "catalog.json"),
            """{"m_ProviderIds":[],"m_InternalIds":["assets.bundle"]}""");

        var service = new ProjectAnalysisService(Path.Combine(dir.Path, "Cache"));
        string cacheDir = service.GetProjectCacheDirectory(root);
        Directory.CreateDirectory(cacheDir);
        File.WriteAllText(Path.Combine(cacheDir, ProjectAnalysisService.AnalysisFileName),
            """{"Status":"Ready","RenderPipeline":"Built-in"}""");
        Assert.Null(service.TryLoadCachedReport(root));
        var analysis = await service.AnalyzeProjectAsync(root);
        Assert.False(analysis.FromCache);
        Assert.Equal(ProjectAnalysisStatus.Ready, analysis.Report.Status);
        var cached = await service.AnalyzeProjectAsync(root);
        Assert.True(cached.FromCache);
        var report = cached.Report.Clone();
        Assert.Equal(2, report.PlayerPipelines.Count);
        Assert.Equal(3, report.ManagedAssemblyCount);
        Assert.Equal(1, report.AddressablesBundleCount);
        Assert.Contains("2 projects", report.BuildRuntimeBadge(), StringComparison.Ordinal);
        Assert.Contains("Built-in", report.BuildRuntimeBadge(), StringComparison.Ordinal);
        Assert.Contains("URP", report.BuildRuntimeBadge(), StringComparison.Ordinal);
        Assert.Null(report.FindPlayerPipeline(Path.Combine(root, "Release_Data_copy", "level0")));
        Assert.Null(report.FindPlayerPipeline(Path.Combine(classic, "..", "level0")));
        Assert.Null(report.FindPlayerPipeline("level0"));
        var first = Assert.IsType<PlayerPipelineInfo>(report.FindPlayerPipeline(classicLevel));
        var second = Assert.IsType<PlayerPipelineInfo>(report.FindPlayerPipeline(Path.GetRelativePath(root, modernLevel)));
        Assert.Equal(RenderPipelineFamily.BuiltIn, first.Descriptor.Family);
        Assert.Equal(RenderPipelineFamily.Urp, second.Descriptor.Family);
        Assert.Equal(1, first.ManagedAssemblyCount);
        Assert.Equal(2, second.ManagedAssemblyCount);
        Assert.False(first.HasAddressables);
        Assert.True(second.HasAddressables);
        Assert.Equal(0, first.AddressablesBundleCount);
        Assert.Equal(1, second.AddressablesBundleCount);
        Assert.Contains("Renderer: Built-in", report.BuildRuntimeBadge(classicLevel), StringComparison.Ordinal);
        Assert.DoesNotContain("URP", report.BuildRuntimeBadge(classicLevel), StringComparison.Ordinal);
        Assert.Contains("Renderer: URP", report.BuildRuntimeBadge(modernLevel), StringComparison.Ordinal);
        Assert.DoesNotContain("Built-in", report.BuildRuntimeBadge(modernLevel), StringComparison.Ordinal);

        var standalone = await service.AnalyzeProjectAsync(modern);
        Assert.Single(standalone.Report.PlayerPipelines);
        Assert.Equal(second.RenderPipeline, standalone.Report.RenderPipeline);
        Assert.Equal(standalone.Report.BuildRuntimeBadge(), standalone.Report.BuildRuntimeBadge(modernLevel));
    }

    [Fact]
    public void ProjectRuntimeDetector_PlainDataDirectories_StayConsistentWithUnityPlayerScope()
    {
        using var dir = new TempDir();
        string alphaData = Path.Combine(dir.Path, "Alpha", "Data");
        string betaData = Path.Combine(dir.Path, "Beta", "Data");
        Directory.CreateDirectory(alphaData);
        Directory.CreateDirectory(betaData);

        WriteBuiltInGraphicsPlayer(alphaData, "2022.3.20f1", BuildTarget.StandaloneWindows64, [(1, 2, 1, false, false, false, false)], 0, 0L);
        WriteMultiRendererUrpPlayer(betaData, defaultRendererIndex: 0);

        var detector = new ProjectRuntimeDetector();
        var result = detector.Detect(dir.Path);

        Assert.Equal(2, result.PlayerPipelines.Count);
        foreach (var player in result.PlayerPipelines)
        {
            string? scopeDir = UnityPlayerScope.GetDataDirectory(Path.Combine(player.DataDirectory, "globalgamemanagers"));
            Assert.NotNull(scopeDir);
            Assert.Equal(
                player.DataDirectory.Replace('\\', '/').TrimEnd('/'),
                scopeDir,
                ignoreCase: OperatingSystem.IsWindows());
        }
    }

    [Theory]
    [InlineData("2022.3.62f3-BuiltIn-Linear", "2022.3.62f3", RenderPipelineKind.BuiltIn)]
    [InlineData("6000.0.85f2-BuiltIn-Linear", "6000.0.85f2", RenderPipelineKind.BuiltIn)]
    [InlineData("6000.0.85f2-Urp-Linear", "6000.0.85f2", RenderPipelineKind.Urp)]
    public void RealCorpus_VisualReferenceBundles_ExtractVerifiedCameraAndPipelineMetadata(
        string folderName,
        string expectedVersionPrefix,
        RenderPipelineKind expectedShaderPipeline)
    {
        string bundlePath = Path.Combine(
            SyntheticSerializedFile.LocateRepositoryRoot(),
            "AssetStudio.Tests",
            "Fixtures",
            "VisualReference",
            folderName,
            "visual_reference_scene.bundle");
        Assert.True(File.Exists(bundlePath), $"Missing visual reference bundle: {bundlePath}");

        using var manager = new AssetsManager();
        manager.LoadFiles(bundlePath);

        var serializedFiles = manager.assetsFileList.Where(sf => sf != null).ToArray();
        Assert.NotEmpty(serializedFiles);
        Assert.Contains(serializedFiles, sf => sf.unityVersion.StartsWith(expectedVersionPrefix, StringComparison.Ordinal));

        var nativeCameras = serializedFiles.SelectMany(sf => sf.Objects.OfType<Camera>()).ToArray();
        Assert.NotEmpty(nativeCameras);
        Assert.All(nativeCameras, c =>
        {
            Assert.False(c.IsTruncated);
            Assert.True(c.HasSerializedHdr);
            Assert.True(c.HasSerializedMsaa);
            Assert.True(c.HasSerializedCameraFlags);
        });

        var camData = SceneCameraReader.Read(serializedFiles, resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.NotEmpty(camData.Cameras);
        Assert.Contains(camData.Cameras, c => MathF.Abs(c.FieldOfView - 42f) < 0.05f && c.AllowHdr == true && c.AllowMsaa == false);
        Assert.All(camData.Cameras, c => Assert.Equal(SettingProvenance.SerializedProven, c.SettingsProvenance));

        bool hasUrpCameraData = serializedFiles
            .SelectMany(sf => sf.Objects.OfType<MonoScript>())
            .Any(ms => ms.m_Namespace == "UnityEngine.Rendering.Universal" && ms.m_ClassName == "UniversalAdditionalCameraData");
        if (hasUrpCameraData)
        {
            Assert.NotNull(camData.ShaderError);
        }
        else
        {
            Assert.Null(camData.ShaderError);
        }

        var shaderPipelines = serializedFiles
            .SelectMany(sf => sf.Objects.OfType<Shader>())
            .Select(sh => RenderPipelineDetector.Detect(ShaderPreviewReader.Read(sh)))
            .ToArray();
        Assert.NotEmpty(shaderPipelines);
        Assert.Contains(shaderPipelines, p => p == expectedShaderPipeline);
    }

    [Theory]
    [InlineData("2022.3/player-mono/sharedassets0.assets", "2022.3.62f3")]
    [InlineData("6000.5/player-mono/sharedassets0.assets", "6000.5.10f1")]
    public void RealCorpus_PlayerMonoAssets_LoadCleanlyWithoutPipelineErrors(string relativePath, string expectedVersionPrefix)
    {
        using var manager = new AssetsManager();
        manager.LoadFiles(UnityFixtureCorpus.File(relativePath));

        var sf = Assert.Single(manager.assetsFileList);
        Assert.StartsWith(expectedVersionPrefix, sf.unityVersion, StringComparison.Ordinal);

        var data = SceneCameraReader.Read([sf], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        var shaders = sf.Objects.OfType<Shader>().ToArray();
        Assert.NotEmpty(shaders);
        Assert.All(shaders, sh => Assert.Equal(RenderPipelineKind.BuiltIn, RenderPipelineDetector.Detect(ShaderPreviewReader.Read(sh))));
    }

    [Fact]
    public void SceneCameraReader_UrpMultipleCameras_PreserveDistinctRenderersAndPaths()
    {
        using var dir = new TempDir();
        WriteMultiRendererUrpScenePlayer(dir.Path);

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));

        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(5, data.Cameras.Length);
        Assert.NotNull(data.UrpRenderersByIndex);
        Assert.Equal(5, data.UrpRenderersByIndex!.Count);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = data.ActiveRenderPipeline,
            DefaultRenderer = data.DefaultRenderer,
            Cameras = data.Cameras,
            CameraVolumes = data.Volumes,
            UrpSettings = data.UrpSettings,
            UrpRenderersByIndex = data.UrpRenderersByIndex,
            RendererNamesByIndex = data.RendererNamesByIndex,
            PipelineDescriptor = data.PipelineDescriptor,
            EnvironmentProvenance = data.EnvironmentProvenance
        };

        (string Name, int Index, RenderPathKind Path)[] expected =
        [
            ("CamForward", 0, RenderPathKind.Forward),
            ("CamDeferred", 1, RenderPathKind.Deferred),
            ("CamForwardPlus", 2, RenderPathKind.ForwardPlus),
            ("CamDeferredPlus", 3, RenderPathKind.DeferredPlus),
            ("Cam2D", 4, RenderPathKind.Renderer2D)
        ];

        foreach (var (camName, rendererIdx, expectedPath) in expected)
        {
            var cam = Assert.Single(data.Cameras, c => c.Name == camName);
            Assert.Equal(rendererIdx, cam.RendererIndex);
            Assert.Equal(expectedPath, cam.RenderingPath);
            Assert.Equal(expectedPath, env.ResolveRenderingPathForCamera(cam));
            var settings = env.ResolveUrpSettingsForCamera(cam);
            Assert.NotNull(settings);
            if (expectedPath != RenderPathKind.Renderer2D)
            {
                Assert.Equal(expectedPath, settings!.Value.ResolvedRenderPath);
            }
        }

        Assert.NotNull(data.PipelineDescriptor);
        Assert.Equal(5, data.PipelineDescriptor!.Renderers.Count);
        Assert.True(data.PipelineDescriptor.Renderers[3].AccurateGbufferNormals);
        Assert.True(data.PipelineDescriptor.Renderers[3].IntermediateTextureMode);
        Assert.False(data.PipelineDescriptor.Renderers[0].IntermediateTextureMode);
    }

    [Fact]
    public void SceneCameraReader_UrpCameraStack_PreservesOverlayStackCamerasAndIsOverlay()
    {
        using var dir = new TempDir();
        WriteUrpCameraStackPlayer(dir.Path, stripped: false);

        using (var manager = new AssetsManager())
        {
            manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
            var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));
            var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
            Assert.Null(data.ShaderError);

            var baseCam = Assert.Single(data.Cameras, c => c.Name == "BaseCam");
            var overlayCam = Assert.Single(data.Cameras, c => c.Name == "OverlayCam");
            Assert.False(baseCam.IsOverlay);
            Assert.True(overlayCam.IsOverlay);
            Assert.NotNull(baseCam.OverlayStackCameras);
            var stacked = Assert.Single(baseCam.OverlayStackCameras!);
            Assert.Equal(overlayCam.Source.PathId, stacked.PathId);
        }

        using var strippedDir = new TempDir();
        WriteUrpCameraStackPlayer(strippedDir.Path, stripped: true);
        using (var manager = new AssetsManager())
        {
            manager.LoadFiles(Path.Combine(strippedDir.Path, "globalgamemanagers"), Path.Combine(strippedDir.Path, "globalgamemanagers.assets"), Path.Combine(strippedDir.Path, "level0"));
            var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));
            var data = SceneCameraReader.Read([level0], name => Path.Combine(strippedDir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
            Assert.Null(data.ShaderError);

            var baseCam = Assert.Single(data.Cameras, c => c.Name == "BaseCam");
            var overlayCam = Assert.Single(data.Cameras, c => c.Name == "OverlayCam");
            Assert.False(baseCam.IsOverlay);
            Assert.True(overlayCam.IsOverlay);
            Assert.NotNull(baseCam.OverlayStackCameras);
            Assert.Equal(overlayCam.Source.PathId, Assert.Single(baseCam.OverlayStackCameras!).PathId);
        }
    }

    [Fact]
    public void SceneCameraReader_UrpRenderPostProcessingDisabled_PreservesGradingWhileEvaluateReturnsDefault()
    {
        using var dir = new TempDir();
        WriteUrpPostProcessingTogglePlayer(dir.Path);

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));

        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);

        var disabledCam = Assert.Single(data.Cameras, c => c.Name == "NoPostCam");
        Assert.False(disabledCam.RenderPostProcessing);
        Assert.NotNull(disabledCam.Grading);
        Assert.Equal(0x04u, disabledCam.Grading!.Value.LayerMask);
        Assert.NotNull(disabledCam.Grading.Value.TriggerUnity);
        Assert.Equal(new NVector3(3f, 4f, 5f), disabledCam.Grading.Value.TriggerUnity!.Value);

        var stack = new Scene3DCameraVolumeStack(
            HdrGrading: true,
            InspectionGrading: disabledCam.Grading,
            Volumes:
            [
                new Scene3DColorVolume(1f, 0f, null, PostExposure: 2.5f, Contrast: 30f, Saturation: -20f, Tonemapping: Scene3DTonemapping.Aces)
                {
                    Layer = 2
                }
            ]);

        var evaluatedDisabled = stack.Evaluate(NVector3.Zero, default, disabledCam);
        Assert.Equal(default, evaluatedDisabled);

        var enabledCam = disabledCam with { RenderPostProcessing = true };
        var evaluatedEnabled = stack.Evaluate(NVector3.Zero, default, enabledCam);
        Assert.Equal(2.5f, evaluatedEnabled.PostExposure);
        Assert.Equal(30f, evaluatedEnabled.Contrast);
        Assert.Equal(-20f, evaluatedEnabled.Saturation);
        Assert.Equal(Scene3DTonemapping.Aces, evaluatedEnabled.Tonemapping);
    }

    [Fact]
    public void SceneCameraReader_HdrpDifferingActiveCameras_PreservePerCameraSettingsAndRecordConflict()
    {
        using var dir = new TempDir();
        WriteHdrpDifferingCamerasPlayer(dir.Path);

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));

        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.NotNull(data.PipelineDescriptor);
        Assert.Equal(RenderPipelineFamily.Hdrp, data.PipelineDescriptor!.Family);
        Assert.Contains(data.PipelineDescriptor.Conflicts, c => c.Category == "HdrpCameraFrameSettings");

        var mainCam = Assert.Single(data.Cameras, c => c.Name == "MainHdrpCam");
        var secondaryCam = Assert.Single(data.Cameras, c => c.Name == "SecondaryHdrpCam");
        Assert.NotNull(mainCam.Hdrp);
        Assert.NotNull(secondaryCam.Hdrp);
        Assert.True(mainCam.Hdrp!.Value.CustomRenderingSettings);
        Assert.Equal(1, mainCam.Hdrp.Value.CameraLitShaderMode);
        Assert.Equal(RenderPathKind.Deferred, mainCam.RenderingPath);
        Assert.True(secondaryCam.Hdrp!.Value.CustomRenderingSettings);
        Assert.Equal(0, secondaryCam.Hdrp.Value.CameraLitShaderMode);
        Assert.Equal(RenderPathKind.Forward, secondaryCam.RenderingPath);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SceneCameraReader_LwrpPostProcessVolume_DecodesTypeTreeAndStrippedColorGrading(bool stripped)
    {
        using var dir = new TempDir();
        WriteLwrpPostProcessVolumePlayer(dir.Path, stripped);

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));

        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.Lightweight, data.ActiveRenderPipeline);
        Assert.NotNull(data.Volumes);
        var volume = Assert.Single(data.Volumes!.Volumes);
        Assert.Equal(1.25f, volume.PostExposure);
        Assert.Equal(15f, volume.Contrast);
        Assert.Equal(-10f, volume.Saturation);
        Assert.Equal(Scene3DTonemapping.Aces, volume.Tonemapping);
    }

    [Fact]
    public void SceneCameraReader_CompetingPipelines_QualityOverridesGraphicsAndRecordsAllConflicts()
    {
        using var dir = new TempDir();
        WriteCompetingPipelinesPlayer(dir.Path, mode: "quality-override");

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));

        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.NotNull(data.PipelineDescriptor);
        Assert.Equal(RenderPipelineFamily.Urp, data.PipelineDescriptor!.Family);
        Assert.True(data.PipelineDescriptor.QualityOverrideActive);
        Assert.Equal(SettingProvenance.SerializedProven, data.EnvironmentProvenance);
        Assert.True(data.PipelineDescriptor.Conflicts.Count(c => c.Category == "CompetingPipelineAsset") >= 3);
        Assert.Contains(data.PipelineDescriptor.Conflicts, c => c.IgnoredSource != null && c.IgnoredSource.Contains("StaleHdrp", StringComparison.Ordinal));
        Assert.Contains(data.PipelineDescriptor.Conflicts, c => c.IgnoredSource != null && c.IgnoredSource.Contains("StaleLwrp", StringComparison.Ordinal));
        Assert.Contains(data.PipelineDescriptor.Conflicts, c => c.IgnoredSource != null && c.IgnoredSource.Contains("StaleCustom", StringComparison.Ordinal));
    }

    [Fact]
    public void SceneCameraReader_CompetingPipelines_GraphicsSettingsAndBuiltInNullWinOverStaleAssets()
    {
        using var dir = new TempDir();
        WriteCompetingPipelinesPlayer(dir.Path, mode: "builtin-null");

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));

        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal("Built-in", data.ActiveRenderPipeline);
        Assert.NotNull(data.PipelineDescriptor);
        Assert.Equal(RenderPipelineFamily.BuiltIn, data.PipelineDescriptor!.Family);
        Assert.Equal(SettingProvenance.SerializedProven, data.EnvironmentProvenance);
        Assert.True(data.PipelineDescriptor.Conflicts.Count(c => c.Category == "CompetingPipelineAsset") >= 4);
    }

    [Fact]
    public void SceneCameraReader_CompetingPipelines_FallbackUsesActiveCameraAdditionalData()
    {
        using var dir = new TempDir();
        WriteCompetingPipelinesPlayer(dir.Path, mode: "fallback-camera");

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));

        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.Lightweight, data.ActiveRenderPipeline);
        Assert.Equal(SettingProvenance.Inferred, data.EnvironmentProvenance);
        Assert.NotNull(data.PipelineDescriptor);
        Assert.Equal(RenderPipelineFamily.Lwrp, data.PipelineDescriptor!.Family);
        Assert.Contains(data.PipelineDescriptor.Conflicts, c => c.Category == "CompetingPipelineAsset");
    }

    [Fact]
    public void MaterialShaderPreviewCoordinator_DetectProjectRenderPipelineHint_ResolvesAllFamiliesAndPrecedence()
    {
        Assert.Equal(RenderPipelineKind.BuiltIn, MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            false, false, null, null, null, null,
            sceneDescriptor: new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn }));

        Assert.Equal(RenderPipelineKind.Urp, MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            false, false, null, null, null, null,
            sceneDescriptor: new RenderPipelineDescriptor { Family = RenderPipelineFamily.Lwrp }));

        Assert.Equal(RenderPipelineKind.Urp, MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            false, false, null, null, null, null,
            sceneDescriptor: new RenderPipelineDescriptor { Family = RenderPipelineFamily.Urp }));

        Assert.Equal(RenderPipelineKind.Hdrp, MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            false, false, null, null, null, null,
            sceneDescriptor: new RenderPipelineDescriptor { Family = RenderPipelineFamily.Hdrp }));

        Assert.Equal(RenderPipelineKind.CustomSrp, MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            false, false, null, null, null, null,
            sceneDescriptor: new RenderPipelineDescriptor { Family = RenderPipelineFamily.CustomSrp }));

        Assert.Equal(RenderPipelineKind.Hdrp, MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            hasSceneEnvironment: true,
            sceneUsesUniversalPipeline: true,
            sceneActiveRenderPipeline: "URP",
            projectSessionPipeline: "Built-in",
            currentAnalysisReportPipeline: null,
            currentAnalysisResultPipeline: null,
            sceneDescriptor: new RenderPipelineDescriptor { Family = RenderPipelineFamily.Urp, QualityOverrideActive = false },
            projectDescriptor: new RenderPipelineDescriptor { Family = RenderPipelineFamily.Hdrp, QualityOverrideActive = true }));

        Assert.Equal(RenderPipelineKind.Urp, MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(
            hasSceneEnvironment: true,
            sceneUsesUniversalPipeline: false,
            sceneActiveRenderPipeline: null,
            projectSessionPipeline: "URP",
            currentAnalysisReportPipeline: null,
            currentAnalysisResultPipeline: null,
            sceneDescriptor: new RenderPipelineDescriptor { Family = RenderPipelineFamily.Unknown },
            projectDescriptor: null));

        Assert.Null(MaterialShaderPreviewCoordinator.DetectProjectRenderPipelineHint(false, false, null, null, null, null));
    }

    [Fact]
    public void Provenance_DistinguishesSerializedProvenInferredAndDefaultAcrossLayers()
    {
        var defaultCam = new Scene3DCameraInfo(
            Scene3DAssetRef.Empty, "DefaultCam", NVector3.Zero, NVector3.UnitZ, NVector3.UnitY, 0.1f, 100f, 60f, null, uint.MaxValue, true, true, false, null, null);
        Assert.Equal(SettingProvenance.Default, defaultCam.SettingsProvenance);
        Assert.Equal(SettingProvenance.Default, default(Scene3DHdrpFrameSettings).Provenance);
        Assert.Equal(SettingProvenance.Default, default(Scene3DUrpRendererSettings).Provenance);
        Assert.Equal(SettingProvenance.Default, new Scene3DEnvironmentInfo().EnvironmentProvenance);

        using var dir = new TempDir();
        WriteMultiRendererUrpScenePlayer(dir.Path, serializeProbeAtlas: false);
        using (var manager = new AssetsManager())
        {
            manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
            var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));
            var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);

            Assert.Equal(SettingProvenance.SerializedProven, data.EnvironmentProvenance);
            Assert.Equal(SettingProvenance.SerializedProven, data.UrpRenderersByIndex![0].Provenance);
            Assert.True(data.UrpRenderersByIndex[2].ReflectionProbeAtlas);
            Assert.Equal(SettingProvenance.Inferred, data.UrpRenderersByIndex[2].Provenance);
            Assert.True(data.UrpRenderersByIndex[3].ReflectionProbeAtlas);
            Assert.Equal(SettingProvenance.Inferred, data.UrpRenderersByIndex[3].Provenance);
        }

        using var serializedAtlasDir = new TempDir();
        WriteMultiRendererUrpScenePlayer(serializedAtlasDir.Path, serializeProbeAtlas: true);
        using (var manager = new AssetsManager())
        {
            manager.LoadFiles(Path.Combine(serializedAtlasDir.Path, "globalgamemanagers"), Path.Combine(serializedAtlasDir.Path, "globalgamemanagers.assets"), Path.Combine(serializedAtlasDir.Path, "level0"));
            var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));
            var data = SceneCameraReader.Read([level0], name => Path.Combine(serializedAtlasDir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);

            Assert.True(data.UrpRenderersByIndex![2].ReflectionProbeAtlas);
            Assert.Equal(SettingProvenance.SerializedProven, data.UrpRenderersByIndex[2].Provenance);
            Assert.True(data.UrpRenderersByIndex[3].ReflectionProbeAtlas);
            Assert.Equal(SettingProvenance.SerializedProven, data.UrpRenderersByIndex[3].Provenance);
        }
    }

    [Fact]
    public void ResolutionAndDetectorSignatures_InvalidateAcrossPipelinePathQualityTierPlatformColorSpaceAndFeatures()
    {
        var baseDesc = new RenderPipelineDescriptor
        {
            Family = RenderPipelineFamily.Urp,
            Generation = "14",
            RenderingPath = RenderPathKind.Forward,
            Platform = BuildTarget.StandaloneWindows64,
            GraphicsTier = GraphicsTierLevel.Tier3,
            ActiveQualityLevelIndex = 1,
            QualityOverrideActive = false,
            DefaultRendererIndex = 0,
            ColorSpace = "Linear",
            PipelineAssetName = "UrpAsset",
            PipelineScriptClassName = "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset",
            Renderers =
            [
                new ResolvedRendererDescriptor(0, "Universal Renderer", "UniversalRendererData", RenderPathKind.Forward, false, false, 0, false, false, false, ["FeatureA"], SettingProvenance.SerializedProven)
            ]
        };

        string sigBase = baseDesc.ComputeResolutionSignature();
        Assert.Equal(sigBase, (baseDesc with { }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { Family = RenderPipelineFamily.Hdrp }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { Generation = "17" }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { RenderingPath = RenderPathKind.DeferredPlus }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { Platform = BuildTarget.Android }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { GraphicsTier = GraphicsTierLevel.Tier1 }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { ActiveQualityLevelIndex = 2 }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { QualityOverrideActive = true }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { DefaultRendererIndex = 1 }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { ColorSpace = "Gamma" }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with
        {
            Renderers =
            [
                new ResolvedRendererDescriptor(0, "Universal Renderer", "UniversalRendererData", RenderPathKind.Forward, false, true, 1, true, false, false, ["FeatureA", "DecalRendererFeature"], SettingProvenance.SerializedProven)
            ]
        }).ComputeResolutionSignature());

        using var dir = new TempDir();
        string artifact = Path.Combine(dir.Path, "globalgamemanagers");
        File.WriteAllBytes(artifact, [1, 2, 3, 4]);
        string detSigA = ProjectRuntimeDetector.ComputeSignature(dir.Path, [artifact], caseSensitive: false, pipelineResolutionSignature: sigBase);
        string detSigB = ProjectRuntimeDetector.ComputeSignature(dir.Path, [artifact], caseSensitive: false, pipelineResolutionSignature: (baseDesc with { ActiveQualityLevelIndex = 2 }).ComputeResolutionSignature());
        Assert.NotEqual(detSigA, detSigB);
    }

    [Fact]
    public void Scene3DEnvironmentInfo_EffectivePipelineSignature_InvalidatesAcrossCameraHdrpAndQualitySwitches()
    {
        var desc = new RenderPipelineDescriptor
        {
            Family = RenderPipelineFamily.Urp,
            RenderingPath = RenderPathKind.Forward,
            DefaultRendererIndex = 0,
            ActiveQualityLevelIndex = 1
        };

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "URP",
            PipelineDescriptor = desc,
            UrpRenderersByIndex = new Dictionary<int, Scene3DUrpRendererSettings>
            {
                [0] = new(RenderingMode: 0, Provenance: SettingProvenance.SerializedProven),
                [1] = new(RenderingMode: 1, Provenance: SettingProvenance.SerializedProven),
                [2] = new(RenderingMode: 2, ReflectionProbeAtlas: true, Provenance: SettingProvenance.Inferred),
                [3] = new(RenderingMode: 3, ReflectionProbeAtlas: true, DecalTechnique: 1, SsaoEnabled: true, Provenance: SettingProvenance.SerializedProven),
                [4] = new(RenderingMode: 0, Provenance: SettingProvenance.SerializedProven)
            },
            RendererNamesByIndex = new Dictionary<int, string>
            {
                [0] = "Forward",
                [1] = "Deferred",
                [2] = "Forward+",
                [3] = "Deferred+",
                [4] = "2D Renderer"
            }
        };

        var sigs = new HashSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < 5; i++)
        {
            var cam = new Scene3DCameraInfo(new("level0", i + 1), $"Cam{i}", NVector3.Zero, NVector3.UnitZ, NVector3.UnitY, 0.1f, 100f, 60f, null, uint.MaxValue, true, i == 0, false, null, null)
            {
                RendererIndex = i,
                RenderingPath = i == 4 ? RenderPathKind.Renderer2D : RenderPathKindMapping.FromUrpRenderingMode(i)
            };
            Assert.True(sigs.Add(env.ComputeEffectivePipelineSignature(cam)));
        }

        var cam0 = new Scene3DCameraInfo(new("level0", 1), "Cam0", NVector3.Zero, NVector3.UnitZ, NVector3.UnitY, 0.1f, 100f, 60f, null, uint.MaxValue, true, true, false, null, null) { RendererIndex = 0 };
        Assert.NotEqual(env.ComputeEffectivePipelineSignature(cam0, qualityLevelOverride: 0), env.ComputeEffectivePipelineSignature(cam0, qualityLevelOverride: 2));

        var hdrpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(true, true, 4, SupportedLitShaderMode: 2, Provenance: SettingProvenance.SerializedProven),
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.Hdrp, RenderingPath = RenderPathKind.Both }
        };
        var hdrpForward = cam0 with { Hdrp = new Scene3DHdrpCameraData(Scene3DHdrpClearColorMode.Sky, NVector4.Zero, 1u, SupportedLitShaderMode: 0, CameraLitShaderMode: 0, CustomRenderingSettings: true, Provenance: SettingProvenance.SerializedProven) };
        var hdrpDeferred = cam0 with { Hdrp = new Scene3DHdrpCameraData(Scene3DHdrpClearColorMode.Sky, NVector4.Zero, 1u, SupportedLitShaderMode: 1, CameraLitShaderMode: 1, CustomRenderingSettings: true, Provenance: SettingProvenance.SerializedProven) };
        Assert.NotEqual(hdrpEnv.ComputeEffectivePipelineSignature(hdrpForward), hdrpEnv.ComputeEffectivePipelineSignature(hdrpDeferred));
    }

    [Fact]
    public void SceneRenderingCoordinator_CameraSwitch_InvalidatesStateAndRotatesVariantsMonotonically()
    {
        using var manager = new AssetsManager();
        var host = new MutablePipelineRenderingHost(manager);
        using var state = new Scene3DShaderViewSessionState();
        using var coordinator = new SceneRenderingCoordinator(state, host);

        var applyMethod = typeof(SceneRenderingCoordinator).GetMethod("ApplyEffectivePipelineSignatureIfChanged", BindingFlags.Instance | BindingFlags.NonPublic);
        var mismatchMethod = typeof(SceneRenderingCoordinator).GetMethod("HasHostPipelineSignatureMismatch", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(applyMethod);
        Assert.NotNull(mismatchMethod);

        (string Sig, bool Uses2D)[] sequence =
        [
            ("urp|mode:Forward", false),
            ("urp|mode:Deferred", false),
            ("urp|mode:ForwardPlus", false),
            ("urp|mode:DeferredPlus", false),
            ("urp|mode:Renderer2D", true),
            ("urp|mode:Forward", false)
        ];

        host.EffectivePipelineSignature = sequence[0].Sig;
        bool initial = Assert.IsType<bool>(applyMethod!.Invoke(coordinator, [sequence[0].Sig, sequence[0].Uses2D]));
        Assert.False(initial);

        var initialVariants = state.Variants;
        int lastCursor = initialVariants.ReserveKey();
        state.MaterialStates[lastCursor] = Scene3DShaderAssetState.Ready;
        state.AnimatedMaterials.Add(lastCursor);
        state.MaterialsRequiringFullMesh.Add(lastCursor);

        Assert.False(Assert.IsType<bool>(applyMethod.Invoke(coordinator, [sequence[0].Sig, sequence[0].Uses2D])));
        Assert.Same(initialVariants, state.Variants);
        Assert.Single(state.MaterialStates);

        var previousVariants = initialVariants;
        for (int i = 1; i < sequence.Length; i++)
        {
            host.EffectivePipelineSignature = sequence[i].Sig;
            Assert.True(Assert.IsType<bool>(mismatchMethod!.Invoke(coordinator, null)));

            bool invalidated = Assert.IsType<bool>(applyMethod.Invoke(coordinator, [sequence[i].Sig, sequence[i].Uses2D]));
            Assert.True(invalidated);
            Assert.NotSame(previousVariants, state.Variants);
            Assert.True(state.Variants.CurrentKey >= lastCursor);
            int nextKey = state.Variants.ReserveKey();
            Assert.True(nextKey > lastCursor);
            lastCursor = nextKey;

            Assert.Empty(state.MaterialStates);
            Assert.Empty(state.AnimatedMaterials);
            Assert.Empty(state.MaterialsRequiringFullMesh);
            Assert.Equal(0, state.NextPrepItem);
            Assert.True(state.HasMoreToPrepare);
            Assert.True(state.DrawStateDirty);
            Assert.True(state.AssetsChanged);
            Assert.True(state.NeedsFrameRefresh);

            state.MaterialStates[nextKey] = Scene3DShaderAssetState.Ready;
            state.AnimatedMaterials.Add(nextKey);
            state.MaterialsRequiringFullMesh.Add(nextKey);
            state.HasMoreToPrepare = false;
            state.DrawStateDirty = false;
            state.AssetsChanged = false;
            state.NeedsFrameRefresh = false;
            previousVariants = state.Variants;
        }
    }

    [Fact]
    public void SceneMaterialVariants_TryGetRealMaterialKey_SeparatesAllPathsQualityPlatformLwrpAndHdrpModes()
    {
        var variants = new SceneMaterialVariants();
        var item = new Scene3DRenderItem
        {
            Index = 0,
            MeshIndex = 0,
            MaterialSourceFileName = "sharedassets0.assets",
            MaterialPathId = 500L,
            SourceFileName = "level0"
        };
        var emptyMaps = FrozenDictionary<int, Scene3DLightmapEntry>.Empty;

        var configs = new[]
        {
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(0, RenderPathKind.Forward, 0, BuildTarget.StandaloneWindows64, false, -1, new(0), null, "sig-0"),
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(1, RenderPathKind.Deferred, 0, BuildTarget.StandaloneWindows64, false, -1, new(1), null, "sig-1"),
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(2, RenderPathKind.ForwardPlus, 0, BuildTarget.StandaloneWindows64, false, -1, new(2), null, "sig-2"),
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(3, RenderPathKind.DeferredPlus, 0, BuildTarget.StandaloneWindows64, false, -1, new(3), null, "sig-3"),
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(4, RenderPathKind.Renderer2D, 0, BuildTarget.StandaloneWindows64, false, -1, new(0), null, "sig-4"),
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(0, RenderPathKind.Forward, 1, BuildTarget.StandaloneWindows64, false, -1, new(0), null, "sig-0"),
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(0, RenderPathKind.Forward, 0, BuildTarget.Android, false, -1, new(0), null, "sig-0"),
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(0, RenderPathKind.Forward, 0, BuildTarget.StandaloneWindows64, true, -1, new(0), null, "sig-0"),
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(0, RenderPathKind.Deferred, 0, BuildTarget.StandaloneWindows64, false, 1, null, new(true, true, 4, SupportedLitShaderMode: 1), "sig-hdrp-1"),
            new SceneMaterialVariants.EffectiveVariantPipelineOptions(0, RenderPathKind.Forward, 0, BuildTarget.StandaloneWindows64, false, 0, null, new(true, true, 4, SupportedLitShaderMode: 0), "sig-hdrp-0")
        };

        var keys = new HashSet<int>();
        foreach (var cfg in configs)
        {
            Assert.True(variants.TryGetRealMaterialKey(
                item,
                emptyMaps,
                cfg.RenderingPath == RenderPathKind.Renderer2D,
                fogMode: 0,
                enableShadows: true,
                enableAdditionalLights: true,
                backendKind: ShaderPreviewBackendKind.Direct3D11,
                cfg,
                out int key,
                out _,
                out _,
                out _));
            Assert.True(keys.Add(key));
        }

        Assert.Equal(configs.Length, keys.Count);
    }

    [Fact]
    public void Scene3DMaterialPreparer_ComputePreparedMaterialDigest_ChangesAcrossPrepareOptionDimensions()
    {
        var method = typeof(Scene3DMaterialPreparer).GetMethod("ComputePreparedMaterialDigest", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        var mat = (Material)RuntimeHelpers.GetUninitializedObject(typeof(Material));
        mat.m_SavedProperties = new UnityPropertySheet
        {
            m_TexEnvs = [],
            m_Ints = [],
            m_Floats = [],
            m_Colors = []
        };
        mat.m_ValidKeywords = [];
        mat.m_InvalidKeywords = [];
        mat.disabledShaderPasses = [];
        mat.stringTagMap = [];

        ShaderContentDigest DigestFor(Scene3DShaderPrepareOptions opts) =>
            Assert.IsType<ShaderContentDigest>(method!.Invoke(null, ["shader.assets", 42L, ShaderPreviewBackendKind.Direct3D11, new[] { 2022, 3, 20 }, mat, null, opts]));

        var baseline = new Scene3DShaderPrepareOptions
        {
            ScenePipeline = RenderPipelineKind.Urp,
            RendererIndex = 0,
            RenderingPath = RenderPathKind.Forward,
            QualityLevel = 0,
            Platform = BuildTarget.StandaloneWindows64,
            IsLwrp = false,
            SupportedLitShaderMode = -1,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0)
        };

        var dBase = DigestFor(baseline);
        Assert.Equal(dBase, DigestFor(baseline with { }));
        Assert.NotEqual(dBase, DigestFor(baseline with { RendererIndex = 2 }));
        Assert.NotEqual(dBase, DigestFor(baseline with { RenderingPath = RenderPathKind.DeferredPlus }));
        Assert.NotEqual(dBase, DigestFor(baseline with { QualityLevel = 3 }));
        Assert.NotEqual(dBase, DigestFor(baseline with { Platform = BuildTarget.Android }));
        Assert.NotEqual(dBase, DigestFor(baseline with { IsLwrp = true }));
        Assert.NotEqual(dBase, DigestFor(baseline with { SupportedLitShaderMode = 1 }));
        Assert.NotEqual(dBase, DigestFor(baseline with { UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 3, ReflectionProbeAtlas: true) }));
        Assert.NotEqual(dBase, DigestFor(baseline with { HdrpSettings = new Scene3DHdrpFrameSettings(true, true, 4, SupportedLitShaderMode: 2) }));
    }

    [Fact]
    public void ShaderVariantCacheKey_ComputeDigest_ChangesAcrossPipelinePathQualityRendererPlatformLwrpAndHdrpMode()
    {
        var baseKey = new ShaderVariantCacheKey(
            ShaderContentDigest.ComputeUtf8("shader"),
            ShaderCacheBackendKind.D3D11,
            "1.0",
            "ps_5_0",
            "main",
            ShaderContentDigest.Zero,
            ShaderContentDigest.Zero,
            "URP",
            "ForwardLit",
            0,
            ShaderContentDigest.Zero,
            ShaderCacheCapabilityFingerprint.Empty,
            ShaderCacheHardwareFingerprint.Empty,
            RenderingPath: RenderPathKind.Forward,
            QualityLevel: 0,
            RendererIndex: 0,
            Platform: BuildTarget.StandaloneWindows64,
            IsLwrp: false,
            SupportedLitShaderMode: -1);

        var dBase = baseKey.ComputeDigest();
        Assert.Equal(dBase, (baseKey with { }).ComputeDigest());
        Assert.NotEqual(dBase, (baseKey with { RenderPipeline = "HDRP" }).ComputeDigest());
        Assert.NotEqual(dBase, (baseKey with { RenderingPath = RenderPathKind.DeferredPlus }).ComputeDigest());
        Assert.NotEqual(dBase, (baseKey with { QualityLevel = 2 }).ComputeDigest());
        Assert.NotEqual(dBase, (baseKey with { RendererIndex = 3 }).ComputeDigest());
        Assert.NotEqual(dBase, (baseKey with { Platform = BuildTarget.Android }).ComputeDigest());
        Assert.NotEqual(dBase, (baseKey with { IsLwrp = true }).ComputeDigest());
        Assert.NotEqual(dBase, (baseKey with { SupportedLitShaderMode = 1 }).ComputeDigest());
    }

    [Fact]
    public void UrpPipelineRules_DistinguishesForwardDeferredForwardPlusAndDeferredPlus()
    {
        var forward = new Scene3DUrpRendererSettings(RenderingMode: 0);
        var deferred = new Scene3DUrpRendererSettings(RenderingMode: 1);
        var forwardPlus = new Scene3DUrpRendererSettings(RenderingMode: 2);
        var deferredPlus = new Scene3DUrpRendererSettings(RenderingMode: 3);

        Assert.False(UrpPipelineRules.IsDeferredPath(forward));
        Assert.False(UrpPipelineRules.IsDeferredPlusPath(forward));
        Assert.False(UrpPipelineRules.UsesClusteredLighting(forward));

        Assert.True(UrpPipelineRules.IsDeferredPath(deferred));
        Assert.False(UrpPipelineRules.IsDeferredPlusPath(deferred));
        Assert.False(UrpPipelineRules.UsesClusteredLighting(deferred));

        Assert.False(UrpPipelineRules.IsDeferredPath(forwardPlus));
        Assert.False(UrpPipelineRules.IsDeferredPlusPath(forwardPlus));
        Assert.True(UrpPipelineRules.UsesClusteredLighting(forwardPlus));

        Assert.True(UrpPipelineRules.IsDeferredPath(deferredPlus));
        Assert.True(UrpPipelineRules.IsDeferredPlusPath(deferredPlus));
        Assert.True(UrpPipelineRules.UsesClusteredLighting(deferredPlus));

        var clusteredKeywords = new HashSet<string>(StringComparer.Ordinal) { "_CLUSTER_LIGHT_LOOP" };
        Assert.False(UrpPipelineRules.ShouldPreferForwardPlus(RenderPipelineKind.Urp, clusteredKeywords, new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Urp, UrpSettings = forward }));
        Assert.False(UrpPipelineRules.ShouldPreferForwardPlus(RenderPipelineKind.Urp, clusteredKeywords, new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Urp, UrpSettings = deferred }));
        Assert.True(UrpPipelineRules.ShouldPreferForwardPlus(RenderPipelineKind.Urp, clusteredKeywords, new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Urp, UrpSettings = forwardPlus }));
        Assert.True(UrpPipelineRules.ShouldPreferForwardPlus(RenderPipelineKind.Urp, clusteredKeywords, new Scene3DShaderPrepareOptions { ScenePipeline = RenderPipelineKind.Urp, UrpSettings = deferredPlus }));
    }

    [Fact]
    public void SqliteScene3DLayoutCache_V36FullRoundtrip_PreservesPipelineDescriptorAndRejectsV35()
    {
        Assert.Equal(43, SQLiteProjectIndexCache.Scene3DLayoutCacheFormatVersion);

        using var tempRoot = new TempDir();
        string cacheDir = Path.Combine(tempRoot.Path, "cache");
        string projectDir = Path.Combine(tempRoot.Path, "project");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(projectDir);
        File.WriteAllBytes(Path.Combine(projectDir, "level0"), new byte[64]);

        try
        {
            var scan = ProjectScanner.ScanFolder(projectDir);
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            string signature = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "6000.0.28f1", [], preserveSemanticRelations: false));

            var descriptor = new RenderPipelineDescriptor
            {
                Family = RenderPipelineFamily.Urp,
                DisplayName = "URP",
                Generation = "17",
                RenderingPath = RenderPathKind.DeferredPlus,
                ColorSpace = "Linear",
                Platform = BuildTarget.StandaloneWindows64,
                GraphicsTier = GraphicsTierLevel.Tier3,
                ActiveQualityLevelIndex = 2,
                ActiveQualityLevelName = "Ultra",
                QualityOverrideActive = true,
                PipelineAssetName = "UrpUltraAsset",
                PipelineScriptClassName = "UnityEngine.Rendering.Universal.UniversalRenderPipelineAsset",
                GlobalSettingsName = "UrpGlobals",
                DefaultVolumeProfileName = "DefaultProfile",
                DefaultRendererIndex = 1,
                Renderers =
                [
                    new ResolvedRendererDescriptor(0, "Universal Renderer", "UniversalRendererData", RenderPathKind.Forward, false, false, 0, false, false, false, [], SettingProvenance.SerializedProven),
                    new ResolvedRendererDescriptor(1, "Universal Renderer", "UniversalRendererData", RenderPathKind.DeferredPlus, false, true, 1, true, true, true, ["DecalRendererFeature", "ScreenSpaceAmbientOcclusion"], SettingProvenance.Inferred)
                ],
                QualityLevels =
                [
                    new ResolvedQualityLevelInfo(2, "Ultra", true, "UrpUltraAsset", 8, 2, 3, 4, 120f, 4, 1.5f, 0, SettingProvenance.SerializedProven)
                ],
                GraphicsTiers =
                [
                    new ResolvedGraphicsTierInfo(BuildTarget.StandaloneWindows64, GraphicsTierLevel.Tier3, RenderPathKind.Deferred, true, true, true, true, SettingProvenance.SerializedProven)
                ],
                RecoveredCustomFeatures = ["CustomPass"],
                Conflicts =
                [
                    new ResolvedPipelineConflict("CompetingPipelineAsset", "Ignored competing HDRP asset.", "QualitySettings[2]", "StaleHdrp")
                ],
                Diagnostics = ["Resolved active quality override."],
                SignatureFiles = ["globalgamemanagers", "globalgamemanagers.assets"]
            };

            var overlayRef = new Scene3DAssetRef("level0", 402L, "level0#402");
            var cam = new Scene3DCameraInfo(
                new Scene3DAssetRef("level0", 401L, "level0#401"),
                "MainCam",
                new NVector3(1f, 2f, 3f),
                NVector3.UnitZ,
                NVector3.UnitY,
                0.2f,
                500f,
                55f,
                null,
                0x3Fu,
                IsActive: true,
                IsMain: true,
                IsOverlay: false,
                Lens: new Scene3DPhysicalLens(35f, new NVector2(36f, 24f), new NVector2(0.1f, 0.2f), 2),
                Grading: new Scene3DCameraGrading(0x05u, new NVector3(1f, 0f, 2f)))
            {
                Renderer = "Universal Renderer",
                RendererIndex = 1,
                RenderingPath = RenderPathKind.DeferredPlus,
                RawUnityRenderingPath = 3,
                RenderPostProcessing = false,
                RenderShadows = true,
                AntialiasingMode = 2,
                AntialiasingQuality = 2,
                AllowHdr = true,
                AllowMsaa = false,
                ClearFlags = 2u,
                BackgroundColor = new NVector4(0.1f, 0.2f, 0.3f, 1f),
                ViewportRect = new NVector4(0f, 0f, 0.5f, 1f),
                CameraDepth = 3.5f,
                TargetDisplay = 1,
                OverlayStackCameras = [overlayRef],
                SettingsProvenance = SettingProvenance.SerializedProven,
                Hdrp = new Scene3DHdrpCameraData(
                    Scene3DHdrpClearColorMode.Color,
                    new NVector4(0.5f, 0.6f, 0.7f, 1f),
                    0x03u,
                    new NVector3(2f, 3f, 4f),
                    0x0Fu,
                    8,
                    SupportedLitShaderMode: 2,
                    Provenance: SettingProvenance.SerializedProven,
                    CameraLitShaderMode: 1,
                    CustomRenderingSettings: true)
            };

            var snapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "PipelineRoundtripScene",
                BoundsMin = new NVector3(-1f, -1f, -1f),
                BoundsMax = new NVector3(1f, 1f, 1f),
                FocusBoundsMin = new NVector3(-1f, -1f, -1f),
                FocusBoundsMax = new NVector3(1f, 1f, 1f),
                Environment = new Scene3DEnvironmentInfo
                {
                    HasRenderSettings = true,
                    ActiveRenderPipeline = "URP",
                    DefaultRenderer = "Universal Renderer",
                    Cameras = [cam],
                    UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 3, DecalTechnique: 1, DBufferSurfaceData: 2, DecalLayers: true, DecalNormalBlend: 2, DecalMaxDrawDistance: 400f, SsaoEnabled: true, SsaoIntensity: 0.75f, SsaoRadius: 0.4f, SsaoDirectLightingStrength: 0.3f, ReflectionProbeBlending: true, ReflectionProbeBoxProjection: true, ReflectionProbeAtlas: true, Provenance: SettingProvenance.Inferred),
                    UrpRenderersByIndex = new Dictionary<int, Scene3DUrpRendererSettings>
                    {
                        [0] = new(RenderingMode: 0, Provenance: SettingProvenance.SerializedProven),
                        [1] = new(RenderingMode: 3, DecalTechnique: 1, SsaoEnabled: true, ReflectionProbeAtlas: true, Provenance: SettingProvenance.Inferred)
                    },
                    RendererNamesByIndex = new Dictionary<int, string>
                    {
                        [0] = "Forward",
                        [1] = "DeferredPlus"
                    },
                    HdrpSettings = new Scene3DHdrpFrameSettings(true, true, 4, SupportedLitShaderMode: 2, Provenance: SettingProvenance.SerializedProven),
                    PipelineDescriptor = descriptor,
                    EnvironmentProvenance = SettingProvenance.SerializedProven
                }
            };

            const string sceneKey = "file:level0";
            Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, sceneKey, snapshot));
            Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, sceneKey, out var loaded));
            Assert.NotNull(loaded);
            Assert.NotNull(loaded!.Environment);

            var env = loaded.Environment!;
            Assert.Equal(SettingProvenance.SerializedProven, env.EnvironmentProvenance);
            Assert.Equal(SettingProvenance.SerializedProven, env.HdrpSettings!.Value.Provenance);
            Assert.Equal(SettingProvenance.Inferred, env.UrpSettings!.Value.Provenance);
            Assert.Equal(2, env.UrpRenderersByIndex!.Count);
            Assert.Equal(RenderPathKind.DeferredPlus, env.UrpRenderersByIndex[1].ResolvedRenderPath);
            Assert.Equal(SettingProvenance.Inferred, env.UrpRenderersByIndex[1].Provenance);
            Assert.Equal("DeferredPlus", env.RendererNamesByIndex![1]);

            var loadedDesc = env.PipelineDescriptor!;
            Assert.Equal(descriptor.Family, loadedDesc.Family);
            Assert.Equal(descriptor.Generation, loadedDesc.Generation);
            Assert.Equal(descriptor.RenderingPath, loadedDesc.RenderingPath);
            Assert.Equal(descriptor.ActiveQualityLevelIndex, loadedDesc.ActiveQualityLevelIndex);
            Assert.Equal(descriptor.ActiveQualityLevelName, loadedDesc.ActiveQualityLevelName);
            Assert.True(loadedDesc.QualityOverrideActive);
            Assert.Equal(descriptor.PipelineAssetName, loadedDesc.PipelineAssetName);
            Assert.Equal(descriptor.GlobalSettingsName, loadedDesc.GlobalSettingsName);
            Assert.Equal(descriptor.DefaultVolumeProfileName, loadedDesc.DefaultVolumeProfileName);
            Assert.Equal(2, loadedDesc.Renderers.Count);
            Assert.Equal(SettingProvenance.Inferred, loadedDesc.Renderers[1].Provenance);
            Assert.Equal(["DecalRendererFeature", "ScreenSpaceAmbientOcclusion"], loadedDesc.Renderers[1].FeatureClassNames);
            Assert.Single(loadedDesc.QualityLevels);
            Assert.Single(loadedDesc.GraphicsTiers);
            Assert.Equal(["CustomPass"], loadedDesc.RecoveredCustomFeatures);
            Assert.Single(loadedDesc.Conflicts);
            Assert.Equal(descriptor.Diagnostics, loadedDesc.Diagnostics);
            Assert.Equal(descriptor.SignatureFiles, loadedDesc.SignatureFiles);

            var loadedCam = Assert.Single(env.Cameras);
            Assert.Equal(1, loadedCam.RendererIndex);
            Assert.Equal(RenderPathKind.DeferredPlus, loadedCam.RenderingPath);
            Assert.Equal(3, loadedCam.RawUnityRenderingPath);
            Assert.False(loadedCam.RenderPostProcessing);
            Assert.True(loadedCam.RenderShadows);
            Assert.Equal(2, loadedCam.AntialiasingMode);
            Assert.Equal(2, loadedCam.AntialiasingQuality);
            Assert.True(loadedCam.AllowHdr);
            Assert.False(loadedCam.AllowMsaa);
            Assert.Equal(2u, loadedCam.ClearFlags);
            Assert.Equal(3.5f, loadedCam.CameraDepth);
            Assert.Equal(1, loadedCam.TargetDisplay);
            Assert.Equal(overlayRef, Assert.Single(loadedCam.OverlayStackCameras!));
            Assert.Equal(SettingProvenance.SerializedProven, loadedCam.SettingsProvenance);
            Assert.Equal(1, loadedCam.Hdrp!.Value.CameraLitShaderMode);
            Assert.True(loadedCam.Hdrp.Value.CustomRenderingSettings);
            Assert.Equal(SettingProvenance.SerializedProven, loadedCam.Hdrp.Value.Provenance);

            using (var readConn = cache.CreateReadConnection(projectDir))
            {
                var rwCsb = new SqliteConnectionStringBuilder(readConn.ConnectionString) { Mode = SqliteOpenMode.ReadWrite };
                using var writeConn = new SqliteConnection(rwCsb.ToString());
                writeConn.Open();
                using var cmd = writeConn.CreateCommand();
                cmd.CommandText = "UPDATE Scene3DLayoutCache SET FormatVersion = 35 WHERE SceneKey = @sceneKey;";
                cmd.Parameters.AddWithValue("@sceneKey", sceneKey);
                Assert.Equal(1, cmd.ExecuteNonQuery());
            }

            Assert.False(cache.TryLoadCachedScene3DLayout(projectDir, signature, sceneKey, out var stale));
            Assert.Null(stale);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }

    [Fact]
    public void SceneCameraReader_BuiltInTierPlatformMapping_MatchesBuildTargetGroupNotRawBuildTargetInt()
    {
        using var dir = new TempDir();
        byte[] psBytes = BuildDefaultPlayerSettingsBytes(colorSpace: 1);
        // StandaloneWindows64 has BuildTarget = 19, which equals BuildTargetGroup.PS4 (19), while BuildTargetGroup.Standalone is 1.
        // Android has BuildTarget = 13, which equals BuildTargetGroup.WebGL (13), while BuildTargetGroup.Android is 7.
        byte[] gsBytes = BuildBytes(w =>
        {
            w.Write(0); WritePPtr(w, 0, 0L);
            w.Write(0); WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            w.Write(2);
            // BuildTargetGroup.PS4 = 19 -> VertexLit (0)
            w.Write(19); w.Write(2); w.Write(0); WriteAlignedBool(w, false); WriteAlignedBool(w, false); WriteAlignedBool(w, false); WriteAlignedBool(w, false);
            // BuildTargetGroup.Standalone = 1 -> Deferred (3)
            w.Write(1); w.Write(2); w.Write(3); WriteAlignedBool(w, true); WriteAlignedBool(w, true); WriteAlignedBool(w, true); WriteAlignedBool(w, true);
        });

        File.WriteAllBytes(Path.Combine(dir.Path, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree())
            ],
            [(1L, 0, psBytes), (2L, 1, gsBytes)],
            [],
            []));

        File.WriteAllBytes(Path.Combine(dir.Path, "level0"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.GameObject, -1, null, null, null),
                new TypeSpec(ClassIDType.Transform, -1, null, null, null),
                new TypeSpec(ClassIDType.Camera, -1, null, null, null)
            ],
            [
                (1000L, 0, EncodeGameObject("MainCam", 0, 5, true, [1001L, 1002L])),
                (1001L, 1, EncodeTransform(1000L)),
                (1002L, 2, EncodeCamera2022(1000L, renderingPath: -1))
            ],
            [],
            []));

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "level0"));
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));
        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);

        Assert.Null(data.ShaderError);
        Assert.NotNull(data.PipelineDescriptor);
        Assert.Equal(RenderPipelineFamily.BuiltIn, data.PipelineDescriptor!.Family);
        Assert.Equal(RenderPathKind.Deferred, data.PipelineDescriptor.RenderingPath);
        Assert.Equal(RenderPathKind.Deferred, Assert.Single(data.Cameras).RenderingPath);
    }

    [Fact]
    public void ReadActivePipelineAndSceneCameraReader_RespectPerPlatformDefaultQualityOverride()
    {
        using var dir = new TempDir();
        byte[] psBytes = BuildDefaultPlayerSettingsBytes(colorSpace: 1);
        byte[] gsBytes = BuildSimpleGraphicsSettingsBytes(pipelineFileId: 1, pipelinePathId: 100L);
        // m_CurrentQuality = 0 (LowDefault -> null -> GraphicsSettings URP), while StandaloneWindows64 maps to index 1 (PlatformCustom -> CustomSRP).
        byte[] qsBytes = BuildQualitySettingsBytes(
            currentQuality: 0,
            [
                new QualitySpec("LowDefault", 0, 0L),
                new QualitySpec("WinCustom", 1, 200L)
            ],
            [("Standalone", 1)]);

        File.WriteAllBytes(Path.Combine(dir.Path, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree()),
                new TypeSpec(ClassIDType.QualitySettings, -1, null, null, BuildQualitySettingsTypeTree())
            ],
            [(1L, 0, psBytes), (2L, 1, gsBytes), (3L, 2, qsBytes)],
            [],
            ["globalgamemanagers.assets"]));

        byte[] urpAsset = BuildUrpAssetBytes(10L, "DefaultUrp", 11, [300L], 0, true, 1, 0L, true, true, true);
        byte[] urpRenderer = BuildUrpRendererBytes(11L, "ForwardRenderer", 0, false, false, []);
        var customTree = BuildTypeTree("MonoBehaviour",
        [
            ..NodePPtr("m_GameObject", 1),
            Node("UInt8", "m_Enabled", 1, true),
            ..NodePPtr("m_Script", 1),
            ..NodeString("m_Name", 1),
            Node("int", "m_DefaultRenderingPath", 1, false),
            ..NodeString("m_CustomFeatureName", 1)
        ]);
        byte[] customAsset = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 12L, "WinCustomPipeline");
            w.Write(3);
            WriteAlignedString(w, "ClusteredForwardPass");
        });

        File.WriteAllBytes(Path.Combine(dir.Path, "globalgamemanagers.assets"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildUrpAssetTypeTree(includeProbeAtlas: true)),
                new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(11), null, BuildUrpRendererTypeTree()),
                new TypeSpec(ClassIDType.MonoBehaviour, 2, MakeScriptId(12), null, customTree)
            ],
            [
                (10L, 0, EncodeMonoScript("UniversalRenderPipelineAsset", "UniversalRenderPipelineAsset", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (11L, 0, EncodeMonoScript("UniversalRendererData", "UniversalRendererData", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (12L, 0, EncodeMonoScript("AcmeCustomRenderPipelineAsset", "AcmeCustomRenderPipelineAsset", "Acme.Rendering", "Acme.Rendering.dll")),
                (100L, 1, urpAsset),
                (300L, 2, urpRenderer),
                (200L, 3, customAsset)
            ],
            [(0, 10L), (0, 11L), (0, 12L)],
            []));

        File.WriteAllBytes(Path.Combine(dir.Path, "level0"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.GameObject, -1, null, null, null),
                new TypeSpec(ClassIDType.Transform, -1, null, null, null),
                new TypeSpec(ClassIDType.Camera, -1, null, null, null)
            ],
            [
                (1000L, 0, EncodeGameObject("MainCam", 0, 5, true, [1001L, 1002L])),
                (1001L, 1, EncodeTransform(1000L)),
                (1002L, 2, EncodeCamera2022(1000L, -1))
            ],
            [],
            []));

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
        var ggm = manager.assetsFileList.Single(f => string.Equals(f.fileName, "globalgamemanagers", StringComparison.OrdinalIgnoreCase));
        var activePtr = PlayerRenderPipelineSettings.ReadActivePipeline(ggm, manager.TypeTreeStore);
        Assert.NotNull(activePtr);
        Assert.Equal(200L, activePtr!.m_PathID);

        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));
        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.NotNull(data.PipelineDescriptor);
        Assert.Equal(RenderPipelineFamily.CustomSrp, data.PipelineDescriptor!.Family);
        Assert.True(data.PipelineDescriptor.QualityOverrideActive);
        Assert.Equal(1, data.PipelineDescriptor.ActiveQualityLevelIndex);
        Assert.Equal("WinCustom", data.PipelineDescriptor.ActiveQualityLevelName);
        Assert.Equal(RenderPathKind.Deferred, data.PipelineDescriptor.RenderingPath);
        Assert.Contains("ClusteredForwardPass", data.PipelineDescriptor.RecoveredCustomFeatures);
    }

    [Fact]
    public void StrippedUrp70CameraBody_DoesNotMisinterpretVolumeTriggerAsOverlayStackCamera()
    {
        using var dir = new TempDir();
        WriteMultiRendererUrpPlayer(dir.Path, defaultRendererIndex: 0);

        // URP 7.0-7.1 pre-camera-stacking stripped body:
        // renderShadows(1), depthOpt(0), opaqueOpt(0), rendererIndex(0), volumeLayerMask(1), volumeTrigger(0, 2001L), renderPostProcessing(1), aa(2), aaQuality(2)
        byte[] urp70CamData = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 1000L, 1, 10L, "Urp70CamData");
            w.Write(1);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(1u);
            WritePPtr(w, 0, 2001L);
            w.Write(1);
            w.Write(2);
            w.Write(2);
        });

        File.WriteAllBytes(Path.Combine(dir.Path, "level0"), BuildStrippedSerializedFileWithTypes(
            "2019.3.15f1",
            BuildTarget.StandaloneWindows64,
            [
                (ClassIDType.MonoScript, new string('0', 32), null, -1),
                (ClassIDType.GameObject, new string('1', 32), null, -1),
                (ClassIDType.Transform, new string('2', 32), null, -1),
                (ClassIDType.Camera, new string('3', 32), null, -1),
                (ClassIDType.MonoBehaviour, new string('7', 32), UniversalCameraDataScriptHash, 0)
            ],
            [
                (10L, 0, EncodeMonoScript("UniversalAdditionalCameraData", "UniversalAdditionalCameraData", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (1000L, 1, EncodeGameObject("MainCam", 0, 5, true, [1001L, 1002L, 1003L])),
                (1001L, 2, EncodeTransform(1000L)),
                (1002L, 3, EncodeCamera2022(1000L, -1)),
                (1003L, 4, urp70CamData),
                (2000L, 1, EncodeGameObject("TriggerObj", 0, 0, true, [2001L])),
                (2001L, 2, EncodeTransform(2000L))
            ],
            [(0, 10L)],
            []));

        using var manager = new AssetsManager();
        manager.LoadFiles(Path.Combine(dir.Path, "globalgamemanagers"), Path.Combine(dir.Path, "globalgamemanagers.assets"), Path.Combine(dir.Path, "level0"));
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));
        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);

        Assert.Null(data.ShaderError);
        var cam = Assert.Single(data.Cameras);
        Assert.Null(cam.OverlayStackCameras);
        Assert.Equal(2, cam.AntialiasingMode);
        Assert.Equal(2, cam.AntialiasingQuality);
    }

    [Fact]
    public void HdrpPerCameraCustomLitShaderMode_PropagatesToPrepareAndVariantOptions()
    {
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(
                LightLayers: true,
                Decals: false,
                DecalBufferCount: 0,
                SupportedLitShaderMode: 2,
                Provenance: SettingProvenance.SerializedProven),
            PipelineDescriptor = new RenderPipelineDescriptor
            {
                Family = RenderPipelineFamily.Hdrp,
                RenderingPath = RenderPathKind.Both
            }
        };

        var forwardCam = new Scene3DCameraInfo(
            new("level0", 1), "HdrpForwardCam", NVector3.Zero, NVector3.UnitZ, NVector3.UnitY,
            0.1f, 1000f, 60f, null, uint.MaxValue, true, true, false, null, null)
        {
            RenderingPath = RenderPathKind.Forward,
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Sky,
                NVector4.Zero,
                1u,
                null,
                uint.MaxValue,
                SupportedLitShaderMode: 2,
                Provenance: SettingProvenance.SerializedProven,
                CameraLitShaderMode: 0,
                CustomRenderingSettings: true)
        };
        var deferredCam = forwardCam with
        {
            Name = "HdrpDeferredCam",
            RenderingPath = RenderPathKind.Deferred,
            Hdrp = forwardCam.Hdrp!.Value with { CameraLitShaderMode = 1 }
        };

        var prepFwd = Scene3DShaderPrepareOptions.ForEnvironment(Scene3DShaderPrepareOptions.Default, env, forwardCam)!;
        var prepDef = Scene3DShaderPrepareOptions.ForEnvironment(Scene3DShaderPrepareOptions.Default, env, deferredCam)!;
        Assert.Equal(0, prepFwd.SupportedLitShaderMode);
        Assert.Equal(0, prepFwd.HdrpSettings!.Value.SupportedLitShaderMode);
        Assert.Equal(1, prepDef.SupportedLitShaderMode);
        Assert.Equal(1, prepDef.HdrpSettings!.Value.SupportedLitShaderMode);

        var snapshot = new Scene3DPreviewSnapshot { Environment = env };
        var varFwd = SceneMaterialVariants.ResolveEffectivePipelineOptions(snapshot, forwardCam);
        var varDef = SceneMaterialVariants.ResolveEffectivePipelineOptions(snapshot, deferredCam);
        Assert.Equal(0, varFwd.SupportedLitShaderMode);
        Assert.Equal(1, varDef.SupportedLitShaderMode);
        Assert.NotEqual(varFwd.EffectivePipelineSignature, varDef.EffectivePipelineSignature);

        var nonCustomCam = forwardCam with
        {
            Name = "HdrpDefaultCam",
            Hdrp = forwardCam.Hdrp!.Value with { CustomRenderingSettings = false, CameraLitShaderMode = 0 }
        };
        var prepNonCustom = Scene3DShaderPrepareOptions.ForEnvironment(Scene3DShaderPrepareOptions.Default, env, nonCustomCam)!;
        var varNonCustom = SceneMaterialVariants.ResolveEffectivePipelineOptions(snapshot, nonCustomCam);
        Assert.Equal(2, prepNonCustom.SupportedLitShaderMode);
        Assert.Equal(2, prepNonCustom.HdrpSettings!.Value.SupportedLitShaderMode);
        Assert.Equal(2, varNonCustom.SupportedLitShaderMode);
    }

    [Fact]
    public void ComputeResolutionSignature_InvalidatesAcrossGlobalSettingsVolumeProfileQualityAndTierMetadata()
    {
        var baseDesc = new RenderPipelineDescriptor
        {
            Family = RenderPipelineFamily.Urp,
            Generation = "14",
            RenderingPath = RenderPathKind.Forward,
            Platform = BuildTarget.StandaloneWindows64,
            ActiveQualityLevelIndex = 0,
            ActiveQualityLevelName = "Low",
            GlobalSettingsName = "UrpGlobalsA",
            DefaultVolumeProfileName = "ProfileA",
            RecoveredCustomFeatures = ["FeatA"],
            QualityLevels = [new ResolvedQualityLevelInfo(0, "Low", false, null, 2, 1, 1, 1, 40f, 0, 1f, 0, SettingProvenance.SerializedProven)],
            GraphicsTiers = [new ResolvedGraphicsTierInfo(BuildTarget.StandaloneWindows64, GraphicsTierLevel.Tier3, RenderPathKind.Forward, true, true, true, true, SettingProvenance.SerializedProven)]
        };

        string sigBase = baseDesc.ComputeResolutionSignature();
        Assert.NotEqual(sigBase, (baseDesc with { GlobalSettingsName = "UrpGlobalsB" }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { DefaultVolumeProfileName = "ProfileB" }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { ActiveQualityLevelName = "Medium" }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with { RecoveredCustomFeatures = ["FeatB"] }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with
        {
            QualityLevels = [new ResolvedQualityLevelInfo(0, "Low", false, null, 4, 2, 2, 4, 150f, 4, 2f, 0, SettingProvenance.SerializedProven)]
        }).ComputeResolutionSignature());
        Assert.NotEqual(sigBase, (baseDesc with
        {
            GraphicsTiers = [new ResolvedGraphicsTierInfo(BuildTarget.StandaloneWindows64, GraphicsTierLevel.Tier3, RenderPathKind.Deferred, true, true, true, true, SettingProvenance.SerializedProven)]
        }).ComputeResolutionSignature());
    }

    [Fact]
    public void SceneCameraReader_AuthoritativeConflictCheck_DoesNotScanUnrelatedLoadedFilesInAssetsManager()
    {
        using var dir = new TempDir();
        WriteMultiRendererUrpScenePlayer(dir.Path);

        // Unrelated loaded assets file containing a stray HDRP asset; must not be scanned when GraphicsSettings already resolved the active pipeline.
        byte[] strayHdrp = BuildHdrpAssetBytes(10L, "StrayUnrelatedHdrp", 1, 0L);
        string unrelatedPath = Path.Combine(dir.Path, "unrelated_bundle.assets");
        File.WriteAllBytes(unrelatedPath, BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildHdrpAssetTypeTree())
            ],
            [
                (10L, 0, EncodeMonoScript("HDRenderPipelineAsset", "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll")),
                (100L, 1, strayHdrp)
            ],
            [(0, 10L)],
            []));

        using var manager = new AssetsManager();
        manager.LoadFiles(
            Path.Combine(dir.Path, "globalgamemanagers"),
            Path.Combine(dir.Path, "globalgamemanagers.assets"),
            Path.Combine(dir.Path, "level0"),
            unrelatedPath);
        var level0 = manager.assetsFileList.Single(f => string.Equals(f.fileName, "level0", StringComparison.OrdinalIgnoreCase));
        var data = SceneCameraReader.Read([level0], name => Path.Combine(dir.Path, name), manager.TypeTreeStore, [], CancellationToken.None);

        Assert.Null(data.ShaderError);
        Assert.NotNull(data.PipelineDescriptor);
        Assert.Equal(RenderPipelineFamily.Urp, data.PipelineDescriptor!.Family);
        Assert.DoesNotContain(data.PipelineDescriptor.Conflicts, c => c.IgnoredSource != null && c.IgnoredSource.Contains("StrayUnrelatedHdrp", StringComparison.Ordinal));
    }

    private sealed record QualitySpec(
        string Name,
        int PipelineFileId,
        long PipelinePathId,
        int PixelLightCount = 4,
        int Shadows = 2,
        int ShadowResolution = 2,
        int ShadowCascades = 2,
        float ShadowDistance = 50f,
        int AntiAliasing = 0,
        float LodBias = 1f,
        int MaxLod = 0);

    private sealed class TempDir : IDisposable
    {
        public string Path { get; }

        public TempDir()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"AssetStudio_rp_{Guid.NewGuid():N}");
            Directory.CreateDirectory(Path);
        }

        public void Dispose()
        {
            try
            {
                if (Directory.Exists(Path))
                {
                    Directory.Delete(Path, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    private sealed class MutablePipelineRenderingHost(AssetsManager assetsManager) : ISceneRenderingHost
    {
        public bool IsClosingOrClosed => false;
        public bool IsWindowMinimized => false;
        public bool IsRenderingPaused => false;
        public bool IsViewportAvailable => true;
        public bool IsSceneModeActive => true;
        public bool IsShaderViewEnabled => true;
        public bool IsShaderViewAvailable => true;
        public bool IsMeshDebugModeActive => false;
        public bool ShowInactiveObjects => false;
        public bool Uses2DRenderer { get; set; }
        public Scene3DCameraInfo? ActiveCameraInfo { get; set; }
        public string EffectivePipelineSignature { get; set; } = string.Empty;
        public bool EnableShadows => true;
        public bool EnableSkybox => true;
        public bool EnableSceneFog => false;
        public bool IsWalkModeActive => false;
        public bool IsAssetStreamingActive => false;
        public bool IsMeshStreamingActive => false;
        public bool NativeScenePresentationActive { get; set; }
        public bool IsGpuPreviewHostVisible { get; set; }
        public Scene3DPreviewSnapshot? CurrentSnapshot { get; set; }
        public AssetsManager AssetsManager { get; } = assetsManager;
        public OpenGlOffscreenContext.Viewport? SharedOpenGlViewport => null;
        public bool SupportsZeroCopyD3D11Interop => false;
        public long? PreferredD3D11AdapterLuid => null;

        public Scene3DDisplayMode GetActiveDisplayMode() => Scene3DDisplayMode.LitPbr;
        public bool IsCompositeAllowed(Scene3DDisplayMode mode) => true;
        public long GetDirtyVersion() => 0L;
        public (int Width, int Height) GetPendingTargetPixelSize() => (640, 360);
        public Scene3DShaderViewRequest? CaptureViewRequest() => null;
        public bool ShouldRetainCpuOccluderMeshes() => false;
        public bool IsRequestedVulkanSize(VulkanZeroCopyFramePacket packet) => false;
        public bool IsProjectScanComplete() => true;
        public string? ResolveDiskPath(string serializedFileName) => null;
        public void PostToUi(Action action, Scene3DUiDispatchPriority priority = Scene3DUiDispatchPriority.Normal) => action();
        public void StartFrameLoop() { }
        public void EnsureFrameLoopRunning() { }
        public void StopFrameLoop() { }
        public void SetShaderFrame(Scene3DShaderFrame? frame, NMatrix4x4? renderedViewProj = null) { }
        public void SetOverlayHostVisible(bool visible) { }
        public void SyncOverlayHostVisibility(bool allowOverlay, bool invalidate = true) { }
        public void ClearVulkanZeroCopyCallbacks() { }
        public void SetGpuHiZActive(bool active) { }
        public void NotifyShaderOptionsChanged() { }
        public void RequestDeferredGlFallbackSyncIfNeeded() { }
        public void SuspendForHiddenTab() { }
        public void ResumeAfterHiddenTab() { }
        public void SetSceneShaderOccluders(Scene3DPreviewSnapshot snapshot, (int MeshIndex, Scene3DOccluderMesh Occluder)[] occluders) { }
        public void SetShaderViewStatusText(string text) { }
        public bool CanPreInitializeGpuSurface(ShaderPreviewBackendKind backend) => false;
        public bool IsGpuSurfaceReadyForBackend(ShaderPreviewBackendKind backend) => false;
        public long? GetGpuSurfaceAdapterLuid(ShaderPreviewBackendKind backend) => null;
        public Task<bool> TryPrepareGpuSurfaceAsync(ShaderPreviewBackendKind backend) => Task.FromResult(false);
        public void InvalidatePendingSurfacePresents() { }
        public Task ResetGpuSurfaceImportsAsync() => Task.CompletedTask;
        public Task ResetGpuSurfaceAsync() => Task.CompletedTask;
        public Task PresentD3D11FrameAsync(Scene3DShaderFrame frame, long? rendererAdapterLuid, int generation, long presentSeq) => Task.CompletedTask;
        public Task PresentVulkanFrameAsync(VulkanZeroCopyFramePacket packet, Scene3DShaderViewWorker worker, int generation, long presentSeq) => Task.CompletedTask;
        public void StreamTexturesForFallbackEdits(
            Scene3DPreviewSnapshot snapshot,
            Func<bool> shouldCancel,
            Func<int, bool> textureIndexFilter,
            Action<IReadOnlyList<(int TextureIndex, byte[] Rgba, int Width, int Height, bool PreserveAlpha)>> onTextureBatch,
            Action<IReadOnlyList<(int TextureIndex, ShaderPreviewTexture Texture)>> onHighPrecisionTextureBatch,
            CancellationToken cancellationToken) { }
    }

    private static void WriteBuiltInGraphicsPlayer(
        string dataDir,
        string unityVersion,
        BuildTarget platform,
        (int BuildTargetGroup, int Tier, int RenderingPath, bool UseHdr, bool Cascaded, bool ProbeBlend, bool ProbeBox)[] tierEntries,
        int deferredMode,
        long deferredShaderPathId)
    {
        var psTree = BuildPlayerSettingsTypeTree();
        var gsTree = BuildGraphicsSettingsTypeTree();

        byte[] psBytes = BuildBytes(w =>
        {
            WriteAlignedString(w, "Org");
            WriteAlignedString(w, "App");
            w.Write(1);
            w.Write(1920);
            w.Write(1080);
            WriteAlignedBool(w, false);
            WriteAlignedBool(w, false);
        });

        byte[] gsBytes = BuildBytes(w =>
        {
            w.Write(deferredMode);
            WritePPtr(w, 0, deferredShaderPathId);
            w.Write(0);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            w.Write(tierEntries.Length);
            foreach (var t in tierEntries)
            {
                w.Write(t.BuildTargetGroup);
                w.Write(t.Tier);
                w.Write(t.RenderingPath);
                WriteAlignedBool(w, t.UseHdr);
                WriteAlignedBool(w, t.Cascaded);
                WriteAlignedBool(w, t.ProbeBlend);
                WriteAlignedBool(w, t.ProbeBox);
            }
        });

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            unityVersion,
            platform,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, psTree),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, gsTree)
            ],
            [(1L, 0, psBytes), (2L, 1, gsBytes)],
            [],
            []));
    }

    private static void WriteQualityOnlyBuiltInPlayer(
        string dataDir,
        string unityVersion,
        int currentQuality,
        QualitySpec[] levels,
        (string Key, int Value)[] perPlatformDefaults)
    {
        var psTree = BuildPlayerSettingsTypeTree();
        var gsTree = BuildGraphicsSettingsTypeTree();
        var qsTree = BuildQualitySettingsTypeTree();

        byte[] psBytes = BuildBytes(w =>
        {
            WriteAlignedString(w, "Org");
            WriteAlignedString(w, "App");
            w.Write(1);
            w.Write(1920);
            w.Write(1080);
            WriteAlignedBool(w, false);
            WriteAlignedBool(w, false);
        });

        byte[] gsBytes = BuildBytes(w =>
        {
            w.Write(0); WritePPtr(w, 0, 0L);
            w.Write(0); WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            w.Write(0);
        });

        byte[] qsBytes = BuildQualitySettingsBytes(currentQuality, levels, perPlatformDefaults);

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            unityVersion,
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, psTree),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, gsTree),
                new TypeSpec(ClassIDType.QualitySettings, -1, null, null, qsTree)
            ],
            [(1L, 0, psBytes), (2L, 1, gsBytes), (3L, 2, qsBytes)],
            [],
            []));
    }

    private static void WriteUrpAndHdrpQualityOverridePlayer(string dataDir)
    {
        byte[] psBytes = BuildDefaultPlayerSettingsBytes(colorSpace: 1);
        byte[] gsBytes = BuildSimpleGraphicsSettingsBytes(pipelineFileId: 1, pipelinePathId: 100L);
        byte[] qsBytes = BuildQualitySettingsBytes(
            currentQuality: 0,
            [
                new QualitySpec("LowDefault", 0, 0L),
                new QualitySpec("HighHdrp", 1, 200L)
            ],
            []);

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree()),
                new TypeSpec(ClassIDType.QualitySettings, -1, null, null, BuildQualitySettingsTypeTree())
            ],
            [(1L, 0, psBytes), (2L, 1, gsBytes), (3L, 2, qsBytes)],
            [],
            ["globalgamemanagers.assets"]));

        byte[] urpAsset = BuildUrpAssetBytes(10L, "DefaultUrp", 11, [], 0, true, 1, 0L, true, true, true);
        byte[] hdrpAsset = BuildHdrpAssetBytes(11L, "OverrideHdrp", 2, 0L);

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(1), null, BuildUrpAssetTypeTree(includeProbeAtlas: true)),
                new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(2), null, BuildHdrpAssetTypeTree())
            ],
            [
                (10L, 0, EncodeMonoScript("UniversalRenderPipelineAsset", "UniversalRenderPipelineAsset", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (11L, 0, EncodeMonoScript("HDRenderPipelineAsset", "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll")),
                (100L, 1, urpAsset),
                (200L, 2, hdrpAsset)
            ],
            [(0, 10L), (0, 11L)],
            []));
    }

    private static void WriteLwrpPlayer(string dataDir, bool stripped)
    {
        byte[] psBytes = BuildDefaultPlayerSettingsBytes(colorSpace: 1);
        byte[] gsBytes = BuildSimpleGraphicsSettingsBytes(pipelineFileId: 1, pipelinePathId: 100L);

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            "2018.4.36f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree())
            ],
            [(1L, 0, psBytes), (2L, 1, gsBytes)],
            [],
            ["globalgamemanagers.assets"]));

        var scriptLwrp = EncodeMonoScript("LightweightRenderPipelineAsset", "LightweightRenderPipelineAsset", "UnityEngine.Rendering.LWRP", "Unity.RenderPipelines.Lightweight.Runtime.dll");
        var scriptRenderer = EncodeMonoScript("ForwardRendererData", "ForwardRendererData", "UnityEngine.Rendering.LWRP", "Unity.RenderPipelines.Lightweight.Runtime.dll");

        if (stripped)
        {
            byte[] lwrpBody = BuildBytes(w =>
            {
                WriteMonoBehaviourHeader(w, 0L, 1, 10L, "StrippedLwrp");
                w.Write(4);
                WriteAlignedBool(w, true);
                WriteAlignedBool(w, false);
                w.Write(0);
                WriteAlignedBool(w, false);
                WriteAlignedBool(w, true);
                w.Write(1.0f);
                w.Write(4);
            });

            File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildStrippedSerializedFile(
                "2018.4.36f1",
                BuildTarget.StandaloneWindows64,
                [
                    (ClassIDType.MonoScript, new string('0', 32), -1),
                    (ClassIDType.MonoBehaviour, LwrpPipelineAssetTypeHash, 0)
                ],
                [(10L, 0, scriptLwrp), (100L, 1, lwrpBody)],
                []));
        }
        else
        {
            byte[] lwrpAsset = BuildBytes(w =>
            {
                WriteMonoBehaviourHeader(w, 0L, 1, 10L, "TypedLwrp");
                w.Write(4);
                w.Write(1);
                WritePPtr(w, 0, 101L);
                w.Write(0);
            });
            byte[] renderer = BuildBytes(w =>
            {
                WriteMonoBehaviourHeader(w, 0L, 1, 11L, "LwrpForwardRenderer");
                w.Write(0);
            });

            File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildTypedSerializedFile(
                "2018.4.36f1",
                BuildTarget.StandaloneWindows64,
                [
                    new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                    new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(1), null, BuildLwrpAssetTypeTree()),
                    new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(2), null, BuildSimpleRendererTypeTree())
                ],
                [(10L, 0, scriptLwrp), (11L, 0, scriptRenderer), (100L, 1, lwrpAsset), (101L, 2, renderer)],
                [(0, 10L), (0, 11L)],
                []));
        }
    }

    private static void WriteMultiRendererUrpPlayer(string dataDir, int defaultRendererIndex)
    {
        byte[] psBytes = BuildDefaultPlayerSettingsBytes(colorSpace: 1);
        byte[] gsBytes = BuildSimpleGraphicsSettingsBytes(pipelineFileId: 1, pipelinePathId: 100L);

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree())
            ],
            [(1L, 0, psBytes), (2L, 1, gsBytes)],
            [],
            ["globalgamemanagers.assets"]));

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildMultiRendererUrpAssetsFile(defaultRendererIndex, serializeProbeAtlas: true));
    }

    private static byte[] BuildMultiRendererUrpAssetsFile(int defaultRendererIndex, bool serializeProbeAtlas)
    {
        byte[] urpAsset = BuildUrpAssetBytes(
            scriptPathId: 10L,
            name: "MultiUrpAsset",
            assetVersion: 11,
            rendererPathIds: [200L, 201L, 202L, 203L, 204L],
            defaultRendererIndex: defaultRendererIndex,
            supportsHdr: true,
            colorGradingMode: 1,
            volumeProfilePathId: 400L,
            probeBlending: true,
            probeBoxProjection: true,
            probeAtlas: serializeProbeAtlas ? true : null);

        byte[] rForward = BuildUrpRendererBytes(11L, "ForwardRenderer", 0, false, false, []);
        byte[] rDeferred = BuildUrpRendererBytes(11L, "DeferredRenderer", 1, true, false, []);
        byte[] rForwardPlus = BuildUrpRendererBytes(11L, "ForwardPlusRenderer", 2, false, true, []);
        byte[] rDeferredPlus = BuildUrpRendererBytes(11L, "DeferredPlusRenderer", 3, true, true, [300L, 301L]);
        byte[] r2D = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 12L, "Renderer2D");
            w.Write(0);
        });
        byte[] decal = BuildDecalFeatureBytes(13L, "DecalFeature", active: true, technique: 1, maxDist: 300f, decalLayers: true, surfaceData: 2, normalBlend: 1);
        byte[] ssao = BuildSsaoFeatureBytes(14L, "SsaoFeature", active: true, intensity: 0.7f, radius: 0.4f, directStrength: 0.25f);
        byte[] vp = BuildVolumeProfileBytes(15L, "DefaultUrpVolumeProfile", []);

        return BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildUrpAssetTypeTree(includeProbeAtlas: serializeProbeAtlas)),
                new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(11), null, BuildUrpRendererTypeTree()),
                new TypeSpec(ClassIDType.MonoBehaviour, 2, MakeScriptId(12), null, BuildSimpleRendererTypeTree()),
                new TypeSpec(ClassIDType.MonoBehaviour, 3, MakeScriptId(13), null, BuildDecalFeatureTypeTree()),
                new TypeSpec(ClassIDType.MonoBehaviour, 4, MakeScriptId(14), null, BuildSsaoFeatureTypeTree()),
                new TypeSpec(ClassIDType.MonoBehaviour, 5, MakeScriptId(15), null, BuildVolumeProfileTypeTree())
            ],
            [
                (10L, 0, EncodeMonoScript("UniversalRenderPipelineAsset", "UniversalRenderPipelineAsset", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (11L, 0, EncodeMonoScript("UniversalRendererData", "UniversalRendererData", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (12L, 0, EncodeMonoScript("Renderer2DData", "Renderer2DData", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (13L, 0, EncodeMonoScript("DecalRendererFeature", "DecalRendererFeature", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (14L, 0, EncodeMonoScript("ScreenSpaceAmbientOcclusion", "ScreenSpaceAmbientOcclusion", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (15L, 0, EncodeMonoScript("VolumeProfile", "VolumeProfile", "UnityEngine.Rendering", "Unity.RenderPipelines.Core.Runtime.dll")),
                (100L, 1, urpAsset),
                (200L, 2, rForward),
                (201L, 2, rDeferred),
                (202L, 2, rForwardPlus),
                (203L, 2, rDeferredPlus),
                (204L, 3, r2D),
                (300L, 4, decal),
                (301L, 5, ssao),
                (400L, 6, vp)
            ],
            [(0, 10L), (0, 11L), (0, 12L), (0, 13L), (0, 14L), (0, 15L)],
            []);
    }

    private static void WriteStrippedUrp14Player(string dataDir, int renderingMode)
    {
        byte[] g2022 = BuildBytes(w =>
        {
            for (int i = 0; i < 7; i++) { w.Write(0); WritePPtr(w, 0, 0L); }
            w.Write(0); w.Write(0); w.Write(0); w.Write(0);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 1, 100L);
            w.Write(new byte[16 + 3 * 16]);
            w.Write(0);
            w.Write(new byte[12]);
            w.Write(1);
            WriteAlignedString(w, PlayerRenderPipelineSettings.UniversalPipelineType);
            WritePPtr(w, 1, 500L);
        });

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildStrippedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [(ClassIDType.GraphicsSettings, Graphics2022Hash, -1)],
            [(1L, 0, g2022)],
            ["globalgamemanagers.assets"]));

        byte[] urp14Asset = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 10L, "StrippedUrp14");
            w.Write(11);
            w.Write(11);
            w.Write(1);
            WritePPtr(w, 0, 0L);
            w.Write(1);
            WritePPtr(w, 0, 200L);
            long postStart = w.BaseStream.Position;
            w.Write(0);
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, false);
            w.Write(0);
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true);
            w.Write(new byte[64 - 24]);
            w.Write(256);
            w.Write(512);
            w.Write(1024);
            w.Write(1);
            w.Write(1);
            w.Write(new byte[212 - 84]);
            w.Write(1);
            w.Write(new byte[284 - 216]);
            Assert.Equal(284L, w.BaseStream.Position - postStart);
        });

        byte[] renderer = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 11L, "StrippedUrpRenderer");
            WritePPtr(w, 0, 0L);
            w.Write(2);
            WritePPtr(w, 0, 300L);
            WritePPtr(w, 0, 301L);
            w.Write(2);
            w.Write(1L);
            w.Write(2L);
            w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(0); w.Write(1);
            w.Write(renderingMode);
            w.Write(0);
            w.Write(0);
            w.Write(1);
            w.Write(1);
        });

        byte[] decal = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 12L, "StrippedDecal");
            WriteAlignedBool(w, true);
            w.Write(1);
            w.Write(250f);
            WriteAlignedBool(w, true);
            w.Write(2);
            w.Write(1);
        });

        byte[] ssao = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 13L, "StrippedSsao");
            WriteAlignedBool(w, true);
            w.Write(0); w.Write(0); w.Write(0); w.Write(1); w.Write(1);
            w.Write(0.75f);
            w.Write(0.3f);
            w.Write(0.45f);
            w.Write(0L);
        });

        byte[] globalSettings = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 14L, "Urp14Globals");
            WriteAlignedString(w, "URPDefaultVolumeProfileSettings");
            WriteAlignedString(w, "UnityEngine.Rendering.Universal");
            WriteAlignedString(w, "Unity.RenderPipelines.Universal.Runtime");
            w.Write(1);
            WritePPtr(w, 0, 600L);
        });

        byte[] vp = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 15L, "StrippedGlobalProfile");
            w.Write(0);
        });

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildStrippedSerializedFileWithTypes(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                (ClassIDType.MonoScript, new string('0', 32), null, -1),
                (ClassIDType.MonoBehaviour, Urp14PipelineAssetTypeHash, UniversalPipelineAssetScriptHash, 0),
                (ClassIDType.MonoBehaviour, new string('1', 32), null, 1),
                (ClassIDType.MonoBehaviour, new string('2', 32), null, 2),
                (ClassIDType.MonoBehaviour, new string('3', 32), null, 3),
                (ClassIDType.MonoBehaviour, new string('4', 32), null, 4),
                (ClassIDType.MonoBehaviour, new string('5', 32), null, 5)
            ],
            [
                (10L, 0, EncodeMonoScript("UniversalRenderPipelineAsset", "UniversalRenderPipelineAsset", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (11L, 0, EncodeMonoScript("UniversalRendererData", "UniversalRendererData", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (12L, 0, EncodeMonoScript("DecalRendererFeature", "DecalRendererFeature", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (13L, 0, EncodeMonoScript("ScreenSpaceAmbientOcclusion", "ScreenSpaceAmbientOcclusion", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (14L, 0, EncodeMonoScript("UniversalRenderPipelineGlobalSettings", "UniversalRenderPipelineGlobalSettings", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (15L, 0, EncodeMonoScript("VolumeProfile", "VolumeProfile", "UnityEngine.Rendering", "Unity.RenderPipelines.Core.Runtime.dll")),
                (100L, 1, urp14Asset),
                (200L, 2, renderer),
                (300L, 3, decal),
                (301L, 4, ssao),
                (500L, 5, globalSettings),
                (600L, 6, vp)
            ],
            [(0, 10L), (0, 11L), (0, 12L), (0, 13L), (0, 14L), (0, 15L)],
            []));
    }

    private static void WriteHdrpPlayer(string dataDir, int supportedLitShaderMode, bool stripped)
    {
        byte[] psBytes = BuildDefaultPlayerSettingsBytes(colorSpace: 1);
        byte[] gsBytes = BuildSimpleGraphicsSettingsBytes(pipelineFileId: 1, pipelinePathId: 100L);

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree())
            ],
            [(1L, 0, psBytes), (2L, 1, gsBytes)],
            [],
            ["globalgamemanagers.assets"]));

        byte[] scriptHdrp = EncodeMonoScript("HDRenderPipelineAsset", "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll");
        if (stripped)
        {
            byte[] body = BuildBytes(w =>
            {
                WriteMonoBehaviourHeader(w, 0L, 1, 10L, "StrippedHdrpAsset");
                w.Write(new byte[6 * 4]);
                w.Write(0); w.Write(0);
                w.Write(new byte[3 * 4]);
                w.Write(new byte[10 * 4]);
                w.Write(supportedLitShaderMode);
            });

            File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildStrippedSerializedFile(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [
                    (ClassIDType.MonoScript, new string('0', 32), -1),
                    (ClassIDType.MonoBehaviour, Hdrp14PipelineHash, 0)
                ],
                [(10L, 0, scriptHdrp), (100L, 1, body)],
                []));
        }
        else
        {
            byte[] scriptVp = EncodeMonoScript("VolumeProfile", "VolumeProfile", "UnityEngine.Rendering", "Unity.RenderPipelines.Core.Runtime.dll");
            byte[] hdrp = BuildHdrpAssetBytes(10L, "TypedHdrpAsset", supportedLitShaderMode, 200L);
            byte[] vp = BuildVolumeProfileBytes(11L, "HdrpDefaultProfile", []);

            File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildTypedSerializedFile(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [
                    new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                    new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildHdrpAssetTypeTree()),
                    new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(11), null, BuildVolumeProfileTypeTree())
                ],
                [(10L, 0, scriptHdrp), (11L, 0, scriptVp), (100L, 1, hdrp), (200L, 2, vp)],
                [(0, 10L), (0, 11L)],
                []));
        }
    }

    private static void WriteCustomSrpPlayer(string dataDir, bool stripped)
    {
        byte[] psBytes = BuildDefaultPlayerSettingsBytes(colorSpace: 1);
        byte[] gsBytes = BuildSimpleGraphicsSettingsBytes(pipelineFileId: 1, pipelinePathId: 100L);

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree())
            ],
            [(1L, 0, psBytes), (2L, 1, gsBytes)],
            [],
            ["globalgamemanagers.assets"]));

        string className = stripped ? "CustomDeferredRenderPipelineAsset" : "AcmeCustomRenderPipelineAsset";
        byte[] scriptPipeline = EncodeMonoScript(className, className, "Acme.Rendering", "Acme.Rendering.dll");
        byte[] scriptRenderer = EncodeMonoScript("AcmeRendererData", "AcmeRendererData", "Acme.Rendering", "Acme.Rendering.dll");

        if (stripped)
        {
            byte[] customBody = BuildBytes(w =>
            {
                WriteMonoBehaviourHeader(w, 0L, 1, 10L, "StrippedCustomSrp");
                w.Write(0);
            });

            File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildStrippedSerializedFile(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [
                    (ClassIDType.MonoScript, new string('0', 32), -1),
                    (ClassIDType.MonoBehaviour, new string('9', 32), 0)
                ],
                [(10L, 0, scriptPipeline), (100L, 1, customBody)],
                []));
        }
        else
        {
            var customTree = BuildTypeTree("MonoBehaviour",
            [
                ..NodePPtr("m_GameObject", 1),
                Node("UInt8", "m_Enabled", 1, true),
                ..NodePPtr("m_Script", 1),
                ..NodeString("m_Name", 1),
                Node("int", "m_DefaultRenderingPath", 1, false),
                ..NodePPtr("m_CustomRenderer", 1),
                ..NodeString("m_CustomFeatureName", 1)
            ]);
            byte[] customBody = BuildBytes(w =>
            {
                WriteMonoBehaviourHeader(w, 0L, 1, 10L, "TypedCustomSrp");
                w.Write(3);
                WritePPtr(w, 0, 200L);
                WriteAlignedString(w, "PlanarReflections");
            });
            byte[] rendererBody = BuildBytes(w =>
            {
                WriteMonoBehaviourHeader(w, 0L, 1, 11L, "AcmeRenderer");
                w.Write(0);
            });

            File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildTypedSerializedFile(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [
                    new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                    new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, customTree),
                    new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(11), null, BuildSimpleRendererTypeTree())
                ],
                [(10L, 0, scriptPipeline), (11L, 0, scriptRenderer), (100L, 1, customBody), (200L, 2, rendererBody)],
                [(0, 10L), (0, 11L)],
                []));
        }
    }

    private static void WriteMultiRendererUrpScenePlayer(string dataDir, bool serializeProbeAtlas = true)
    {
        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree())
            ],
            [(1L, 0, BuildDefaultPlayerSettingsBytes(1)), (2L, 1, BuildSimpleGraphicsSettingsBytes(1, 100L))],
            [],
            ["globalgamemanagers.assets"]));

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildMultiRendererUrpAssetsFile(0, serializeProbeAtlas));

        string[] names = ["CamForward", "CamDeferred", "CamForwardPlus", "CamDeferredPlus", "Cam2D"];
        var objects = new List<(long PathId, int TypeIndex, byte[] Data)>
        {
            (10L, 0, EncodeMonoScript("UniversalAdditionalCameraData", "UniversalAdditionalCameraData", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll"))
        };

        for (int i = 0; i < names.Length; i++)
        {
            long goId = 1000L + i * 10;
            long trId = goId + 1;
            long camId = goId + 2;
            long dataId = goId + 3;
            objects.Add((goId, 1, EncodeGameObject(names[i], 0, (ushort)(i == 0 ? 5 : 0), true, [trId, camId, dataId])));
            objects.Add((trId, 2, EncodeTransform(goId)));
            objects.Add((camId, 3, EncodeCamera2022(goId, renderingPath: -1)));
            objects.Add((dataId, 4, BuildUrpCameraDataBytes(goId, 10L, names[i] + "Data", cameraType: 0, overlayCameras: [], rendererIndex: i, volumeLayerMask: 1u, triggerPathId: 0L, renderPostProcessing: false)));
        }

        File.WriteAllBytes(Path.Combine(dataDir, "level0"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.GameObject, -1, null, null, null),
                new TypeSpec(ClassIDType.Transform, -1, null, null, null),
                new TypeSpec(ClassIDType.Camera, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildUrpCameraDataTypeTree())
            ],
            objects,
            [(0, 10L)],
            []));
    }

    private static void WriteUrpCameraStackPlayer(string dataDir, bool stripped)
    {
        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree())
            ],
            [(1L, 0, BuildDefaultPlayerSettingsBytes(1)), (2L, 1, BuildSimpleGraphicsSettingsBytes(1, 100L))],
            [],
            ["globalgamemanagers.assets"]));

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildMultiRendererUrpAssetsFile(0, serializeProbeAtlas: true));

        byte[] baseData = stripped
            ? BuildStrippedUrp14CameraDataBytes(1000L, 10L, "BaseData", cameraType: 0, overlayCameras: [1012L], rendererIndex: 0, volumeLayerMask: 1u, triggerPathId: 0L, renderPostProcessing: true)
            : BuildUrpCameraDataBytes(1000L, 10L, "BaseData", cameraType: 0, overlayCameras: [1012L], rendererIndex: 0, volumeLayerMask: 1u, triggerPathId: 0L, renderPostProcessing: true);
        byte[] overlayData = stripped
            ? BuildStrippedUrp14CameraDataBytes(1010L, 10L, "OverlayData", cameraType: 1, overlayCameras: [], rendererIndex: 0, volumeLayerMask: 1u, triggerPathId: 0L, renderPostProcessing: false)
            : BuildUrpCameraDataBytes(1010L, 10L, "OverlayData", cameraType: 1, overlayCameras: [], rendererIndex: 0, volumeLayerMask: 1u, triggerPathId: 0L, renderPostProcessing: false);

        var objects = new List<(long PathId, int TypeIndex, byte[] Data)>
        {
            (10L, 0, EncodeMonoScript("UniversalAdditionalCameraData", "UniversalAdditionalCameraData", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
            (1000L, 1, EncodeGameObject("BaseCam", 0, 5, true, [1001L, 1002L, 1003L])),
            (1001L, 2, EncodeTransform(1000L)),
            (1002L, 3, EncodeCamera2022(1000L, -1)),
            (1003L, 4, baseData),
            (1010L, 1, EncodeGameObject("OverlayCam", 0, 0, true, [1011L, 1012L, 1013L])),
            (1011L, 2, EncodeTransform(1010L)),
            (1012L, 3, EncodeCamera2022(1010L, -1)),
            (1013L, 4, overlayData)
        };

        if (stripped)
        {
            File.WriteAllBytes(Path.Combine(dataDir, "level0"), BuildStrippedSerializedFileWithTypes(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [
                    (ClassIDType.MonoScript, new string('0', 32), null, -1),
                    (ClassIDType.GameObject, new string('1', 32), null, -1),
                    (ClassIDType.Transform, new string('2', 32), null, -1),
                    (ClassIDType.Camera, new string('3', 32), null, -1),
                    (ClassIDType.MonoBehaviour, Urp14CameraDataTypeHashA, UniversalCameraDataScriptHash, 0)
                ],
                objects,
                [(0, 10L)],
                []));
        }
        else
        {
            File.WriteAllBytes(Path.Combine(dataDir, "level0"), BuildTypedSerializedFile(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [
                    new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                    new TypeSpec(ClassIDType.GameObject, -1, null, null, null),
                    new TypeSpec(ClassIDType.Transform, -1, null, null, null),
                    new TypeSpec(ClassIDType.Camera, -1, null, null, null),
                    new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildUrpCameraDataTypeTree())
                ],
                objects,
                [(0, 10L)],
                []));
        }
    }

    private static void WriteUrpPostProcessingTogglePlayer(string dataDir)
    {
        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree())
            ],
            [(1L, 0, BuildDefaultPlayerSettingsBytes(1)), (2L, 1, BuildSimpleGraphicsSettingsBytes(1, 100L))],
            [],
            ["globalgamemanagers.assets"]));

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildMultiRendererUrpAssetsFile(0, serializeProbeAtlas: true));

        var objects = new List<(long PathId, int TypeIndex, byte[] Data)>
        {
            (10L, 0, EncodeMonoScript("UniversalAdditionalCameraData", "UniversalAdditionalCameraData", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
            (1000L, 1, EncodeGameObject("NoPostCam", 0, 5, true, [1001L, 1002L, 1003L])),
            (1001L, 2, EncodeTransform(1000L)),
            (1002L, 3, EncodeCamera2022(1000L, -1)),
            (1003L, 4, BuildUrpCameraDataBytes(1000L, 10L, "NoPostData", cameraType: 0, overlayCameras: [], rendererIndex: 0, volumeLayerMask: 0x04u, triggerPathId: 2001L, renderPostProcessing: false)),
            (2000L, 1, EncodeGameObject("VolumeAnchor", 0, 0, true, [2001L])),
            (2001L, 2, EncodeTransform(2000L, new NVector3(3f, 4f, 5f)))
        };

        File.WriteAllBytes(Path.Combine(dataDir, "level0"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.GameObject, -1, null, null, null),
                new TypeSpec(ClassIDType.Transform, -1, null, null, null),
                new TypeSpec(ClassIDType.Camera, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildUrpCameraDataTypeTree())
            ],
            objects,
            [(0, 10L)],
            []));
    }

    private static void WriteHdrpDifferingCamerasPlayer(string dataDir)
    {
        byte[] gsBytes = BuildBytes(w =>
        {
            w.Write(0); WritePPtr(w, 0, 0L);
            w.Write(0); WritePPtr(w, 0, 0L);
            WritePPtr(w, 0, 0L);
            WritePPtr(w, 1, 100L);
            w.Write(0);
            w.Write(1);
            WriteAlignedString(w, HdrpFrameSettings.PipelineType);
            WritePPtr(w, 1, 200L);
        });

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTreeWithSrpMap())
            ],
            [(1L, 0, BuildDefaultPlayerSettingsBytes(1)), (2L, 1, gsBytes)],
            [],
            ["globalgamemanagers.assets"]));

        byte[] hdrpAsset = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 10L, "HdrpBothAsset");
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, false);
            WriteAlignedBool(w, false);
            WriteAlignedBool(w, false);
            w.Write(2);
            w.Write(0);
            w.Write(0);
            WritePPtr(w, 0, 0L);
        });

        byte[] hdrpGlobals = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 11L, "HdrpGlobals");
            w.Write((ulong)(1UL << 30));
            w.Write(0UL);
        });

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildFullHdrpAssetTypeTree()),
                new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(11), null, BuildHdrpGlobalsTypeTree())
            ],
            [
                (10L, 0, EncodeMonoScript("HDRenderPipelineAsset", "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll")),
                (11L, 0, EncodeMonoScript("HDRenderPipelineGlobalSettings", "HDRenderPipelineGlobalSettings", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll")),
                (100L, 1, hdrpAsset),
                (200L, 2, hdrpGlobals)
            ],
            [(0, 10L), (0, 11L)],
            []));

        byte[] cam1Data = BuildHdrpCameraDataBytes(1000L, 10L, "MainHdrpData", overrideMask: 1UL << 30, customBits: 1UL << 30, litShaderMode: 1);
        byte[] cam2Data = BuildHdrpCameraDataBytes(1010L, 10L, "SecondaryHdrpData", overrideMask: 1UL << 30, customBits: 0UL, litShaderMode: 0);

        File.WriteAllBytes(Path.Combine(dataDir, "level0"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.GameObject, -1, null, null, null),
                new TypeSpec(ClassIDType.Transform, -1, null, null, null),
                new TypeSpec(ClassIDType.Camera, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildHdrpCameraDataTypeTree())
            ],
            [
                (10L, 0, EncodeMonoScript("HDAdditionalCameraData", "HDAdditionalCameraData", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll")),
                (1000L, 1, EncodeGameObject("MainHdrpCam", 0, 5, true, [1001L, 1002L, 1003L])),
                (1001L, 2, EncodeTransform(1000L)),
                (1002L, 3, EncodeCamera2022(1000L, -1)),
                (1003L, 4, cam1Data),
                (1010L, 1, EncodeGameObject("SecondaryHdrpCam", 0, 0, true, [1011L, 1012L, 1013L])),
                (1011L, 2, EncodeTransform(1010L)),
                (1012L, 3, EncodeCamera2022(1010L, -1)),
                (1013L, 4, cam2Data)
            ],
            [(0, 10L)],
            []));
    }

    private static void WriteLwrpPostProcessVolumePlayer(string dataDir, bool stripped)
    {
        WriteLwrpPlayer(dataDir, stripped: false);

        byte[] ppVolumeBytes = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 2000L, 1, 10L, "LwrpVolume");
            WritePPtr(w, 0, 3000L);
            WriteAlignedBool(w, true);
            w.Write(0f);
            w.Write(1f);
            w.Write(0f);
        });

        byte[] ppProfileBytes = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 11L, "LwrpProfile");
            w.Write(1);
            WritePPtr(w, 0, 3001L);
        });

        byte[] colorGradingBytes = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 12L, "ColorGrading");
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true); w.Write(1.25f);
            WriteAlignedBool(w, true); w.Write(15f);
            WriteAlignedBool(w, true); w.Write(-10f);
            WriteAlignedBool(w, true); w.Write((int)Scene3DTonemapping.Aces);
        });

        var ppVolType = stripped
            ? new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), new string('a', 32), null)
            : new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildTypeTree("MonoBehaviour",
            [
                ..NodePPtr("m_GameObject", 1),
                Node("UInt8", "m_Enabled", 1, true),
                ..NodePPtr("m_Script", 1),
                ..NodeString("m_Name", 1),
                ..NodePPtr("sharedProfile", 1),
                Node("UInt8", "isGlobal", 1, true),
                Node("float", "blendDistance", 1, false),
                Node("float", "weight", 1, false),
                Node("float", "priority", 1, false)
            ]));
        var ppProfType = stripped
            ? new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(11), new string('b', 32), null)
            : new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(11), null, BuildTypeTree("MonoBehaviour",
            [
                ..NodePPtr("m_GameObject", 1),
                Node("UInt8", "m_Enabled", 1, true),
                ..NodePPtr("m_Script", 1),
                ..NodeString("m_Name", 1),
                ..NodePPtrVector("settings", 1)
            ]));

        File.WriteAllBytes(Path.Combine(dataDir, "level0"), BuildTypedSerializedFile(
            "2018.4.36f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.GameObject, -1, null, null, null),
                new TypeSpec(ClassIDType.Transform, -1, null, null, null),
                ppVolType,
                ppProfType,
                new TypeSpec(ClassIDType.MonoBehaviour, 2, MakeScriptId(12), null, BuildTypeTree("MonoBehaviour",
                [
                    ..NodePPtr("m_GameObject", 1),
                    Node("UInt8", "m_Enabled", 1, true),
                    ..NodePPtr("m_Script", 1),
                    ..NodeString("m_Name", 1),
                    Node("UInt8", "active", 1, true),
                    ..NodeFloatOverride("postExposure", 1),
                    ..NodeFloatOverride("contrast", 1),
                    ..NodeFloatOverride("saturation", 1),
                    ..NodeIntOverride("tonemapper", 1)
                ]))
            ],
            [
                (10L, 0, EncodeMonoScript("PostProcessVolume", "PostProcessVolume", "UnityEngine.Rendering.PostProcessing", "Unity.Postprocessing.Runtime.dll")),
                (11L, 0, EncodeMonoScript("PostProcessProfile", "PostProcessProfile", "UnityEngine.Rendering.PostProcessing", "Unity.Postprocessing.Runtime.dll")),
                (12L, 0, EncodeMonoScript("ColorGrading", "ColorGrading", "UnityEngine.Rendering.PostProcessing", "Unity.Postprocessing.Runtime.dll")),
                (2000L, 1, EncodeGameObject("PostVol", 0, 0, true, [2001L, 2002L])),
                (2001L, 2, EncodeTransform(2000L)),
                (2002L, 3, ppVolumeBytes),
                (3000L, 4, ppProfileBytes),
                (3001L, 5, colorGradingBytes)
            ],
            [(0, 10L), (0, 11L), (0, 12L)],
            []));
    }

    private static void WriteCompetingPipelinesPlayer(string dataDir, string mode)
    {
        byte[] psBytes = BuildDefaultPlayerSettingsBytes(1);
        long gfxPathId = mode == "builtin-null" ? 0L : 101L;
        byte[] gsBytes = BuildSimpleGraphicsSettingsBytes(mode == "builtin-null" ? 0 : 1, gfxPathId);

        if (mode == "fallback-camera")
        {
            File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree())],
                [(1L, 0, psBytes)],
                [],
                ["globalgamemanagers.assets"]));
        }
        else if (mode == "quality-override")
        {
            byte[] qsBytes = BuildQualitySettingsBytes(
                currentQuality: 0,
                [new QualitySpec("UrpOverride", 1, 100L)],
                []);
            File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [
                    new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                    new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree()),
                    new TypeSpec(ClassIDType.QualitySettings, -1, null, null, BuildQualitySettingsTypeTree())
                ],
                [(1L, 0, psBytes), (2L, 1, gsBytes), (3L, 2, qsBytes)],
                [],
                ["globalgamemanagers.assets"]));
        }
        else
        {
            File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers"), BuildTypedSerializedFile(
                "2022.3.20f1",
                BuildTarget.StandaloneWindows64,
                [
                    new TypeSpec(ClassIDType.PlayerSettings, -1, null, null, BuildPlayerSettingsTypeTree()),
                    new TypeSpec(ClassIDType.GraphicsSettings, -1, null, null, BuildGraphicsSettingsTypeTree())
                ],
                [(1L, 0, psBytes), (2L, 1, gsBytes)],
                [],
                ["globalgamemanagers.assets"]));
        }

        byte[] urpAsset = BuildUrpAssetBytes(10L, "ActiveUrp", 11, [200L], 0, true, 1, 0L, true, true, true);
        byte[] urpRenderer = BuildUrpRendererBytes(14L, "MainRenderer", 0, false, false, []);
        byte[] staleHdrp = BuildHdrpAssetBytes(11L, "StaleHdrp", 1, 0L);
        byte[] staleLwrp = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 12L, "StaleLwrp");
            w.Write(4);
            w.Write(0);
            w.Write(0);
        });
        byte[] staleCustom = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 0L, 1, 13L, "StaleCustom");
            w.Write(0);
        });

        File.WriteAllBytes(Path.Combine(dataDir, "globalgamemanagers.assets"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(10), null, BuildUrpAssetTypeTree(includeProbeAtlas: true)),
                new TypeSpec(ClassIDType.MonoBehaviour, 1, MakeScriptId(11), null, BuildHdrpAssetTypeTree()),
                new TypeSpec(ClassIDType.MonoBehaviour, 2, MakeScriptId(12), null, BuildLwrpAssetTypeTree()),
                new TypeSpec(ClassIDType.MonoBehaviour, 3, MakeScriptId(13), null, BuildSimpleRendererTypeTree()),
                new TypeSpec(ClassIDType.MonoBehaviour, 4, MakeScriptId(14), null, BuildUrpRendererTypeTree())
            ],
            [
                (10L, 0, EncodeMonoScript("UniversalRenderPipelineAsset", "UniversalRenderPipelineAsset", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (11L, 0, EncodeMonoScript("HDRenderPipelineAsset", "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition", "Unity.RenderPipelines.HighDefinition.Runtime.dll")),
                (12L, 0, EncodeMonoScript("LightweightRenderPipelineAsset", "LightweightRenderPipelineAsset", "UnityEngine.Rendering.LWRP", "Unity.RenderPipelines.Lightweight.Runtime.dll")),
                (13L, 0, EncodeMonoScript("AcmeRenderPipelineAsset", "AcmeRenderPipelineAsset", "Acme.Rendering", "Acme.Rendering.dll")),
                (14L, 0, EncodeMonoScript("UniversalRendererData", "UniversalRendererData", "UnityEngine.Rendering.Universal", "Unity.RenderPipelines.Universal.Runtime.dll")),
                (100L, 1, urpAsset),
                (101L, 2, staleHdrp),
                (102L, 3, staleLwrp),
                (103L, 4, staleCustom),
                (200L, 5, urpRenderer)
            ],
            [(0, 10L), (0, 11L), (0, 12L), (0, 13L), (0, 14L)],
            []));

        byte[] lwrpCamData = BuildBytes(w =>
        {
            WriteMonoBehaviourHeader(w, 1000L, 1, 20L, "LwrpCamData");
            WriteAlignedBool(w, true);
        });
        File.WriteAllBytes(Path.Combine(dataDir, "level0"), BuildTypedSerializedFile(
            "2022.3.20f1",
            BuildTarget.StandaloneWindows64,
            [
                new TypeSpec(ClassIDType.MonoScript, -1, null, null, null),
                new TypeSpec(ClassIDType.GameObject, -1, null, null, null),
                new TypeSpec(ClassIDType.Transform, -1, null, null, null),
                new TypeSpec(ClassIDType.Camera, -1, null, null, null),
                new TypeSpec(ClassIDType.MonoBehaviour, 0, MakeScriptId(20), null, BuildTypeTree("MonoBehaviour",
                [
                    ..NodePPtr("m_GameObject", 1),
                    Node("UInt8", "m_Enabled", 1, true),
                    ..NodePPtr("m_Script", 1),
                    ..NodeString("m_Name", 1),
                    Node("UInt8", "m_RenderShadows", 1, true)
                ]))
            ],
            [
                (20L, 0, EncodeMonoScript("LWRPAdditionalCameraData", "LWRPAdditionalCameraData", "UnityEngine.Rendering.LWRP", "Unity.RenderPipelines.Lightweight.Runtime.dll")),
                (1000L, 1, EncodeGameObject("MainCam", 0, 5, true, mode == "fallback-camera" ? [1001L, 1002L, 1003L] : [1001L, 1002L])),
                (1001L, 2, EncodeTransform(1000L)),
                (1002L, 3, EncodeCamera2022(1000L, 1)),
                (1003L, 4, lwrpCamData)
            ],
            [(0, 20L)],
            []));
    }

    private static byte[] BuildDefaultPlayerSettingsBytes(int colorSpace) => BuildBytes(w =>
    {
        WriteAlignedString(w, "Org");
        WriteAlignedString(w, "App");
        w.Write(colorSpace);
        w.Write(1920);
        w.Write(1080);
        WriteAlignedBool(w, false);
        WriteAlignedBool(w, false);
    });

    private static byte[] BuildSimpleGraphicsSettingsBytes(int pipelineFileId, long pipelinePathId) => BuildBytes(w =>
    {
        w.Write(0); WritePPtr(w, 0, 0L);
        w.Write(0); WritePPtr(w, 0, 0L);
        WritePPtr(w, 0, 0L);
        WritePPtr(w, pipelineFileId, pipelinePathId);
        WritePPtr(w, 0, 0L);
        w.Write(0);
    });

    private static byte[] BuildQualitySettingsBytes(int currentQuality, QualitySpec[] levels, (string Key, int Value)[] perPlatformDefaults) => BuildBytes(w =>
    {
        w.Write(currentQuality);
        w.Write(levels.Length);
        foreach (var l in levels)
        {
            WriteAlignedString(w, l.Name);
            w.Write(l.PixelLightCount);
            w.Write(l.Shadows);
            w.Write(l.ShadowResolution);
            w.Write(l.ShadowCascades);
            w.Write(l.ShadowDistance);
            w.Write(l.AntiAliasing);
            w.Write(l.LodBias);
            w.Write(l.MaxLod);
            WritePPtr(w, l.PipelineFileId, l.PipelinePathId);
        }
        w.Write(perPlatformDefaults.Length);
        foreach (var (k, v) in perPlatformDefaults)
        {
            WriteAlignedString(w, k);
            w.Write(v);
        }
    });

    private static void WriteStrippedQualityLevel2022(
        BinaryWriter w,
        string name,
        int pipelineFileId,
        long pipelinePathId,
        int pixelLightCount,
        int shadows,
        int shadowResolution,
        int shadowCascades,
        float shadowDistance,
        int antiAliasing,
        float lodBias,
        int maxLod)
    {
        WriteAlignedString(w, name);
        w.Write(pixelLightCount);
        w.Write(shadows);
        w.Write(shadowResolution);
        w.Write(0);
        w.Write(shadowCascades);
        w.Write(shadowDistance);
        w.Write(new byte[8 * 4]);
        w.Write(0);
        w.Write(0);
        w.Write(antiAliasing);
        w.Write(new byte[5]);
        Align4(w);
        w.Write(0);
        w.Write(0);
        w.Write(lodBias);
        w.Write(maxLod);
        w.Write(new byte[3]);
        Align4(w);
        w.Write(new byte[7 * 4 + 1]);
        Align4(w);
        w.Write(1.0f);
        WritePPtr(w, pipelineFileId, pipelinePathId);
        w.Write(new byte[9 * 4]);
    }

    private static byte[] BuildUrpAssetBytes(
        long scriptPathId,
        string name,
        int assetVersion,
        long[] rendererPathIds,
        int defaultRendererIndex,
        bool supportsHdr,
        int colorGradingMode,
        long volumeProfilePathId,
        bool probeBlending,
        bool probeBoxProjection,
        bool? probeAtlas) => BuildBytes(w =>
    {
        WriteMonoBehaviourHeader(w, 0L, 1, scriptPathId, name);
        w.Write(assetVersion);
        w.Write(rendererPathIds.Length);
        foreach (long id in rendererPathIds)
        {
            WritePPtr(w, 0, id);
        }
        w.Write(defaultRendererIndex);
        WriteAlignedBool(w, supportsHdr);
        w.Write(colorGradingMode);
        WritePPtr(w, 0, volumeProfilePathId);
        WriteAlignedBool(w, probeBlending);
        WriteAlignedBool(w, probeBoxProjection);
        if (probeAtlas.HasValue)
        {
            WriteAlignedBool(w, probeAtlas.Value);
        }
    });

    private static byte[] BuildUrpRendererBytes(
        long scriptPathId,
        string name,
        int renderingMode,
        bool accurateGbufferNormals,
        bool intermediateTextureMode,
        long[] featurePathIds) => BuildBytes(w =>
    {
        WriteMonoBehaviourHeader(w, 0L, 1, scriptPathId, name);
        w.Write(renderingMode);
        WriteAlignedBool(w, accurateGbufferNormals);
        w.Write(intermediateTextureMode ? 1 : 0);
        w.Write(featurePathIds.Length);
        foreach (long id in featurePathIds)
        {
            WritePPtr(w, 0, id);
        }
    });

    private static byte[] BuildDecalFeatureBytes(long scriptPathId, string name, bool active, int technique, float maxDist, bool decalLayers, int surfaceData, int normalBlend) => BuildBytes(w =>
    {
        WriteMonoBehaviourHeader(w, 0L, 1, scriptPathId, name);
        WriteAlignedBool(w, active);
        w.Write(technique);
        w.Write(maxDist);
        WriteAlignedBool(w, decalLayers);
        w.Write(surfaceData);
        w.Write(normalBlend);
    });

    private static byte[] BuildSsaoFeatureBytes(long scriptPathId, string name, bool active, float intensity, float radius, float directStrength) => BuildBytes(w =>
    {
        WriteMonoBehaviourHeader(w, 0L, 1, scriptPathId, name);
        WriteAlignedBool(w, active);
        w.Write(intensity);
        w.Write(radius);
        w.Write(directStrength);
    });

    private static byte[] BuildVolumeProfileBytes(long scriptPathId, string name, long[] components) => BuildBytes(w =>
    {
        WriteMonoBehaviourHeader(w, 0L, 1, scriptPathId, name);
        w.Write(components.Length);
        foreach (long id in components)
        {
            WritePPtr(w, 0, id);
        }
    });

    private static byte[] BuildHdrpAssetBytes(long scriptPathId, string name, int supportedLitShaderMode, long defaultVolumeProfilePathId) => BuildBytes(w =>
    {
        WriteMonoBehaviourHeader(w, 0L, 1, scriptPathId, name);
        w.Write(supportedLitShaderMode);
        WritePPtr(w, 0, defaultVolumeProfilePathId);
    });

    private static byte[] BuildUrpCameraDataBytes(
        long goPathId,
        long scriptPathId,
        string name,
        int cameraType,
        long[] overlayCameras,
        int rendererIndex,
        uint volumeLayerMask,
        long triggerPathId,
        bool renderPostProcessing) => BuildBytes(w =>
    {
        WriteMonoBehaviourHeader(w, goPathId, 1, scriptPathId, name);
        w.Write(cameraType);
        w.Write(overlayCameras.Length);
        foreach (long camId in overlayCameras)
        {
            WritePPtr(w, 0, camId);
        }
        w.Write(rendererIndex);
        w.Write(volumeLayerMask);
        WritePPtr(w, 0, triggerPathId);
        WriteAlignedBool(w, renderPostProcessing);
        WriteAlignedBool(w, true);
        w.Write(0);
        w.Write(1);
    });

    private static byte[] BuildStrippedUrp14CameraDataBytes(
        long goPathId,
        long scriptPathId,
        string name,
        int cameraType,
        long[] overlayCameras,
        int rendererIndex,
        uint volumeLayerMask,
        long triggerPathId,
        bool renderPostProcessing) => BuildBytes(w =>
    {
        WriteMonoBehaviourHeader(w, goPathId, 1, scriptPathId, name);
        w.Write(1);
        w.Write(0);
        w.Write(0);
        w.Write(cameraType);
        w.Write(overlayCameras.Length);
        foreach (long camId in overlayCameras)
        {
            WritePPtr(w, 0, camId);
        }
        long postStart = w.BaseStream.Position;
        w.Write(rendererIndex);
        w.Write(volumeLayerMask);
        WritePPtr(w, 0, triggerPathId);
        w.Write(0);
        WriteAlignedBool(w, renderPostProcessing);
        w.Write(0);
        w.Write(1);
        w.Write(new byte[128 - (int)(w.BaseStream.Position - postStart)]);
    });

    private static byte[] BuildHdrpCameraDataBytes(
        long goPathId,
        long scriptPathId,
        string name,
        ulong overrideMask,
        ulong customBits,
        int litShaderMode) => BuildBytes(w =>
    {
        WriteMonoBehaviourHeader(w, goPathId, 1, scriptPathId, name);
        w.Write(0);
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
        w.Write(1u);
        WritePPtr(w, 0, 0L);
        w.Write(uint.MaxValue);
        WriteAlignedBool(w, true);
        w.Write(0);
        w.Write(litShaderMode);
        w.Write(customBits);
        w.Write(0UL);
        w.Write(overrideMask);
        w.Write(0UL);
    });

    private static byte[] EncodeGameObject(string name, int layer, ushort tag, bool isActive, long[] components) => BuildBytes(w =>
    {
        w.Write(components.Length);
        foreach (long id in components)
        {
            WritePPtr(w, 0, id);
        }
        w.Write(layer);
        WriteAlignedString(w, name);
        w.Write(tag);
        w.Write((byte)(isActive ? 1 : 0));
    });

    private static byte[] EncodeTransform(long goPathId, NVector3? localPos = null) => BuildBytes(w =>
    {
        var pos = localPos ?? NVector3.Zero;
        WritePPtr(w, 0, goPathId);
        w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f);
        w.Write(pos.X); w.Write(pos.Y); w.Write(pos.Z);
        w.Write(1f); w.Write(1f); w.Write(1f);
        w.Write(0);
        WritePPtr(w, 0, 0L);
    });

    private static byte[] EncodeCamera2022(long goPathId, int renderingPath) => BuildBytes(w =>
    {
        WritePPtr(w, 0, goPathId);
        WriteAlignedBool(w, true);
        w.Write(1u);
        w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1f);
        w.Write(0);
        w.Write(2);
        w.Write(new byte[56]);
        w.Write(0f); w.Write(0f); w.Write(1f); w.Write(1f);
        w.Write(0.1f); w.Write(1000f); w.Write(60f);
        WriteAlignedBool(w, false);
        w.Write(5f); w.Write(0f);
        w.Write(uint.MaxValue);
        w.Write(renderingPath);
        WritePPtr(w, 0, 0L);
        w.Write(0);
        w.Write(3);
        w.Write((byte)1);
        w.Write((byte)1);
        w.Write((byte)0);
        w.Write((byte)0);
        w.Write((byte)1);
    });

    private static byte[] EncodeMonoScript(string name, string className, string ns, string assemblyName) => BuildBytes(w =>
    {
        WriteAlignedString(w, name);
        w.Write(0);
        w.Write(new byte[16]);
        WriteAlignedString(w, className);
        WriteAlignedString(w, ns);
        WriteAlignedString(w, assemblyName);
    });

    private static void WriteMonoBehaviourHeader(BinaryWriter w, long goPathId, byte enabled, long scriptPathId, string name)
    {
        WritePPtr(w, 0, goPathId);
        w.Write(enabled);
        Align4(w);
        WritePPtr(w, 0, scriptPathId);
        WriteAlignedString(w, name);
    }

    private static TypeTree BuildCameraTypeTree(string hdrFieldName) => BuildTypeTree("Camera",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        Node("UInt32", "m_ClearFlags", 1, false),
        ..NodeColor("m_BackGroundColor", 1),
        Node("int", "m_projectionMatrixMode", 1, false),
        Node("int", "m_GateFitMode", 1, false),
        ..NodeVec2("m_SensorSize", 1),
        ..NodeVec2("m_LensShift", 1),
        Node("float", "m_FocalLength", 1, false),
        ..NodeRect("m_NormalizedViewPortRect", 1),
        Node("float", "near clip plane", 1, false),
        Node("float", "far clip plane", 1, false),
        Node("float", "field of view", 1, false),
        Node("UInt8", "orthographic", 1, true),
        Node("float", "orthographic size", 1, false),
        Node("float", "m_Depth", 1, false),
        ..NodeBitField("m_CullingMask", 1),
        Node("int", "m_RenderingPath", 1, false),
        ..NodePPtr("m_TargetTexture", 1),
        Node("unsigned int", "m_TargetDisplay", 1, false),
        Node("int", "m_TargetEye", 1, false),
        Node("UInt8", hdrFieldName, 1, true),
        Node("UInt8", "m_AllowMSAA", 1, true),
        Node("UInt8", "m_AllowDynamicResolution", 1, true),
        Node("UInt8", "m_ForceIntoRT", 1, true),
        Node("UInt8", "m_OcclusionCulling", 1, true)
    ]);

    private static TypeTree BuildPlayerSettingsTypeTree() => BuildTypeTree("PlayerSettings",
    [
        ..NodeString("companyName", 1),
        ..NodeString("productName", 1),
        Node("int", "m_ActiveColorSpace", 1, false),
        Node("int", "defaultScreenWidth", 1, false),
        Node("int", "defaultScreenHeight", 1, false),
        Node("UInt8", "m_GraphicsJobs", 1, true),
        Node("UInt8", "m_UseHDRDisplay", 1, true)
    ]);

    private static TypeTree BuildGraphicsSettingsTypeTree() => BuildTypeTree("GraphicsSettings",
    [
        ..NodeBuiltinShader("m_Deferred", 1),
        ..NodeBuiltinShader("m_DeferredReflections", 1),
        ..NodePPtr("m_SpritesDefaultMaterial", 1),
        ..NodePPtr("m_CustomRenderPipeline", 1),
        ..NodePPtr("m_CurrentRenderPipelineGlobalSettings", 1),
        Node("vector", "m_TierSettings", 1, false),
        new("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 },
        Node("int", "size", 3, false),
        Node("TierSettings", "data", 3, false),
        Node("int", "m_BuildTarget", 4, false),
        Node("int", "m_Tier", 4, false),
        Node("TierGraphicsSettings", "m_Settings", 4, false),
        Node("int", "renderingPath", 5, false),
        Node("UInt8", "useHDR", 5, true),
        Node("UInt8", "useCascadedShadowMaps", 5, true),
        Node("UInt8", "useReflectionProbeBlending", 5, true),
        Node("UInt8", "useReflectionProbeBoxProjection", 5, true)
    ]);

    private static TypeTree BuildGraphicsSettingsTypeTreeWithSrpMap() => BuildTypeTree("GraphicsSettings",
    [
        ..NodeBuiltinShader("m_Deferred", 1),
        ..NodeBuiltinShader("m_DeferredReflections", 1),
        ..NodePPtr("m_SpritesDefaultMaterial", 1),
        ..NodePPtr("m_CustomRenderPipeline", 1),
        Node("vector", "m_TierSettings", 1, false),
        new("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 },
        Node("int", "size", 3, false),
        Node("TierSettings", "data", 3, false),
        Node("int", "m_BuildTarget", 4, false),
        Node("map", "m_SRPDefaultSettings", 1, false),
        new("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 },
        Node("int", "size", 3, false),
        Node("pair", "data", 3, false),
        ..NodeString("first", 4),
        ..NodePPtr("second", 4)
    ]);

    private static TypeTree BuildQualitySettingsTypeTree() => BuildTypeTree("QualitySettings",
    [
        Node("int", "m_CurrentQuality", 1, false),
        Node("vector", "m_QualitySettings", 1, false),
        new("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 },
        Node("int", "size", 3, false),
        Node("QualitySetting", "data", 3, false),
        ..NodeString("name", 4),
        Node("int", "pixelLightCount", 4, false),
        Node("int", "shadows", 4, false),
        Node("int", "shadowResolution", 4, false),
        Node("int", "shadowCascades", 4, false),
        Node("float", "shadowDistance", 4, false),
        Node("int", "antiAliasing", 4, false),
        Node("float", "lodBias", 4, false),
        Node("int", "maximumLODLevel", 4, false),
        ..NodePPtr("customRenderPipeline", 4),
        Node("map", "m_PerPlatformDefaultQuality", 1, false),
        new("Array", "Array", 2, false) { m_TypeFlags = 1, m_ByteSize = -1 },
        Node("int", "size", 3, false),
        Node("pair", "data", 3, false),
        ..NodeString("first", 4),
        Node("int", "second", 4, false)
    ]);

    private static TypeTree BuildUrpAssetTypeTree(bool includeProbeAtlas)
    {
        List<TypeTreeNode> nodes =
        [
            ..NodePPtr("m_GameObject", 1),
            Node("UInt8", "m_Enabled", 1, true),
            ..NodePPtr("m_Script", 1),
            ..NodeString("m_Name", 1),
            Node("int", "k_AssetVersion", 1, false),
            ..NodePPtrVector("m_RendererDataList", 1),
            Node("int", "m_DefaultRendererIndex", 1, false),
            Node("UInt8", "m_SupportsHDR", 1, true),
            Node("int", "m_ColorGradingMode", 1, false),
            ..NodePPtr("m_VolumeProfile", 1),
            Node("UInt8", "m_ReflectionProbeBlending", 1, true),
            Node("UInt8", "m_ReflectionProbeBoxProjection", 1, true)
        ];
        if (includeProbeAtlas)
        {
            nodes.Add(Node("UInt8", "m_ReflectionProbeAtlas", 1, true));
        }
        return BuildTypeTree("MonoBehaviour", nodes);
    }

    private static TypeTree BuildUrpRendererTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("int", "m_RenderingMode", 1, false),
        Node("UInt8", "m_AccurateGbufferNormals", 1, true),
        Node("int", "m_IntermediateTextureMode", 1, false),
        ..NodePPtrVector("m_RendererFeatures", 1)
    ]);

    private static TypeTree BuildDecalFeatureTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("UInt8", "m_Active", 1, true),
        Node("DecalSettings", "m_Settings", 1, false),
        Node("int", "technique", 2, false),
        Node("float", "maxDrawDistance", 2, false),
        Node("UInt8", "decalLayers", 2, true),
        Node("DBufferSettings", "dBufferSettings", 2, false),
        Node("int", "surfaceData", 3, false),
        Node("ScreenSpaceSettings", "screenSpaceSettings", 2, false),
        Node("int", "normalBlend", 3, false)
    ]);

    private static TypeTree BuildSsaoFeatureTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("UInt8", "m_Active", 1, true),
        Node("ScreenSpaceAmbientOcclusionSettings", "m_Settings", 1, false),
        Node("float", "Intensity", 2, false),
        Node("float", "Radius", 2, false),
        Node("float", "DirectLightingStrength", 2, false)
    ]);

    private static TypeTree BuildVolumeProfileTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        ..NodePPtrVector("components", 1)
    ]);

    private static TypeTree BuildLwrpAssetTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("int", "k_AssetVersion", 1, false),
        ..NodePPtrVector("m_RendererDataList", 1),
        Node("int", "m_DefaultRendererIndex", 1, false)
    ]);

    private static TypeTree BuildSimpleRendererTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("int", "m_Dummy", 1, false)
    ]);

    private static TypeTree BuildHdrpAssetTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("RenderPipelineSettings", "m_RenderPipelineSettings", 1, false),
        Node("int", "supportedLitShaderMode", 2, false),
        ..NodePPtr("m_DefaultVolumeProfile", 1)
    ]);

    private static TypeTree BuildFullHdrpAssetTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("RenderPipelineSettings", "m_RenderPipelineSettings", 1, false),
        Node("UInt8", "supportLightLayers", 2, true),
        Node("UInt8", "supportDecals", 2, true),
        Node("UInt8", "supportSurfaceGradient", 2, true),
        Node("UInt8", "supportSubsurfaceScattering", 2, true),
        Node("int", "supportedLitShaderMode", 2, false),
        Node("GlobalDecalSettings", "decalSettings", 2, false),
        Node("int", "drawDistance", 3, false),
        Node("UInt8", "perChannelMask", 3, true),
        ..NodePPtr("m_DefaultVolumeProfile", 1)
    ]);

    private static TypeTree BuildHdrpGlobalsTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("FrameSettings", "m_RenderingPathDefaultCameraFrameSettings", 1, false),
        Node("FrameSettingsBitField", "bitDatas", 2, false),
        Node("UInt64", "data1", 3, false),
        Node("UInt64", "data2", 3, false)
    ]);

    private static TypeTree BuildHdrpCameraDataTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("int", "clearColorMode", 1, false),
        ..NodeColor("backgroundColorHDR", 1),
        ..NodeBitField("volumeLayerMask", 1),
        ..NodePPtr("volumeAnchorOverride", 1),
        ..NodeBitField("probeLayerMask", 1),
        Node("UInt8", "customRenderingSettings", 1, true),
        Node("int", "defaultFrameSettings", 1, false),
        Node("FrameSettings", "m_RenderingPathCustomFrameSettings", 1, false),
        Node("int", "litShaderMode", 2, false),
        Node("FrameSettingsBitField", "bitDatas", 2, false),
        Node("UInt64", "data1", 3, false),
        Node("UInt64", "data2", 3, false),
        Node("FrameSettingsOverrideMask", "renderingPathCustomFrameSettingsOverrideMask", 1, false),
        Node("FrameSettingsBitField", "mask", 2, false),
        Node("UInt64", "data1", 3, false),
        Node("UInt64", "data2", 3, false)
    ]);

    private static TypeTree BuildUrpCameraDataTypeTree() => BuildTypeTree("MonoBehaviour",
    [
        ..NodePPtr("m_GameObject", 1),
        Node("UInt8", "m_Enabled", 1, true),
        ..NodePPtr("m_Script", 1),
        ..NodeString("m_Name", 1),
        Node("int", "m_CameraType", 1, false),
        ..NodePPtrVector("m_Cameras", 1),
        Node("int", "m_RendererIndex", 1, false),
        ..NodeBitField("m_VolumeLayerMask", 1),
        ..NodePPtr("m_VolumeTrigger", 1),
        Node("UInt8", "m_RenderPostProcessing", 1, true),
        Node("UInt8", "m_RenderShadows", 1, true),
        Node("int", "m_Antialiasing", 1, false),
        Node("int", "m_AntialiasingQuality", 1, false)
    ]);

    private static TypeTree BuildTypeTree(string rootType, List<TypeTreeNode> children)
    {
        var nodes = new List<TypeTreeNode>(children.Count + 1) { new(rootType, "Base", 0, false) { m_ByteSize = -1 } };
        nodes.AddRange(children);
        return new TypeTree { m_Nodes = nodes };
    }

    private static TypeTreeNode Node(string type, string name, int level, bool align) =>
        new(type, name, level, align) { m_ByteSize = GetDefaultByteSize(type) };

    private static TypeTreeNode[] NodePPtr(string name, int level) =>
    [
        new("PPtr<Object>", name, level, false) { m_ByteSize = 12 },
        Node("int", "m_FileID", level + 1, false),
        Node("SInt64", "m_PathID", level + 1, false)
    ];

    private static TypeTreeNode[] NodeString(string name, int level) =>
    [
        new("string", name, level, false) { m_ByteSize = -1 },
        new("Array", "Array", level + 1, true) { m_TypeFlags = 1, m_ByteSize = -1 },
        Node("int", "size", level + 2, false),
        Node("char", "data", level + 2, false)
    ];

    private static TypeTreeNode[] NodeColor(string name, int level) =>
    [
        new("ColorRGBA", name, level, false) { m_ByteSize = 16 },
        Node("float", "r", level + 1, false),
        Node("float", "g", level + 1, false),
        Node("float", "b", level + 1, false),
        Node("float", "a", level + 1, false)
    ];

    private static TypeTreeNode[] NodeVec2(string name, int level) =>
    [
        new("Vector2f", name, level, false) { m_ByteSize = 8 },
        Node("float", "x", level + 1, false),
        Node("float", "y", level + 1, false)
    ];

    private static TypeTreeNode[] NodeRect(string name, int level) =>
    [
        new("Rectf", name, level, false) { m_ByteSize = 16 },
        Node("float", "x", level + 1, false),
        Node("float", "y", level + 1, false),
        Node("float", "width", level + 1, false),
        Node("float", "height", level + 1, false)
    ];

    private static TypeTreeNode[] NodeBitField(string name, int level) =>
    [
        new("BitField", name, level, false) { m_ByteSize = 4 },
        Node("unsigned int", "m_Bits", level + 1, false)
    ];

    private static TypeTreeNode[] NodeBuiltinShader(string name, int level) =>
    [
        new("BuiltinShaderSettings", name, level, false) { m_ByteSize = 16 },
        Node("int", "m_Mode", level + 1, false),
        ..NodePPtr("m_Shader", level + 1)
    ];

    private static TypeTreeNode[] NodePPtrVector(string name, int level) =>
    [
        new("vector", name, level, false) { m_ByteSize = -1 },
        new("Array", "Array", level + 1, false) { m_TypeFlags = 1, m_ByteSize = -1 },
        Node("int", "size", level + 2, false),
        ..NodePPtr("data", level + 2)
    ];

    private static TypeTreeNode[] NodeFloatOverride(string name, int level) =>
    [
        new("FloatParameter", name, level, false) { m_ByteSize = 8 },
        Node("UInt8", "m_OverrideState", level + 1, true),
        Node("float", "m_Value", level + 1, false)
    ];

    private static TypeTreeNode[] NodeIntOverride(string name, int level) =>
    [
        new("IntParameter", name, level, false) { m_ByteSize = 8 },
        Node("UInt8", "m_OverrideState", level + 1, true),
        Node("int", "m_Value", level + 1, false)
    ];

    private sealed record TypeSpec(ClassIDType ClassId, short ScriptTypeIndex, byte[]? ScriptId, string? OldTypeHashHex, TypeTree? TypeTree);

    private static byte[] MakeScriptId(int seed)
    {
        var id = new byte[16];
        BinaryPrimitives.WriteInt32LittleEndian(id, seed);
        id[15] = 0xAA;
        return id;
    }

    private static byte[] BuildTypedSerializedFile(
        string unityVersion,
        BuildTarget platform,
        TypeSpec[] types,
        IReadOnlyList<(long PathId, int TypeIndex, byte[] Data)> objects,
        (int LocalFileIndex, long LocalPathId)[] scriptTypes,
        string[] externals)
    {
        const int headerSize = 48;
        using var meta = new MemoryStream();
        using var bw = new BinaryWriter(meta, Encoding.UTF8, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes(unityVersion));
        bw.Write((byte)0);
        bw.Write((int)platform);
        bw.Write(true);

        bw.Write(types.Length);
        foreach (var t in types)
        {
            bw.Write((int)t.ClassId);
            bw.Write((byte)0);
            bw.Write(t.ScriptTypeIndex);
            if (t.ClassId == ClassIDType.MonoBehaviour)
            {
                bw.Write(t.ScriptId ?? new byte[16]);
            }
            bw.Write(t.OldTypeHashHex != null ? Convert.FromHexString(t.OldTypeHashHex) : new byte[16]);
            WriteTypeTreeBlob(meta, t.TypeTree ?? new TypeTree { m_Nodes = [] });
            bw.Write(0);
        }

        bw.Write(objects.Count);
        long start = 0;
        for (int i = 0; i < objects.Count; i++)
        {
            Align4(bw);
            bw.Write(objects[i].PathId);
            bw.Write(start);
            bw.Write((uint)objects[i].Data.Length);
            bw.Write(objects[i].TypeIndex);
            start += (objects[i].Data.Length + 7) & ~7;
        }

        bw.Write(scriptTypes.Length);
        foreach (var st in scriptTypes)
        {
            bw.Write(st.LocalFileIndex);
            Align4(bw);
            bw.Write(st.LocalPathId);
        }

        bw.Write(externals.Length);
        foreach (string ext in externals)
        {
            bw.Write((byte)0);
            bw.Write(new byte[16]);
            bw.Write(0);
            bw.Write(Encoding.UTF8.GetBytes(ext));
            bw.Write((byte)0);
        }

        bw.Write(0);
        bw.Write((byte)0);
        bw.Flush();

        return AssembleSerializedFileV22(headerSize, meta.ToArray(), objects.Select(o => o.Data).ToArray());
    }

    private static byte[] BuildStrippedSerializedFile(
        string unityVersion,
        BuildTarget platform,
        (ClassIDType ClassId, string OldTypeHashHex, short ScriptTypeIndex)[] types,
        IReadOnlyList<(long PathId, int TypeIndex, byte[] Data)> objects,
        string[] externals) =>
        BuildStrippedSerializedFileWithTypes(
            unityVersion,
            platform,
            types.Select(t => (t.ClassId, t.OldTypeHashHex, (string?)null, t.ScriptTypeIndex)).ToArray(),
            objects,
            [],
            externals);

    private static byte[] BuildStrippedSerializedFileWithTypes(
        string unityVersion,
        BuildTarget platform,
        (ClassIDType ClassId, string OldTypeHashHex, string? ScriptIdHex, short ScriptTypeIndex)[] types,
        IReadOnlyList<(long PathId, int TypeIndex, byte[] Data)> objects,
        (int LocalFileIndex, long LocalPathId)[] scriptTypes,
        string[] externals)
    {
        const int headerSize = 48;
        using var meta = new MemoryStream();
        using var bw = new BinaryWriter(meta, Encoding.UTF8, leaveOpen: true);

        bw.Write(Encoding.ASCII.GetBytes(unityVersion));
        bw.Write((byte)0);
        bw.Write((int)platform);
        bw.Write(false);

        bw.Write(types.Length);
        foreach (var t in types)
        {
            bw.Write((int)t.ClassId);
            bw.Write((byte)0);
            bw.Write(t.ScriptTypeIndex);
            if (t.ClassId == ClassIDType.MonoBehaviour)
            {
                bw.Write(t.ScriptIdHex != null ? Convert.FromHexString(t.ScriptIdHex) : new byte[16]);
            }
            bw.Write(Convert.FromHexString(t.OldTypeHashHex));
        }

        bw.Write(objects.Count);
        long start = 0;
        for (int i = 0; i < objects.Count; i++)
        {
            Align4(bw);
            bw.Write(objects[i].PathId);
            bw.Write(start);
            bw.Write((uint)objects[i].Data.Length);
            bw.Write(objects[i].TypeIndex);
            start += (objects[i].Data.Length + 7) & ~7;
        }

        bw.Write(scriptTypes.Length);
        foreach (var st in scriptTypes)
        {
            bw.Write(st.LocalFileIndex);
            Align4(bw);
            bw.Write(st.LocalPathId);
        }

        bw.Write(externals.Length);
        foreach (string ext in externals)
        {
            bw.Write((byte)0);
            bw.Write(new byte[16]);
            bw.Write(0);
            bw.Write(Encoding.UTF8.GetBytes(ext));
            bw.Write((byte)0);
        }

        bw.Write(0);
        bw.Write((byte)0);
        bw.Flush();

        return AssembleSerializedFileV22(headerSize, meta.ToArray(), objects.Select(o => o.Data).ToArray());
    }

    private static byte[] AssembleSerializedFileV22(int headerSize, byte[] metaBytes, byte[][] payloads)
    {
        long dataOffset = (headerSize + metaBytes.Length + 15L) & ~15L;
        using var body = new MemoryStream();
        for (int i = 0; i < payloads.Length; i++)
        {
            body.Write(payloads[i]);
            while ((body.Position & 7L) != 0)
            {
                body.WriteByte(0);
            }
        }
        byte[] dataBytes = body.ToArray();
        long totalSize = dataOffset + dataBytes.Length;

        var bytes = new byte[checked((int)totalSize)];
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(8), 22u);
        BinaryPrimitives.WriteUInt32BigEndian(bytes.AsSpan(20), checked((uint)metaBytes.Length));
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(24), totalSize);
        BinaryPrimitives.WriteInt64BigEndian(bytes.AsSpan(32), dataOffset);
        Buffer.BlockCopy(metaBytes, 0, bytes, headerSize, metaBytes.Length);
        Buffer.BlockCopy(dataBytes, 0, bytes, checked((int)dataOffset), dataBytes.Length);
        return bytes;
    }

    private static void WriteTypeTreeBlob(MemoryStream ms, TypeTree tree)
    {
        var nodes = tree.m_Nodes;
        var offsets = new Dictionary<string, uint>(StringComparer.Ordinal);
        using var strBuf = new MemoryStream();
        uint Intern(string s)
        {
            if (offsets.TryGetValue(s, out uint existing)) return existing;
            uint off = checked((uint)strBuf.Position);
            byte[] utf8 = Encoding.UTF8.GetBytes(s);
            strBuf.Write(utf8);
            strBuf.WriteByte(0);
            offsets[s] = off;
            return off;
        }

        var pairs = nodes.Select(n => (Type: Intern(n.m_Type), Name: Intern(n.m_Name))).ToArray();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        bw.Write(nodes.Count);
        bw.Write(checked((int)strBuf.Length));
        for (int i = 0; i < nodes.Count; i++)
        {
            var n = nodes[i];
            bw.Write((ushort)(n.m_Version == 0 ? 1 : n.m_Version));
            bw.Write((byte)n.m_Level);
            bw.Write((byte)n.m_TypeFlags);
            bw.Write(pairs[i].Type);
            bw.Write(pairs[i].Name);
            bw.Write(n.m_ByteSize == 0 ? GetDefaultByteSize(n.m_Type) : n.m_ByteSize);
            bw.Write(i);
            bw.Write(n.m_MetaFlag);
            bw.Write(n.m_RefTypeHash);
        }
        bw.Flush();
        strBuf.Position = 0;
        strBuf.CopyTo(ms);
    }

    private static int GetDefaultByteSize(string type) => type switch
    {
        "bool" or "UInt8" or "SInt8" or "char" => 1,
        "short" or "SInt16" or "UInt16" or "unsigned short" => 2,
        "int" or "SInt32" or "UInt32" or "unsigned int" or "float" => 4,
        "SInt64" or "UInt64" or "long long" or "double" => 8,
        _ => -1
    };

    private static SerializedFile LoadSerializedFileBytes(AssetsManager manager, string fileName, byte[] bytes)
    {
        var reader = new FileReader(fileName, new MemoryStream(bytes, writable: false));
        var sf = new SerializedFile(reader, manager);
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static ObjectReader CreateObjectReader(byte[] payload, ClassIDType classId, string unityVersion, BuildTarget platform, TypeTree? typeTree)
    {
        var manager = new AssetsManager();
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = "synthetic.assets";
        sf.fullName = sf.fileName;
        sf.originalPath = sf.fileName;
        sf.unityVersion = unityVersion;
        sf.version = unityVersion.Split('.').Select(p => int.TryParse(new string(p.TakeWhile(char.IsDigit).ToArray()), out int v) ? v : 0).ToArray();
        sf.m_TargetPlatform = platform;
        sf.m_Externals = [new FileIdentifier(), new FileIdentifier()];
        sf.m_Types = [];
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        var st = new SerializedType { classID = (int)classId, m_Type = typeTree };
        var info = new ObjectInfo { m_PathID = 1L, byteStart = 0L, byteSize = (uint)payload.Length, classID = (int)classId, serializedType = st };
        var fileReader = new FileReader(sf.fileName, new MemoryStream(payload, writable: false)) { Endian = EndianType.LittleEndian };
        sf.reader = fileReader;
        return new ObjectReader(fileReader, sf, info);
    }

    private static byte[] BuildBytes(Action<BinaryWriter> write)
    {
        using var ms = new MemoryStream();
        using (var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            write(bw);
        }
        return ms.ToArray();
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void WriteAlignedBool(BinaryWriter w, bool value)
    {
        w.Write((byte)(value ? 1 : 0));
        Align4(w);
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length);
        w.Write(bytes);
        Align4(w);
    }

    private static void Align4(BinaryWriter w)
    {
        long mod = w.BaseStream.Position & 3L;
        if (mod != 0)
        {
            for (long i = 0; i < 4 - mod; i++)
            {
                w.Write((byte)0);
            }
        }
    }

    [Fact]
    public void BuiltInEnvironmentWithCameraVolumes_IsNotMisclassifiedAsUrp_AndResetsPrepareOptionsAndHud()
    {
        var builtInStack = new Scene3DCameraVolumeStack(HdrGrading: true, InspectionGrading: null, Volumes: [])
        {
            PipelineFamilyName = "Built-in",
            PipelineMajorVersion = 2,
            PipelineMinorVersion = 3
        };
        var builtInEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            ActiveRenderPipeline = "Built-in",
            CameraVolumes = builtInStack,
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.BuiltIn, DisplayName = "Built-in" }
        };
        var builtInStackOnlyEnv = new Scene3DEnvironmentInfo
        {
            CameraVolumes = builtInStack
        };
        var legacyUnnamedStackEnv = new Scene3DEnvironmentInfo
        {
            CameraVolumes = new Scene3DCameraVolumeStack(HdrGrading: false, InspectionGrading: null, Volumes: [])
        };
        var hdrpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "HDRP",
            HdrpSettings = new Scene3DHdrpFrameSettings(true, true, 4, SupportedLitShaderMode: 2),
            HeightFog = new Scene3DHeightFog(
                new Scene3DAssetRef("level0", 99L),
                3000,
                null,
                [new Scene3DHeightFogVolume(new Scene3DVolumeCollider(NVector3.Zero, System.Numerics.Quaternion.Identity, NVector3.One, 0f), 0f, new Dictionary<string, NVector4>())]),
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.Hdrp, DisplayName = "HDRP" }
        };
        var urp3dEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "URP",
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { UrpGeneration = 14 },
            ShadowSettings = new Scene3DShadowSettingsInfo(
                ShadowDistance: 50f,
                CascadeCount: 4,
                Cascade2Split: 0.25f,
                Cascade4Split: new NVector3(0.1f, 0.25f, 0.5f),
                CascadeBorder: 0f,
                MainLightShadowResolution: 2048,
                AdditionalLightShadowResolution: 1024,
                SoftShadows: true,
                SoftShadowQuality: 2,
                ShadowmaskMode: 0,
                IsOriginalData: true),
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.Urp, DisplayName = "URP" }
        };
        var lwrpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "LWRP",
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { UrpGeneration = 5 },
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.Lwrp, DisplayName = "LWRP" }
        };
        var customSrpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "Custom SRP",
            PipelineDescriptor = new RenderPipelineDescriptor { Family = RenderPipelineFamily.CustomSrp, DisplayName = "Custom SRP" }
        };

        var builtInVerboseLabelEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = "Built-in Render Pipeline",
            CameraVolumes = builtInStack
        };
        Assert.False(builtInEnv.UsesUniversalPipeline);
        Assert.False(builtInStackOnlyEnv.UsesUniversalPipeline);
        Assert.False(builtInVerboseLabelEnv.UsesUniversalPipeline);
        Assert.False(hdrpEnv.UsesUniversalPipeline);
        Assert.False(customSrpEnv.UsesUniversalPipeline);
        Assert.True(legacyUnnamedStackEnv.UsesUniversalPipeline);
        Assert.True(urp3dEnv.UsesUniversalPipeline);
        Assert.True(lwrpEnv.UsesUniversalPipeline);

        var staleUrp2d = Scene3DShaderPrepareOptions.Default with
        {
            ScenePipeline = RenderPipelineKind.Urp,
            UrpSettings = new Scene3DUrpRendererSettings(RenderingMode: 0) { UrpGeneration = 14 },
            Use2DRenderer = true,
            UseMainLightShadowCascades = true,
            IsLwrp = true
        };

        var toBuiltIn = Scene3DShaderPrepareOptions.ForEnvironment(staleUrp2d, builtInEnv)!;
        Assert.Equal(RenderPipelineKind.BuiltIn, toBuiltIn.ScenePipeline);
        Assert.Null(toBuiltIn.UrpSettings);
        Assert.Null(toBuiltIn.HdrpSettings);
        Assert.False(toBuiltIn.Use2DRenderer);
        Assert.False(toBuiltIn.UseMainLightShadowCascades);
        Assert.False(toBuiltIn.HasHeightFogVolumes);
        Assert.False(toBuiltIn.IsLwrp);
        Assert.Equal(-1, toBuiltIn.SupportedLitShaderMode);

        var toHdrp = Scene3DShaderPrepareOptions.ForEnvironment(toBuiltIn, hdrpEnv)!;
        Assert.Equal(RenderPipelineKind.Hdrp, toHdrp.ScenePipeline);
        Assert.NotNull(toHdrp.HdrpSettings);
        Assert.Null(toHdrp.UrpSettings);
        Assert.False(toHdrp.Use2DRenderer);
        Assert.False(toHdrp.UseMainLightShadowCascades);
        Assert.True(toHdrp.HasHeightFogVolumes);
        Assert.Equal(2, toHdrp.SupportedLitShaderMode);

        var backToBuiltIn = Scene3DShaderPrepareOptions.ForEnvironment(toHdrp, builtInEnv)!;
        Assert.Equal(RenderPipelineKind.BuiltIn, backToBuiltIn.ScenePipeline);
        Assert.Null(backToBuiltIn.HdrpSettings);
        Assert.Null(backToBuiltIn.UrpSettings);
        Assert.False(backToBuiltIn.HasHeightFogVolumes);
        Assert.False(backToBuiltIn.Use2DRenderer);
        Assert.Equal(-1, backToBuiltIn.SupportedLitShaderMode);

        var toUrp = Scene3DShaderPrepareOptions.ForEnvironment(backToBuiltIn, urp3dEnv)!;
        Assert.Equal(RenderPipelineKind.Urp, toUrp.ScenePipeline);
        Assert.NotNull(toUrp.UrpSettings);
        Assert.Null(toUrp.HdrpSettings);
        Assert.False(toUrp.HasHeightFogVolumes);
        Assert.True(toUrp.UseMainLightShadowCascades);
        Assert.False(toUrp.Use2DRenderer);
        Assert.False(toUrp.IsLwrp);
        Assert.Equal(-1, toUrp.SupportedLitShaderMode);

        var toCustom = Scene3DShaderPrepareOptions.ForEnvironment(toUrp, customSrpEnv)!;
        Assert.Equal(RenderPipelineKind.CustomSrp, toCustom.ScenePipeline);
        Assert.Null(toCustom.UrpSettings);
        Assert.Null(toCustom.HdrpSettings);
        Assert.False(toCustom.Use2DRenderer);
        Assert.False(toCustom.UseMainLightShadowCascades);

        var toLwrp = Scene3DShaderPrepareOptions.ForEnvironment(toCustom, lwrpEnv)!;
        Assert.Equal(RenderPipelineKind.Urp, toLwrp.ScenePipeline);
        Assert.True(toLwrp.IsLwrp);

        var vm = new global::AssetStudio.Avalonia.ViewModels.Scene3DPreviewViewModel();
        vm.LoadSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "BuiltIn", Environment = builtInEnv });
        Assert.Equal("Pipeline: Built-in", vm.ShadingSummaryText);
        vm.LoadSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "URP", Environment = urp3dEnv });
        Assert.Equal("Pipeline: Universal Render Pipeline", vm.ShadingSummaryText);
        vm.LoadSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "LWRP", Environment = lwrpEnv });
        Assert.Equal("Pipeline: Lightweight Render Pipeline", vm.ShadingSummaryText);
        vm.LoadSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "HDRP", Environment = hdrpEnv });
        Assert.Equal("Pipeline: High Definition Render Pipeline", vm.ShadingSummaryText);
        vm.LoadSnapshot(new Scene3DPreviewSnapshot { SceneTitle = "Custom", Environment = customSrpEnv });
        Assert.Equal("Pipeline: Custom SRP", vm.ShadingSummaryText);
    }

    [Fact]
    public void SqliteScene3DLayoutCache_RoundTripsCameraVolumePipelineIdentity_AndExtendedTonemapping()
    {
        using var tempRoot = new TempDir();
        string cacheDir = Path.Combine(tempRoot.Path, "cache");
        string projectDir = Path.Combine(tempRoot.Path, "project");
        Directory.CreateDirectory(cacheDir);
        Directory.CreateDirectory(projectDir);
        File.WriteAllBytes(Path.Combine(projectDir, "level0"), new byte[64]);

        try
        {
            var scan = ProjectScanner.ScanFolder(projectDir);
            using var cache = new SQLiteProjectIndexCache(cacheDir);
            string signature = cache.GetFolderSignature(scan);
            Assert.True(cache.SaveIndexCache(projectDir, signature, scan, "2022.3.20f1", [], preserveSemanticRelations: false));

            var customVolume = new Scene3DColorVolume(1f, 0f, null, 0.25f, 10f, 5f, Scene3DTonemapping.Custom);
            var externalVolume = new Scene3DColorVolume(0.5f, 1f, null, 0f, 0f, 0f, Scene3DTonemapping.External);
            var builtInStack = new Scene3DCameraVolumeStack(HdrGrading: true, InspectionGrading: null, Volumes: [customVolume, externalVolume])
            {
                PipelineFamilyName = "Built-in",
                PipelineMajorVersion = 2,
                PipelineMinorVersion = 3
            };
            var snapshot = new Scene3DPreviewSnapshot
            {
                SceneTitle = "BuiltInPostFxScene",
                BoundsMin = -NVector3.One,
                BoundsMax = NVector3.One,
                FocusBoundsMin = -NVector3.One,
                FocusBoundsMax = NVector3.One,
                Environment = new Scene3DEnvironmentInfo
                {
                    HasRenderSettings = true,
                    ActiveRenderPipeline = "Built-in",
                    CameraVolumes = builtInStack
                }
            };

            const string sceneKey = "file:level0";
            Assert.True(cache.SaveCachedScene3DLayout(projectDir, signature, sceneKey, snapshot));
            Assert.True(cache.TryLoadCachedScene3DLayout(projectDir, signature, sceneKey, out var loaded));
            Assert.NotNull(loaded?.Environment?.CameraVolumes);

            var reloadedStack = loaded!.Environment!.CameraVolumes!;
            Assert.Equal("Built-in", reloadedStack.PipelineFamilyName);
            Assert.Equal(2, reloadedStack.PipelineMajorVersion);
            Assert.Equal(3, reloadedStack.PipelineMinorVersion);
            Assert.False(loaded.Environment.UsesUniversalPipeline);
            Assert.Equal(2, reloadedStack.Volumes.Count);
            Assert.Equal(Scene3DTonemapping.Custom, reloadedStack.Volumes[0].Tonemapping);
            Assert.Equal(Scene3DTonemapping.External, reloadedStack.Volumes[1].Tonemapping);
        }
        finally
        {
            SqliteConnection.ClearAllPools();
        }
    }
}
