#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using AssetStudio;
using AssetStudio.Analysis;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Lighting;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Scene3D;
using AssetStudio.Avalonia.Services.VisualComparison;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;
using Xunit.Abstractions;
using NMatrix = System.Numerics.Matrix4x4;
using NVec2 = System.Numerics.Vector2;
using NVec3 = System.Numerics.Vector3;
using NVec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class LightingShadowsAndGiFidelityTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;

    private const string Quality5_3Hash = "4D47EB52C44B5042B1D33F9885218658";
    private const string Quality5_6To2018_1Hash = "581BD504AF272E053722C99937B4C64C";
    private const string Quality2018_2Hash = "8AC989E507458DE47A751D7E49CF8288";
    private const string Quality2018_4Hash = "D8933C976EEF2701287D157AD04D9AB3";
    private const string Quality2019_2Hash = "E8E1B87CFB3896BFD1E98217A084508C";
    private const string Quality2020Hash = "6AF9DB8F2E101CAC5AD39A8981D8FBC6";
    private const string Quality2021Hash = "8241E914E4354F2B3A08F23C4E6B7C9B";
    private const string Quality2021_3VariantHash = "3F158A18F013BCD75BA629372B699B8C";
    private const string Quality2022Hash = "278DC3B90DDE2A3E54E7477B461107AA";
    private const string QualityAdaptiveVsyncHash = "5C2453EA881B32C0AE30DD8331C1009E";
    private const string QualityMeshLodThresholdHash = "0EC23EFA0E85E55443F83D05D29D5788";

    private const string Graphics2018Hash = "9CA22190B973098AAB17573E0886F7BE";
    private const string Graphics2021_3VariantHash = "715868BC25806AFAA9E39FE60AF715EA";
    private const string Graphics2022AltHash = "53B5F22312B4845018C5A7FA4251DE6B";
    private const string Graphics2023_2Hash = "F94D64A4792ECB191EDE920388A143D8";

    private const string VisualEnvironmentHash17Point3 = "52F6166572718025EF675E1E3546E767";
    private const string Urp14PipelineAssetTypeHash = "BF362E053D05D8A86558BC2BE3E03493";
    private const string Urp17PipelineAssetTypeHash = "F9A8895200533849355F694993C06657";
    private const string Urp17_7PipelineAssetTypeHash = "F849990D85DA377173FF608C40887018";
    private const string LwrpPipelineAssetTypeHash = "1B78A74E82D9BB702AAF61FEDD85544E";

    private const string SimplePassthroughVsHlsl = """
        cbuffer PerDraw : register(b0)
        {
            float4x4 gMvp;
        };
        struct VsIn
        {
            float3 Pos : POSITION;
            float2 Uv  : TEXCOORD0;
        };
        struct VsOut
        {
            float4 Pos : SV_Position;
            float2 Uv  : TEXCOORD0;
        };
        VsOut main(VsIn input)
        {
            VsOut o;
            o.Pos = mul(float4(input.Pos, 1.0), gMvp);
            o.Uv = input.Uv;
            return o;
        }
        """;

    private const string SimpleAlphaPsHlsl = """
        Texture2D gMainTex : register(t0);
        SamplerState gSamp : register(s0);
        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target0
        {
            float4 c = gMainTex.Sample(gSamp, uv);
            clip(c.a - 0.5);
            return c;
        }
        """;

    [DllImport("d3dcompiler_47.dll", CallingConvention = CallingConvention.Winapi, ExactSpelling = true)]
    private static extern int D3DCompile(
        byte[] pSrcData,
        nuint srcDataSize,
        nint pSourceName,
        nint pDefines,
        nint pInclude,
        [MarshalAs(UnmanagedType.LPStr)] string pEntrypoint,
        [MarshalAs(UnmanagedType.LPStr)] string pTarget,
        uint flags1,
        uint flags2,
        out nint ppCode,
        out nint ppErrorMsgs);

    [Fact]
    public void DirectLights_AllTypes_AndPlanckianKelvinCurve_MatchPhysicalExpectations()
    {
        LightType[] allTypes =
        [
            LightType.Spot,
            LightType.Directional,
            LightType.Point,
            LightType.Area,
            LightType.Disc,
            LightType.Pyramid,
            LightType.Box,
            LightType.Tube
        ];
        Assert.Equal(8, allTypes.Length);
        Assert.Equal(8, Enum.GetValues<LightType>().Length);

        // Directional physical conversions: Lux (unit 2) and EV100 (unit 4).
        Assert.Equal(10000f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Directional, 10000f, lightUnit: 2), precision: 3);
        Assert.Equal(MathF.Pow(2f, 12f) * 2.5f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Directional, 12f, lightUnit: 4), precision: 3);
        Assert.Equal(2.5f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Directional, 0f, lightUnit: 4));
        Assert.Equal(0.625f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Directional, -2f, lightUnit: 4));
        Assert.Equal(0.0625f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Point, -1f, lightUnit: 4));
        Assert.Equal(0.125f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Area, 0f, lightUnit: 4));
        Assert.Equal(0f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Directional, -2f, lightUnit: 2));

        // Point and Spot conversions: Lumen, Candela, LuxAtDistance, EV100, and reflector solid angle.
        Assert.Equal(100f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Point, 100f, lightUnit: 1), precision: 3);
        Assert.Equal(100f / (4f * MathF.PI), Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Point, 100f, lightUnit: 0), precision: 3);
        Assert.Equal(50f * 9f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Point, 50f, lightUnit: 2, luxAtDistance: 3f), precision: 3);
        Assert.Equal(MathF.Pow(2f, 6f - 3f), Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Spot, 6f, lightUnit: 4), precision: 3);

        float halfRad = 60f * (MathF.PI / 360f);
        float expectedSolidAngle = 2f * MathF.PI * (1f - MathF.Cos(halfRad));
        float spotReflector = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Spot, 100f, lightUnit: 0, outerSpotAngleDeg: 60f, enableSpotReflector: true);
        Assert.Equal(100f / expectedSolidAngle, spotReflector, precision: 3);

        // Pyramid and Box lights match punctual physical units.
        Assert.Equal(80f / (4f * MathF.PI), Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Pyramid, 80f, lightUnit: 0), precision: 3);
        Assert.Equal(45f * 4f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(LightType.Box, 45f, lightUnit: 2, luxAtDistance: 2f), precision: 3);

        // Area (Rectangle), Disc (diameter = 2 * shapeRadius), and Tube surface area conversions.
        Assert.Equal(12f / (2f * 3f), Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Area, 12f, lightUnit: 1, shapeWidth: 2f, shapeHeight: 3f, areaLightShape: 0), precision: 3);
        Assert.Equal(12f / (MathF.PI * 2f * 3f), Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Area, 12f, lightUnit: 0, shapeWidth: 2f, shapeHeight: 3f, areaLightShape: 0), precision: 3);
        Assert.Equal(25f, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Area, 25f, lightUnit: 3, shapeWidth: 2f, shapeHeight: 3f, areaLightShape: 0), precision: 3);
        float discRadius = 1.5f;
        float discDiameter = 2f * discRadius;
        float expectedDiscArea = MathF.PI * (discDiameter * 0.5f) * (discDiameter * 0.5f);
        Assert.Equal(20f / expectedDiscArea, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Disc, 20f, lightUnit: 1, shapeRadius: discRadius, areaLightShape: 2), precision: 3);
        float tubeArea = 2f * MathF.PI * 0.4f * 3f;
        Assert.Equal(30f / tubeArea, Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
            LightType.Tube, 30f, lightUnit: 1, shapeWidth: 3f, shapeRadius: 0.4f, areaLightShape: 1), precision: 3);

        // Planckian curve monotonicity and known Kelvin anchors.
        float[] kelvins = [1667f, 2000f, 3200f, 4500f, 6570f, 10000f, 18000f];
        float prevBlueToRed = -1f;
        for (int i = 0; i < kelvins.Length; i++)
        {
            var rgb = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(kelvins[i]);
            Assert.True(float.IsFinite(rgb.X) && float.IsFinite(rgb.Y) && float.IsFinite(rgb.Z));
            Assert.InRange(MathF.Max(rgb.X, MathF.Max(rgb.Y, rgb.Z)), 0.999f, 1.001f);
            float blueToRed = rgb.Z / MathF.Max(rgb.X, 1e-6f);
            Assert.True(blueToRed > prevBlueToRed, $"Expected B/R ratio to rise monotonically at {kelvins[i]}K ({blueToRed} <= {prevBlueToRed}).");
            prevBlueToRed = blueToRed;
        }

        var warm2000 = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(2000f);
        Assert.True(warm2000.X > warm2000.Y && warm2000.Y > warm2000.Z);
        var d65 = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(6570f);
        Assert.InRange(d65.X, 0.90f, 1.01f);
        Assert.InRange(d65.Y, 0.90f, 1.01f);
        Assert.InRange(d65.Z, 0.90f, 1.01f);
        var cool10000 = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(10000f);
        Assert.True(cool10000.Z > cool10000.Y && cool10000.Y > cool10000.X);

        var clampedLow = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(500f);
        var atFloor = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(1667f);
        Assert.Equal(atFloor, clampedLow);

        var nanSafe = Scene3DLightInfo.CorrelatedColorTemperatureToLinearRgb(float.NaN);
        Assert.Equal(d65, nanSafe);
    }

    [Fact]
    public void HdrpDirectionalBuffers_CullingMask_AndFull32BitRenderingLayerMask_PreserveExactContracts()
    {
        const uint highLayerMask = (1u << 24) | (1u << 5);
        var cookieRect = new NVec4(0.25f, 0.5f, 0.25f, 0.25f);
        var color = new NVec3(2.5f, 1.5f, 0.75f);
        var tint = new NVec3(0.1f, 0.2f, 0.3f);

        // HDRP 10 (244 B)
        var buf244 = new byte[HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp10];
        Assert.Equal(244, buf244.Length);
        HdrpRenderPipelineProvider.WriteDirectionalLightData(
            buf244,
            forwardLH: new NVec3(0f, -1f, 0f),
            linearColorIntensity: color,
            lightLayers: highLayerMask,
            affectDiffuse: true,
            affectSpecular: false,
            shadowIndex: 2,
            shadowTintLinear: tint,
            shadowDimmer: 0.8f,
            penumbraTint: 0.25f,
            shadowMaskChannel: 3,
            cookieMode: 2,
            cookieScaleOffset: cookieRect,
            nonLightMappedOnly: true,
            contactShadowIndex: 5);
        Assert.Equal(highLayerMask, BinaryPrimitives.ReadUInt32LittleEndian(buf244.AsSpan(12)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(buf244.AsSpan(36)));
        Assert.Equal(cookieRect, MemoryMarshal.Read<NVec4>(buf244.AsSpan(40)));
        Assert.Equal(2, BinaryPrimitives.ReadInt32LittleEndian(buf244.AsSpan(68)));
        Assert.Equal(5, BinaryPrimitives.ReadInt32LittleEndian(buf244.AsSpan(84)));
        Assert.Equal(color, MemoryMarshal.Read<NVec3>(buf244.AsSpan(88)));
        Assert.Equal(1u << 5, BinaryPrimitives.ReadUInt32LittleEndian(buf244.AsSpan(100)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(buf244.AsSpan(124)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(buf244.AsSpan(152 + 8)));
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(buf244.AsSpan(156 + 8)));
        Assert.Equal(0.25f, BinaryPrimitives.ReadSingleLittleEndian(buf244.AsSpan(168)));
        Assert.Equal(-1f, BinaryPrimitives.ReadSingleLittleEndian(buf244.AsSpan(176)));

        // HDRP 12-14 (236 B)
        var buf236 = new byte[HdrpRenderPipelineProvider.DirectionalLightDataStride];
        Assert.Equal(236, buf236.Length);
        HdrpRenderPipelineProvider.WriteDirectionalLightData(
            buf236,
            forwardLH: new NVec3(0f, -1f, 0f),
            linearColorIntensity: color,
            lightLayers: highLayerMask,
            affectDiffuse: false,
            affectSpecular: true,
            shadowIndex: 1,
            shadowTintLinear: tint,
            shadowDimmer: 0.9f,
            penumbraTint: 0.4f,
            shadowMaskChannel: 1,
            cookieMode: 1,
            cookieScaleOffset: cookieRect,
            nonLightMappedOnly: true,
            contactShadowIndex: 3);
        Assert.Equal(highLayerMask, BinaryPrimitives.ReadUInt32LittleEndian(buf236.AsSpan(12)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(buf236.AsSpan(36)));
        Assert.Equal(1, BinaryPrimitives.ReadInt32LittleEndian(buf236.AsSpan(68)));
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(buf236.AsSpan(84)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(buf236.AsSpan(124)));
        Assert.Equal(0f, BinaryPrimitives.ReadSingleLittleEndian(buf236.AsSpan(152)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(buf236.AsSpan(156)));
        Assert.Equal(0.4f, BinaryPrimitives.ReadSingleLittleEndian(buf236.AsSpan(160)));
        Assert.Equal(-1f, BinaryPrimitives.ReadSingleLittleEndian(buf236.AsSpan(168)));

        // HDRP 17 (176 B)
        var buf176 = new byte[HdrpRenderPipelineProvider.DirectionalLightDataStrideHdrp17];
        Assert.Equal(176, buf176.Length);
        HdrpRenderPipelineProvider.WriteDirectionalLightData(
            buf176,
            forwardLH: new NVec3(0f, -1f, 0f),
            linearColorIntensity: color,
            lightLayers: highLayerMask,
            affectDiffuse: true,
            affectSpecular: true,
            shadowIndex: 0,
            shadowTintLinear: tint,
            shadowDimmer: 1f,
            penumbraTint: 0.5f,
            shadowMaskChannel: 2,
            cookieMode: 3,
            cookieScaleOffset: cookieRect,
            nonLightMappedOnly: true,
            contactShadowIndex: 7);
        Assert.Equal(highLayerMask, BinaryPrimitives.ReadUInt32LittleEndian(buf176.AsSpan(12)));
        Assert.Equal(3, BinaryPrimitives.ReadInt32LittleEndian(buf176.AsSpan(28)));
        Assert.Equal(cookieRect, MemoryMarshal.Read<NVec4>(buf176.AsSpan(32)));
        Assert.Equal(0, BinaryPrimitives.ReadInt32LittleEndian(buf176.AsSpan(60)));
        Assert.Equal(7, BinaryPrimitives.ReadInt32LittleEndian(buf176.AsSpan(76)));
        Assert.Equal(color, MemoryMarshal.Read<NVec3>(buf176.AsSpan(80)));
        Assert.Equal(1u << 7, BinaryPrimitives.ReadUInt32LittleEndian(buf176.AsSpan(92)));
        Assert.Equal(1f, BinaryPrimitives.ReadSingleLittleEndian(buf176.AsSpan(116)));
        Assert.Equal(NVec4.UnitZ, MemoryMarshal.Read<NVec4>(buf176.AsSpan(128)));
        Assert.Equal(0.5f, BinaryPrimitives.ReadSingleLittleEndian(buf176.AsSpan(160)));
        Assert.Equal(-1f, BinaryPrimitives.ReadSingleLittleEndian(buf176.AsSpan(172)));

        // HDRP ApplyRangeAttenuation == false flag round-trip on Scene3DHdrpLight.
        var noRangeAttenLight = new Scene3DLightInfo(
            "NoAtten", LightType.Point, NVec3.Zero, NVec3.One, 10f, 15f, IsEnabled: true)
        {
            Hdrp = new Scene3DHdrpLight(Radius: 0.1f, FadeDistance: 100f, ApplyRangeAttenuation: false, AffectDiffuse: true, AffectSpecular: true, SpotShape: 0)
        };
        Assert.False(noRangeAttenLight.Hdrp!.Value.ApplyRangeAttenuation);

        // Built-in vertex light packing enforces CullingMask and IsRealtimeContributor without filtering by SRP light layers.
        var matching = new Scene3DLightInfo("Match", LightType.Point, new NVec3(1f, 0f, 0f), new NVec3(0.5f, 1f, 0.25f), 2f, 10f, IsEnabled: true, RenderingLayerMask: 1u << 24)
        {
            CullingMask = 1u << 3
        };
        var wrongLayer = new Scene3DLightInfo("WrongLayer", LightType.Point, new NVec3(0f, 1f, 0f), NVec3.One, 2f, 10f, IsEnabled: true, RenderingLayerMask: 1u << 24)
        {
            CullingMask = 1u << 2
        };
        var differentRenderLayer = new Scene3DLightInfo("DifferentRenderLayer", LightType.Point, new NVec3(0f, 0f, 1f), NVec3.One, 2f, 10f, IsEnabled: true, RenderingLayerMask: 1u << 12)
        {
            CullingMask = 1u << 3
        };
        var bakedExcluded = new Scene3DLightInfo("Baked", LightType.Point, new NVec3(1f, 1f, 0f), NVec3.One, 2f, 10f, IsEnabled: true, Lightmapping: LightBakingOutput.Baked, BakingOutputLightmapType: LightBakingOutput.Baked, IsBaked: true, RenderingLayerMask: uint.MaxValue)
        {
            CullingMask = uint.MaxValue
        };

        var packed = BuiltInRenderPipelineProvider.PackVertexLights(
            [matching, wrongLayer, differentRenderLayer, bakedExcluded],
            worldCenterLH: NVec3.Zero,
            linearColorSpace: true,
            drawLayer: 3,
            drawRenderingLayerMask: 1u << 24);
        Assert.Equal(2, packed.Count);
        Assert.Equal(differentRenderLayer.EffectiveColorLinear.X * 2f, packed.LightColor0.X, precision: 3);
        Assert.Equal(differentRenderLayer.EffectiveColorLinear.Y * 2f, packed.LightColor0.Y, precision: 3);
        Assert.Equal(differentRenderLayer.EffectiveColorLinear.Z * 2f, packed.LightColor0.Z, precision: 3);
        Assert.Equal(matching.EffectiveColorLinear.X * 2f, packed.LightColor1.X, precision: 3);
        Assert.Equal(matching.EffectiveColorLinear.Y * 2f, packed.LightColor1.Y, precision: 3);
        Assert.Equal(matching.EffectiveColorLinear.Z * 2f, packed.LightColor1.Z, precision: 3);
    }

    [Fact]
    public void LightCookies_DynamicAtlasGrowsPastSixteenCookies_AndReusesSlotsInPlace_LiveGpu()
    {
        Assert.True(OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost(), "D3D11 backend is required on Windows.");
        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        const int cookieCount = 20;
        var refs = new Scene3DAssetRef[cookieCount];
        for (int i = 0; i < cookieCount; i++)
        {
            byte v = (byte)(30 + i * 10);
            var tex = CreateSolidRgbaTexture(8, 8, v, (byte)(255 - v), (byte)((i * 37) & 0xFF), 255);
            var cookieRef = new Scene3DAssetRef("cookies.assets", 1000 + i, $"cookie_{i:D2}");
            refs[i] = cookieRef;
            renderer.SetLightCookie(cookieRef, tex);
        }

        // Verify all 20 cookies are retained and resolvable by both EffectiveUniqueId and fallback key.
        for (int i = 0; i < cookieCount; i++)
        {
            Assert.True(renderer.TryGetLightCookieTexture(refs[i], out var gpuTex), $"Cookie {i} missing by EffectiveUniqueId.");
            Assert.True(gpuTex.Image.IsValid);

            var fallbackRef = new Scene3DAssetRef(refs[i].SourceFileName, refs[i].PathId, string.Empty);
            Assert.True(renderer.TryGetLightCookieTexture(fallbackRef, out var fallbackTex), $"Cookie {i} missing by fallback key.");
            Assert.True(fallbackTex.Image.IsValid);
        }

        var flags = BindingFlags.Instance | BindingFlags.NonPublic;
        int gridDim = (int)typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetField("_hdrpCookieGridDim", flags)!.GetValue(renderer)!;
        int nextSlot = (int)typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetField("_hdrpCookieNextSlot", flags)!.GetValue(renderer)!;
        int atlasSize = (int)typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetField("_hdrpCookieAtlasSize", flags)!.GetValue(renderer)!;

        Assert.True(gridDim >= 5, $"Expected cookie atlas grid >= 5 for {cookieCount} cookies, got {gridDim}.");
        Assert.Equal(cookieCount, nextSlot);
        Assert.InRange(atlasSize, gridDim * 16, 16384);

        // Updating an existing cookie reuses its slot in-place.
        var updatedTex = CreateSolidRgbaTexture(8, 8, 250, 200, 150, 255);
        renderer.SetLightCookie(refs[5], updatedTex);
        int nextSlotAfterUpdate = (int)typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetField("_hdrpCookieNextSlot", flags)!.GetValue(renderer)!;
        Assert.Equal(cookieCount, nextSlotAfterUpdate);
    }

    [Fact]
    public void EmissiveResolution_NitsVsEv100_UseEmissiveIntensity_AndEmissiveIsBlackFlag()
    {
        var colorsHdrOnly = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
        {
            ["_EmissiveColor"] = new Color(1f, 0.5f, 0.25f, 1f)
        };
        var colorsLdr = new Dictionary<string, Color>(StringComparer.OrdinalIgnoreCase)
        {
            ["_EmissiveColorLDR"] = new Color(1f, 0.5f, 0.25f, 1f)
        };
        var floatsNits = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            ["_UseEmissiveIntensity"] = 1f,
            ["_EmissiveIntensityUnit"] = 0f,
            ["_EmissiveIntensity"] = 12f
        };
        var floatsEv100 = new Dictionary<string, float>(StringComparer.OrdinalIgnoreCase)
        {
            ["_UseEmissiveIntensity"] = 1f,
            ["_EmissiveIntensityUnit"] = 1f,
            ["_EmissiveIntensity"] = 7f
        };

        // HDRP _EmissiveColor is already stored in HDR units and must not be multiplied again by _EmissiveIntensity.
        var hdrOnlyNits = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            NVec3.Zero, "HDRP/Lit", colorsHdrOnly, floatsNits, keywords: null, hasEmissionTexture: false, lightmapFlags: 1u);
        Assert.Equal(new NVec3(1f, 0.5f, 0.25f), hdrOnlyNits);

        var hdrOnlyEv100 = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            NVec3.Zero, "HDRP/Lit", colorsHdrOnly, floatsEv100, keywords: null, hasEmissionTexture: false, lightmapFlags: 1u);
        Assert.Equal(new NVec3(1f, 0.5f, 0.25f), hdrOnlyEv100);

        var prePopulatedHdr = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            new NVec3(1f, 0.5f, 0.25f), "HDRP/Lit", colorsHdrOnly, floatsNits, keywords: null, hasEmissionTexture: false, lightmapFlags: 1u);
        Assert.Equal(new NVec3(1f, 0.5f, 0.25f), prePopulatedHdr);

        // HDRP _EmissiveColorLDR converts from sRGB to linear and multiplies by _EmissiveIntensity (nits or EV100).
        var expectedLdrLinear = new NVec3(
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(1f),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(0.5f),
            D3D11ShaderPreviewRenderer.SrgbToLinearChannel(0.25f));
        var nits = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            NVec3.Zero, "HDRP/Lit", colorsLdr, floatsNits, keywords: null, hasEmissionTexture: false, lightmapFlags: 1u);
        Assert.Equal(expectedLdrLinear * 12f, nits);

        float evScale = MathF.Pow(2f, 7f - 3f);
        var ev100 = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            NVec3.Zero, "HDRP/Lit", colorsLdr, floatsEv100, keywords: null, hasEmissionTexture: false, lightmapFlags: 1u);
        Assert.Equal(expectedLdrLinear * evScale, ev100);

        // Material.m_LightmapFlags EmissiveIsBlack (4u) zeroes unmapped emission without texture or explicit keyword.
        var zeroed = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            new NVec3(3f, 2f, 1f), "Standard", colorsHdrOnly, floatsNits, keywords: null, hasEmissionTexture: false, lightmapFlags: 4u);
        Assert.Equal(NVec3.Zero, zeroed);

        // Explicit emission texture or keyword overrides EmissiveIsBlack suppression.
        var withTex = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            new NVec3(3f, 2f, 1f), "Standard", colorsHdrOnly, null, keywords: null, hasEmissionTexture: true, lightmapFlags: 4u);
        Assert.Equal(new NVec3(3f, 2f, 1f), withTex);

        var withKeyword = Scene3DSceneBuilder.ResolveEffectiveEmissionColor(
            new NVec3(3f, 2f, 1f), "Standard", colorsHdrOnly, null, new HashSet<string>(["_EMISSION"], StringComparer.OrdinalIgnoreCase), hasEmissionTexture: false, lightmapFlags: 4u);
        Assert.Equal(new NVec3(3f, 2f, 1f), withKeyword);

        // HdrpLitMaterial emissive flag bit layout.
        Assert.Equal(0f, D3D11ShaderPreviewRenderer.SceneRenderer.PackHdrpEmissiveFlags(false, false));
        Assert.Equal(1f, D3D11ShaderPreviewRenderer.SceneRenderer.PackHdrpEmissiveFlags(true, false));
        Assert.Equal(2f, D3D11ShaderPreviewRenderer.SceneRenderer.PackHdrpEmissiveFlags(false, true));
        Assert.Equal(3f, D3D11ShaderPreviewRenderer.SceneRenderer.PackHdrpEmissiveFlags(true, true));
    }

    [Fact]
    public void SceneFrameBuilder_RenderSignature_ChangesForEveryLightingAndGiField()
    {
        var baseLight = new Scene3DLightInfo(
            "Sun", LightType.Directional, NVec3.Normalize(new NVec3(0f, -1f, 0.5f)), NVec3.One, 1.5f, 0f, IsEnabled: true)
        {
            CullingMask = uint.MaxValue,
            CookieRef = Scene3DAssetRef.Empty,
            AreaSize = new NVec2(1f, 1f),
            ShapeRadius = 0.25f,
            LightUnit = 2,
            RenderingLayerMask = 1u
        };
        var baseDraw = new Scene3DShaderDraw(
            ItemIndex: 1, MaterialKey: 1, MeshKey: 1, WorldUnity: NMatrix.Identity, ViewDepth: 5f,
            IsFallbackPbr: true, RenderingLayerMask: 1u, StaticShadowCaster: false,
            HasProbeAnchor: false, ProbeAnchorWorldUnity: NVec3.Zero, DynamicLightmapIndex: -1);

        int Sig(Scene3DLightInfo light, Scene3DShaderDraw draw)
        {
            var lighting = new Scene3DEffectiveLighting(
                NVec3.UnitY, NVec3.One, -NVec3.UnitY, NVec3.Zero, NVec3.Zero, UsingSceneLights: true, "test")
            {
                MainLightInfo = light,
                UseSceneLights = true
            };
            var req = new Scene3DShaderViewRequest(
                ViewRightHanded: NMatrix.Identity,
                ProjectionOpenGl: NMatrix.Identity,
                EyeRightHanded: NVec3.Zero,
                PixelWidth: 64,
                PixelHeight: 64,
                Snapshot: new Scene3DPreviewSnapshot { SceneTitle = "test" },
                Items: [],
                OverrideVersion: 0,
                IsInteractiveQuality: false,
                NearPlane: 0.1f,
                FarPlane: 100f,
                EffectiveLighting: lighting);
            return SceneFrameBuilder.ComputeRenderSignature(req, Scene3DDisplayMode.LitPbr, [draw], Scene3DShaderRenderOptions.UnifiedDefault);
        }

        int baseline = Sig(baseLight, baseDraw);
        Assert.NotEqual(baseline, Sig(baseLight with { CullingMask = 1u << 4 }, baseDraw));
        Assert.NotEqual(baseline, Sig(baseLight with { CookieRef = new Scene3DAssetRef("a.assets", 77, "ck") }, baseDraw));
        Assert.NotEqual(baseline, Sig(baseLight with { AreaSize = new NVec2(4f, 2f) }, baseDraw));
        Assert.NotEqual(baseline, Sig(baseLight with { ShapeRadius = 1.75f }, baseDraw));
        Assert.NotEqual(baseline, Sig(baseLight with { LightUnit = 4 }, baseDraw));
        Assert.NotEqual(baseline, Sig(baseLight with { RenderingLayerMask = 1u << 24 }, baseDraw));
        Assert.NotEqual(baseline, Sig(baseLight, baseDraw with { StaticShadowCaster = true }));
        Assert.NotEqual(baseline, Sig(baseLight, baseDraw with { HasProbeAnchor = true, ProbeAnchorWorldUnity = new NVec3(1f, 2f, 3f) }));
        Assert.NotEqual(baseline, Sig(baseLight, baseDraw with { DynamicLightmapIndex = 2 }));
        Assert.NotEqual(baseline, Sig(baseLight, baseDraw with { RenderingLayerMask = 1u << 24 }));
    }

    [Fact]
    public void AmbientModes_ZeroOneThreeFour_AndGammaLinearSh_ProduceExpectedVectors()
    {
        static float[] MakeConstantProbe(float r, float g, float b)
        {
            var coeffs = new float[SphericalHarmonicsL2.CoefficientCount];
            coeffs[0] = r;
            coeffs[9] = g;
            coeffs[18] = b;
            return coeffs;
        }

        // Mode 0 (Skybox) with authored probe.
        var skyEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 0,
            AmbientIntensity = 1f,
            AmbientProbeSh = MakeConstantProbe(0.8f, 0.4f, 0.2f)
        };
        var sh0 = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(skyEnv, NVec3.Zero, default, useSceneEnvironment: true);
        Assert.True(sh0.ShAr.W > sh0.ShAg.W && sh0.ShAg.W > sh0.ShAb.W);

        // Mode 1 (Trilight) differentiates sky vs ground along +Y vs -Y.
        var trilightEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 1,
            AmbientIntensity = 1f,
            AmbientSkyColor = new NVec3(0.2f, 0.5f, 1.0f),
            AmbientEquatorColor = new NVec3(0.3f, 0.3f, 0.3f),
            AmbientGroundColor = new NVec3(0.8f, 0.2f, 0.05f)
        };
        var sh1 = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(trilightEnv, NVec3.Zero, default, useSceneEnvironment: true);
        var upEval = new NVec3(
            NVec4.Dot(sh1.ShAr, new NVec4(0f, 1f, 0f, 1f)),
            NVec4.Dot(sh1.ShAg, new NVec4(0f, 1f, 0f, 1f)),
            NVec4.Dot(sh1.ShAb, new NVec4(0f, 1f, 0f, 1f)));
        var downEval = new NVec3(
            NVec4.Dot(sh1.ShAr, new NVec4(0f, -1f, 0f, 1f)),
            NVec4.Dot(sh1.ShAg, new NVec4(0f, -1f, 0f, 1f)),
            NVec4.Dot(sh1.ShAb, new NVec4(0f, -1f, 0f, 1f)));
        Assert.True(upEval.Z > downEval.Z);
        Assert.True(downEval.X > upEval.X);

        // Mode 3 (Flat) produces uniform color regardless of normal.
        var flatEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 3,
            AmbientIntensity = 1f,
            AmbientSkyColor = new NVec3(0.5f, 0.5f, 0.5f)
        };
        var sh3 = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(flatEnv, NVec3.Zero, default, useSceneEnvironment: true);
        Assert.Equal(0f, sh3.ShAr.Y, precision: 5);
        Assert.InRange(sh3.ShAr.W, 0.15f, 0.3f);

        // Mode 4 (Custom) with explicitly zeroed probe stays zero rather than synthesizing bright ambient.
        var customZeroEnv = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 4,
            AmbientIntensity = 1f,
            AmbientProbeSh = new float[SphericalHarmonicsL2.CoefficientCount]
        };
        var sh4 = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(customZeroEnv, new NVec3(0.9f, 0.9f, 0.9f), default, useSceneEnvironment: true);
        Assert.Equal(NVec4.Zero, sh4.ShAr);
        Assert.Equal(NVec4.Zero, sh4.ShAg);
        Assert.Equal(NVec4.Zero, sh4.ShAb);

        // Gamma project preserves linear unity_SHAr/g/b without re-encoding to sRGB.
        Assert.True(OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());
        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        var lighting = new Scene3DEffectiveLighting(
            NVec3.UnitY, NVec3.One, -NVec3.UnitY, NVec3.Zero, NVec3.Zero, UsingSceneLights: true, "gamma")
        {
            UseSceneLights = true,
            Environment = skyEnv
        };
        var shLinear = UrpRenderPipelineProvider.ComputeSceneEnvironmentSh(skyEnv, NVec3.Zero, default, useSceneEnvironment: true);
        var valuesGamma = new Dictionary<string, NVec4>(StringComparer.Ordinal);
        var populate = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod(
            "PopulateUnifiedFrameValuesFromNames",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(populate);
        var frameCtxType = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetNestedType("SceneFrameContext", BindingFlags.NonPublic)!;
        var frameCtx = Activator.CreateInstance(frameCtxType)!;
        frameCtxType.GetField("Width")!.SetValue(frameCtx, 64);
        frameCtxType.GetField("Height")!.SetValue(frameCtx, 64);
        frameCtxType.GetField("Near")!.SetValue(frameCtx, 0.1f);
        frameCtxType.GetField("Far")!.SetValue(frameCtx, 100f);
        frameCtxType.GetField("AmbientSh")!.SetValue(frameCtx, shLinear);
        frameCtxType.GetField("SceneLighting")!.SetValue(frameCtx, lighting);
        frameCtxType.GetField("PackedShadows")!.SetValue(frameCtx, UrpRenderPipelineProvider.PackMainLightShadowUniforms(NMatrix.Identity, NVec3.Zero, 0f, 0f, false, 64));
        frameCtxType.GetField("AdditionalShadows")!.SetValue(frameCtx, UrpRenderPipelineProvider.PackAdditionalLightShadowUniforms(0, default, default, default, default, 1, 1));
        populate.Invoke(null, [valuesGamma, Array.Empty<string>(), false, frameCtx]);
        Assert.Equal(shLinear.ShAr, valuesGamma["unity_SHAr"]);
        Assert.Equal(shLinear.ShAg, valuesGamma["unity_SHAg"]);
        Assert.Equal(shLinear.ShAb, valuesGamma["unity_SHAb"]);
    }

    [Fact]
    public void LightProbeField_TetrahedralWalk_HullExtrapolation_SpatialKnn_AndOcclusion()
    {
        NVec3[] positions =
        [
            new(0f, 0f, 0f), // 0
            new(1f, 0f, 0f), // 1
            new(0f, 1f, 0f), // 2
            new(0f, 0f, 1f), // 3
            new(1f, 1f, 1f)  // 4
        ];
        float[] coeffs = new float[positions.Length * SphericalHarmonicsL2.CoefficientCount];
        for (int i = 0; i < positions.Length; i++)
        {
            coeffs[i * 27 + 0] = 1f + i * 0.5f;
            coeffs[i * 27 + 9] = 0.25f * i;
            coeffs[i * 27 + 18] = 0.1f * (i + 1);
        }
        NVec4[] occlusion =
        [
            new(1f, 0.9f, 0.8f, 0.7f),
            new(0.2f, 0.8f, 0.6f, 0.5f),
            new(0.6f, 0.2f, 0.4f, 0.3f),
            new(0.4f, 0.5f, 0.2f, 0.9f),
            new(0.1f, 0.2f, 0.3f, 0.4f)
        ];

        Assert.True(ProbeTetrahedron.TryComputeBarycentricMatrix(positions[0], positions[1], positions[2], positions[3], out var mat0));
        Assert.True(ProbeTetrahedron.TryComputeBarycentricMatrix(positions[4], positions[1], positions[2], positions[3], out var mat1));
        ProbeTetrahedron[] tets =
        [
            new(0, 1, 2, 3, Neighbor0: 1, Neighbor1: -1, Neighbor2: -1, Neighbor3: -1, mat0),
            new(4, 1, 2, 3, Neighbor0: 0, Neighbor1: -1, Neighbor2: -1, Neighbor3: -1, mat1)
        ];
        NVec3[] hullRays =
        [
            NVec3.Normalize(new NVec3(-1f, -1f, -1f)),
            NVec3.Normalize(new NVec3(1f, -1f, -1f)),
            NVec3.Normalize(new NVec3(-1f, 1f, -1f)),
            NVec3.Normalize(new NVec3(-1f, -1f, 1f)),
            NVec3.Normalize(new NVec3(1f, 1f, 1f))
        ];

        var tetField = LightProbeField.FromFlatCoefficients(positions, coeffs, occlusion, tets, hullRays);
        Assert.True(tetField.HasTetrahedralization);
        Assert.True(tetField.HasOcclusion);

        // Start walk inside tetrahedron 0, then walk directly to tetrahedron 1 via neighbor hint.
        int hint = -1;
        var inside0 = tetField.Evaluate(new NVec3(0.2f, 0.2f, 0.2f), ref hint);
        Assert.True(inside0.UsedTetrahedralWalk);
        Assert.False(inside0.UsedHullExtrapolation);
        Assert.Equal(0, inside0.TetraIndex);
        Assert.Equal(0, hint);

        var inside1 = tetField.Evaluate(new NVec3(0.6f, 0.6f, 0.6f), ref hint);
        Assert.True(inside1.UsedTetrahedralWalk);
        Assert.False(inside1.UsedHullExtrapolation);
        Assert.Equal(1, inside1.TetraIndex);
        Assert.Equal(1, hint);
        Assert.NotEqual(inside0.Sh.ShAr.W, inside1.Sh.ShAr.W);
        Assert.InRange(inside1.ProbesOcclusion.X, 0.1f, 0.6f);

        // Outside convex hull triggers hull-ray extrapolation.
        var outside = tetField.Evaluate(new NVec3(-2f, -2f, 0.2f));
        Assert.True(outside.UsedTetrahedralWalk);
        Assert.True(outside.UsedHullExtrapolation);
        Assert.True(float.IsFinite(outside.Sh.ShAr.W));
        Assert.InRange(outside.ProbesOcclusion.X, 0f, 1f);

        // Non-tetrahedralized field uses spatial-hash k-NN IDW fallback.
        var knnField = LightProbeField.FromFlatCoefficients(positions, coeffs, occlusion);
        Assert.False(knnField.HasTetrahedralization);
        var exactAtNode = knnField.Evaluate(positions[2]);
        Assert.False(exactAtNode.UsedTetrahedralWalk);
        Assert.Equal(occlusion[2], exactAtNode.ProbesOcclusion);
        var mid = knnField.Evaluate(new NVec3(0.5f, 0.5f, 0.5f));
        Assert.False(mid.UsedTetrahedralWalk);
        Assert.True(float.IsFinite(mid.Sh.ShAr.W));

        // ConvertProbeOcclusion maps explicit channels 0..3 into RGBA.
        var occObj = new LightProbeOcclusion
        {
            m_Occlusion = [0.2f, 0.4f, 0.6f, 0.8f],
            m_OcclusionMaskChannel = [3, 0, 2, 1]
        };
        var converted = LightProbeField.ConvertProbeOcclusion(occObj);
        Assert.Equal(0.4f, converted.X, precision: 5);
        Assert.Equal(0.8f, converted.Y, precision: 5);
        Assert.Equal(0.6f, converted.Z, precision: 5);
        Assert.Equal(0.2f, converted.W, precision: 5);
    }

    [Fact]
    public void LppvVolumeTexture_ExactUnity4xWidthLayout_AndPerDrawSelection_LiveGpu()
    {
        float[] coefficients =
        [
            0.9f, 0.2f, 0.3f, 0.1f, 0f, 0f, 0f, 0f, 0f,
            0.6f, 0.1f, 0.15f, 0.05f, 0f, 0f, 0f, 0f, 0f,
            0.3f, 0.04f, 0.08f, 0.02f, 0f, 0f, 0f, 0f, 0f
        ];
        var occ = new NVec4(0.8f, 0.6f, 0.4f, 0.2f);
        var source = LightProbeField.FromFlatCoefficients([NVec3.Zero], coefficients, [occ]);

        foreach (bool highPrecision in new[] { false, true })
        {
            var desc = new LppvVolumeDescriptor(
                Origin: NVec3.Zero,
                Size: new NVec3(8f, 4f, 4f),
                WorldToLocal: NMatrix.Identity,
                ResolutionX: 4,
                ResolutionY: 2,
                ResolutionZ: 2,
                TransformToLocal: false,
                HighPrecisionFloat: highPrecision);
            var tex = LightProbeField.BuildLppvVolumeTexture(in desc, source);
            var singular = desc with { TransformToLocal = true, WorldToLocal = default };
            Assert.Throws<InvalidDataException>(() => LightProbeField.BuildLppvVolumeTexture(singular, source));
            Assert.Equal(16, tex.TextureWidth);
            Assert.Equal(2, tex.TextureHeight);
            Assert.Equal(2, tex.TextureDepth);
            int expectedBytes = 16 * 2 * 2 * (highPrecision ? 16 : 8);
            Assert.Equal(expectedBytes, tex.Pixels.Length);
            Assert.True(tex.HasOcclusion);

            var sampled = LightProbeField.SampleLppvL0L1(tex, NVec3.Zero, NVec3.UnitY, out var outOcc);
            Assert.InRange(sampled.X, 0.9f + 0.2f - 0.05f, 0.9f + 0.2f + 0.05f);
            Assert.InRange(sampled.Y, 0.6f + 0.1f - 0.05f, 0.6f + 0.1f + 0.05f);
            Assert.InRange(sampled.Z, 0.3f + 0.04f - 0.05f, 0.3f + 0.04f + 0.05f);
            Assert.InRange(outOcc.X, 0.75f, 0.85f);
            Assert.InRange(outOcc.W, 0.15f, 0.25f);
        }

        // Per-draw LPPV selection prefers explicit LightProbeVolumeOverridePathId, then smallest containing bounds.
        Assert.True(OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());
        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        var large = new Scene3DLightProbeProxyVolumeInfo(
            GameObjectPathId: 100, "scene.assets", BoundingBoxMode: 0,
            Origin: NVec3.Zero, Size: new NVec3(20f, 20f, 20f), WorldToLocal: NMatrix.Identity,
            ProbePositionMode: 0, ResolutionX: 2, ResolutionY: 2, ResolutionZ: 2, RefreshMode: 0, DataFormat: 0);
        var small = new Scene3DLightProbeProxyVolumeInfo(
            GameObjectPathId: 200, "scene.assets", BoundingBoxMode: 0,
            Origin: NVec3.Zero, Size: new NVec3(4f, 4f, 4f), WorldToLocal: NMatrix.Identity,
            ProbePositionMode: 0, ResolutionX: 2, ResolutionY: 2, ResolutionZ: 2, RefreshMode: 0, DataFormat: 1);
        renderer.SetLightProbeField(source);
        renderer.SetLightProbeProxyVolumes([large, small]);

        var ensureMethod = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod("EnsureLppvGpuVolumesBuilt", BindingFlags.Instance | BindingFlags.NonPublic);
        var resolveMethod = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod("ResolveLppvVolumeForDraw", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(ensureMethod);
        Assert.NotNull(resolveMethod);
        using (device.EnterContextScope())
        {
            ensureMethod.Invoke(renderer, null);
        }

        var drawSmallest = new Scene3DShaderDraw(1, 1, 1, NMatrix.Identity, 1f, LightProbeUsage: 2, LightProbeVolumeOverridePathId: 0);
        var pickedSmallest = resolveMethod.Invoke(renderer, [drawSmallest, NVec3.Zero]);
        Assert.NotNull(pickedSmallest);
        Assert.Equal(200L, (long)pickedSmallest.GetType().GetProperty("GameObjectPathId")!.GetValue(pickedSmallest)!);

        var drawOverride = drawSmallest with { LightProbeVolumeOverridePathId = 100 };
        var pickedOverride = resolveMethod.Invoke(renderer, [drawOverride, NVec3.Zero]);
        Assert.NotNull(pickedOverride);
        Assert.Equal(100L, (long)pickedOverride.GetType().GetProperty("GameObjectPathId")!.GetValue(pickedOverride)!);
        var missingOverride = drawSmallest with { LightProbeVolumeOverridePathId = 300 };
        Assert.Null(resolveMethod.Invoke(renderer, [missingOverride, NVec3.Zero]));

        // D3D11_REQ_TEXTURE3D_U_V_OR_W_DIMENSION applies to the packed four-band width.
        const int d3d11MaxTexture3dDimension = 2048;
        var rejected = small with { SourceFileName = "broken.assets", ResolutionX = d3d11MaxTexture3dDimension / 4 + 1 };
        var other = large with { SourceFileName = "other.assets" };
        renderer.SetLightProbeProxyVolumes([rejected, large, other, small]);
        using (device.EnterContextScope())
        {
            ensureMethod.Invoke(renderer, null);
        }
        var sceneDraw = drawOverride with { LightProbeVolumeOverrideSourceFileName = "SCENE.assets" };
        var otherDraw = drawOverride with { LightProbeVolumeOverrideSourceFileName = "other.assets" };
        var unknownDraw = drawOverride with { LightProbeVolumeOverrideSourceFileName = "unknown.assets" };
        var sceneVolume = resolveMethod.Invoke(renderer, [sceneDraw, NVec3.Zero]);
        var otherVolume = resolveMethod.Invoke(renderer, [otherDraw, NVec3.Zero]);
        Assert.NotNull(sceneVolume);
        Assert.NotNull(otherVolume);
        Assert.NotSame(sceneVolume, otherVolume);
        Assert.Null(resolveMethod.Invoke(renderer, [drawOverride, NVec3.Zero]));
        Assert.Null(resolveMethod.Invoke(renderer, [unknownDraw, NVec3.Zero]));

        var smallDraw = sceneDraw with { LightProbeVolumeOverridePathId = 200 };
        var brokenDraw = smallDraw with { LightProbeVolumeOverrideSourceFileName = "broken.assets" };
        var ambiguousDraw = smallDraw with { LightProbeVolumeOverrideSourceFileName = null };
        Assert.Null(resolveMethod.Invoke(renderer, [brokenDraw, NVec3.Zero]));
        Assert.Null(resolveMethod.Invoke(renderer, [ambiguousDraw, NVec3.Zero]));
        Assert.NotNull(resolveMethod.Invoke(renderer, [smallDraw, NVec3.Zero]));
    }

    [Fact]
    public void AdaptiveProbeVolumeParser_ReadsBrickPoolValiditySkyOcclusion_AndUnboundedGridOver32()
    {
        const int gx = 40;
        const int gy = 2;
        const int gz = 1;
        const int total = gx * gy * gz;

        var l0L1Rx = new List<object>(total);
        var l1GL1Ry = new List<object>(total);
        var l1BL1Rz = new List<object>(total);
        var l2_0 = new List<object>(total);
        var l2_1 = new List<object>(total);
        var l2_2 = new List<object>(total);
        var l2_3 = new List<object>(total);
        var validity = new List<object>(total);
        var skyOcc = new List<object>(total);
        var skyDirs = new byte[total];

        for (int i = 0; i < total; i++)
        {
            float v = 0.1f + (i / (float)total);
            l0L1Rx.Add(DictVec4(v, v * 0.8f, v * 0.5f, 0.05f));
            l1GL1Ry.Add(DictVec4(0.02f, 0.03f, 0.04f, 0.01f));
            l1BL1Rz.Add(DictVec4(0.06f, 0.07f, 0.08f, 0.09f));
            l2_0.Add(DictVec4(0.01f, 0.01f, 0.01f, 0.02f));
            l2_1.Add(DictVec4(0.01f, 0.01f, 0.01f, 0.02f));
            l2_2.Add(DictVec4(0.01f, 0.01f, 0.01f, 0.02f));
            l2_3.Add(DictVec4(0.01f, 0.01f, 0.01f, 0.02f));
            validity.Add(i % 2 == 0 ? 1f : 0.25f);
            skyOcc.Add(DictVec4(0.75f, 0.5f, 0.25f, 1f));
            skyDirs[i] = (byte)(i & 0x7F);
        }

        var fields = new OrderedDictionary
        {
            ["m_L0ChunkSize"] = 16,
            ["m_L1ChunkSize"] = 32,
            ["m_L2ChunkSize"] = 64,
            ["m_MinBrickSize"] = 1.0f,
            ["m_CellSizeInBricks"] = 4.0f,
            ["m_Intensity"] = 1.25f,
            ["m_BrickPool"] = new OrderedDictionary
            {
                ["m_PoolDim"] = new OrderedDictionary { ["x"] = gx, ["y"] = gy, ["z"] = gz },
                ["m_L0_L1Rx"] = l0L1Rx,
                ["m_L1G_L1Ry"] = l1GL1Ry,
                ["m_L1B_L1Rz"] = l1BL1Rz,
                ["m_L2_0"] = l2_0,
                ["m_L2_1"] = l2_1,
                ["m_L2_2"] = l2_2,
                ["m_L2_3"] = l2_3,
                ["m_Validity"] = validity,
                ["m_SkyOcclusionDataL0L1"] = skyOcc,
                ["m_SkyShadingDirectionIndices"] = skyDirs
            }
        };

        Assert.True(AdvancedSceneEffectsReader.TryReadUnityApvAssetFromFields(NVec3.Zero, fields, "ProbeVolumeBakingSet", out var apv));
        Assert.NotNull(apv);
        Assert.True(apv.IsOriginallySerialized);
        Assert.Equal("ProbeVolumeBakingSet", apv.SourceAssetKind);
        Assert.Equal(40, apv.GridX);
        Assert.Equal(2, apv.GridY);
        Assert.Equal(1, apv.GridZ);
        Assert.True(apv.HasL2Bands);
        Assert.NotNull(apv.Validity);
        Assert.Equal(total, apv.Validity.Length);
        Assert.Equal(0.25f, apv.Validity[1]);
        Assert.NotNull(apv.SkyOcclusionL0L1);
        Assert.Equal(total, apv.SkyOcclusionL0L1.Length);
        Assert.Equal(1.25f, apv.Intensity);
    }

    [Fact]
    public void DirectBakedDedup_ShadowmaskChannels_DirectionalLightmaps_AndDynamicLightmapContracts()
    {
        var baked = new Scene3DLightInfo(
            "Baked", LightType.Point, NVec3.Zero, NVec3.One, 3f, 10f, IsEnabled: true,
            Lightmapping: LightBakingOutput.Baked, BakingOutputLightmapType: LightBakingOutput.Baked, IsBaked: true);
        var legacyBaked = new Scene3DLightInfo(
            "LegacyBaked", LightType.Spot, NVec3.Zero, NVec3.One, 3f, 10f, IsEnabled: true,
            Lightmapping: LightBakingOutput.Baked, BakingOutputLightmapType: LightBakingOutput.Realtime, IsBaked: false);
        var mixedShadowmask = new Scene3DLightInfo(
            "MixedSM", LightType.Directional, new NVec3(0f, -1f, 0f), NVec3.One, 2f, 0f, IsEnabled: true,
            Lightmapping: LightBakingOutput.Mixed, BakingOutputLightmapType: LightBakingOutput.Mixed,
            MixedLightingMode: 2, OcclusionMaskChannel: 2, IsBaked: true);
        var subtractiveSun = new Scene3DLightInfo(
            "SubSun", LightType.Directional, new NVec3(0f, -1f, 0f), NVec3.One, 2f, 0f, IsEnabled: true,
            Lightmapping: LightBakingOutput.Mixed, BakingOutputLightmapType: LightBakingOutput.Mixed,
            MixedLightingMode: LightBakingOutput.Subtractive, OcclusionMaskChannel: -1, IsBaked: true);

        Assert.False(baked.IsRealtimeContributor);
        Assert.True(legacyBaked.IsRealtimeContributor);
        Assert.True(mixedShadowmask.IsRealtimeContributor);
        Assert.False(mixedShadowmask.IsSubtractive);
        Assert.Equal(NVec4.UnitZ, mixedShadowmask.OcclusionProbeChannels);
        Assert.True(subtractiveSun.IsRealtimeContributor);
        Assert.True(subtractiveSun.IsSubtractive);

        NVec4[] expectedChannels = [NVec4.UnitX, NVec4.UnitY, NVec4.UnitZ, NVec4.UnitW];
        for (int ch = 0; ch < 4; ch++)
        {
            var ml = mixedShadowmask with { OcclusionMaskChannel = ch };
            Assert.Equal(expectedChannels[ch], ml.OcclusionProbeChannels);
        }
        Assert.Equal(NVec4.Zero, (mixedShadowmask with { OcclusionMaskChannel = -1 }).OcclusionProbeChannels);

        // Provenance tracks directional vs non-directional lightmaps and shadowmask accurately.
        var lmRef = new Scene3DAssetRef("lm.assets", 10, "lm0");
        var dirRef = new Scene3DAssetRef("lm.assets", 11, "dir0");
        var smRef = new Scene3DAssetRef("lm.assets", 12, "sm0");
        var entry = new Scene3DLightmapEntry(0, lmRef, dirRef, smRef);

        var envNonDir = new Scene3DEnvironmentInfo { HasRenderSettings = true, LightmapsMode = 0, UseShadowmask = false };
        var provNonDir = Scene3DSceneBuilder.BuildLightingProvenance(envNonDir, [baked, mixedShadowmask], [entry], true, true, false);
        Assert.Equal(Scene3DLightingDataSource.Original, provNonDir.Lightmaps);
        Assert.False(provNonDir.LightmapsDirectional);
        Assert.Equal(Scene3DLightingDataSource.Original, provNonDir.Shadowmask);
        Assert.Equal(Scene3DLightingDataSource.Original, provNonDir.BakedMixedDedup);

        var envDir = new Scene3DEnvironmentInfo { HasRenderSettings = true, LightmapsMode = 1, UseShadowmask = true };
        var provDir = Scene3DSceneBuilder.BuildLightingProvenance(envDir, [subtractiveSun], [entry], true, true, false);
        Assert.True(provDir.LightmapsDirectional);
        Assert.Equal(Scene3DLightingDataSource.Original, provDir.Shadowmask);

        // Dynamic lightmap index and ST survive Scene3DShaderDraw construction intact.
        var drawWithDyn = new Scene3DShaderDraw(
            1, 1, 1, NMatrix.Identity, 3f, LightmapIndex: 0, DynamicLightmapIndex: 2,
            DynamicLightmapScaleOffset: new NVec4(0.5f, 0.5f, 0.25f, 0.25f));
        Assert.Equal(2, drawWithDyn.DynamicLightmapIndex);
        Assert.Equal(new NVec4(0.5f, 0.5f, 0.25f, 0.25f), drawWithDyn.DynamicLightmapScaleOffset);
    }

    [Fact]
    public void ShadowCascadeMath_OneTwoFour_TexelSnap_Crossfade_LargeDistance_AndUnboundedPullback()
    {
        var proj = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.1f, 1000f);
        var viewA = NMatrix.CreateLookAt(new NVec3(0f, 10f, 20f), new NVec3(0f, 0f, 0f), NVec3.UnitY);
        var viewRotated = NMatrix.CreateLookAt(new NVec3(0f, 10f, 20f), new NVec3(12f, 2f, -5f), NVec3.UnitY);
        var lightDir = NVec3.Normalize(new NVec3(-0.4f, 0.8f, 0.45f));

        foreach (int cascadeCount in new[] { 1, 2, 4 })
        {
            var settings = new ShadowCascadeSettings(
                ShadowDistance: 500f,
                CascadeCount: cascadeCount,
                Cascade2Split: 0.25f,
                Cascade4Split: new NVec3(0.067f, 0.2f, 0.467f),
                CascadeBorder: 0.15f,
                ShadowMapSize: 512,
                ReversedZ: true,
                SoftShadows: true,
                ShadowStrength: 1f);

            // Caster pulled 400 units behind camera frustum along light direction.
            var castersMin = new NVec3(-5f, -5f, -5f) + lightDir * 400f;
            var castersMax = new NVec3(5f, 5f, 5f) + lightDir * 400f;

            var resA = ShadowCascadeMath.ComputeCascades(in viewA, in proj, 0.1f, 1000f, lightDir, castersMin, castersMax, in settings);
            var resRot = ShadowCascadeMath.ComputeCascades(in viewRotated, in proj, 0.1f, 1000f, lightDir, castersMin, castersMax, in settings);

            Assert.Equal(cascadeCount, resA.CascadeCount);
            Assert.Equal(500f, resA.EffectiveShadowDistance, precision: 3);
            Assert.True(resA.ShadowFadeScale > 0f);
            Assert.True(resA.ShadowFadeBias < 0f);

            for (int c = 0; c < cascadeCount; c++)
            {
                // Bounding sphere radii are rotation-invariant.
                Assert.Equal(resA.Cascades[c].SphereRadius, resRot.Cascades[c].SphereRadius, precision: 3);
                // Unbounded caster pullback covers distant caster at 400+ units.
                Assert.True(resA.Cascades[c].NearWorldZ >= 400f, $"Cascade {c} NearWorldZ {resA.Cascades[c].NearWorldZ} did not cover caster at 400 units.");
            }

            if (cascadeCount > 1)
            {
                Assert.Equal(0.15f, resA.CascadeBorders.X, precision: 4);
            }

            // Texel snapping: shifting camera by exact integer texels moves OrthoMin by exact integer texels.
            float texel = resA.Cascades[0].WorldTexelSize;
            var shift = resA.Cascades[0].LightBasisX * (texel * 3f) + resA.Cascades[0].LightBasisY * (texel * 2f);
            var viewShifted = NMatrix.CreateLookAt(new NVec3(0f, 10f, 20f) + shift, shift, NVec3.UnitY);
            var resShifted = ShadowCascadeMath.ComputeCascades(in viewShifted, in proj, 0.1f, 1000f, lightDir, castersMin, castersMax, in settings);
            float dx = (resShifted.Cascades[0].OrthoMinX - resA.Cascades[0].OrthoMinX) / texel;
            float dy = (resShifted.Cascades[0].OrthoMinY - resA.Cascades[0].OrthoMinY) / texel;
            Assert.Equal(MathF.Round(dx), dx, precision: 3);
            Assert.Equal(MathF.Round(dy), dy, precision: 3);

            // Pack URP main light shadow uniforms from cascades.
            var packedMain = UrpRenderPipelineProvider.PackMainLightShadowUniforms(in resA, 0.9f, softShadows: true, shadowMapSize: 1024);
            Assert.Equal(cascadeCount, packedMain.CascadeCount);
            Assert.Equal(0.9f, packedMain.ShadowParams.X, precision: 4);
            Assert.Equal(1f, packedMain.ShadowParams.Y, precision: 4);
            Assert.Equal(cascadeCount, packedMain.CascadeAtlasRects.Length);
        }

        // Pack URP additional light shadow uniforms.
        var addPacked = UrpRenderPipelineProvider.PackAdditionalLightShadowUniforms(
            lightCount: 2,
            worldToShadow: [NMatrix.Identity, NMatrix.CreateTranslation(1f, 2f, 3f)],
            atlasSliceIndices: [0, -1],
            shadowStrengths: [0.85f, 1f],
            softShadows: [true, false],
            atlasWidth: 1024,
            atlasHeight: 512,
            shadowDistance: 80f,
            cascadeBorder: 0.1f);
        Assert.Equal(2, addPacked.WorldToShadow.Length);
        Assert.Equal(0.85f, addPacked.ShadowParams[0].X, precision: 4);
        Assert.Equal(0f, addPacked.ShadowParams[0].W);
        Assert.Equal(-1f, addPacked.ShadowParams[1].W);
        Assert.Equal(new NVec4(1f / 1024f, 1f / 512f, 1024f, 512f), addPacked.ShadowmapSize);
        Assert.True(addPacked.ShadowFadeParams.X > 0f);
    }

    [Fact]
    public void AlphaCutoutShadowMetadata_BuiltInUrpHdrp_AndEvictionSafety_LiveD3D11()
    {
        Assert.True(OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());
        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        byte[] vs = CompileHlsl(SimplePassthroughVsHlsl, "main", "vs_4_0");
        byte[] ps = CompileHlsl(SimpleAlphaPsHlsl, "main", "ps_4_0");

        var alphaTex = CreateCheckerAlphaTexture(16, 16) with { AssetCacheKey = "cutout_alpha_tex" };
        var urpPass = new LegacyShaderPreviewPass(
            "URP/Cutout", "Forward", "UniversalForward", ["_ALPHATEST_ON"],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true },
            new ShaderPreviewStage(vs, [new ShaderPreviewBuffer("PerDraw", 0, 64, [new ShaderPreviewParameter("gMvp", 0, 4, 4, true, 1, 0)])], []),
            new ShaderPreviewStage(ps, [], [new ShaderPreviewTextureBinding("_BaseMap", 0, 0, ShaderPreviewTextureDimension.Texture2D)]));
        var urpScene = new ShaderPreviewScene(
            "URP/Cutout",
            ShaderPreviewGeometry.Sphere,
            false,
            [new ShaderPreviewDraw(urpPass, new ShaderPreviewLight(NVec3.UnitZ, NVec3.One))],
            new NVec3(0.1f),
            [new ShaderPreviewLight(NVec3.UnitZ, NVec3.One)],
            new Dictionary<string, NVec4>(StringComparer.Ordinal) { ["_Cutoff"] = new(0.42f, 0f, 0f, 0f) },
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["_BaseMap"] = alphaTex },
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            UniversalPipeline = true,
            LinearColorSpace = true,
            RenderQueue = 2450,
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance
        };

        var hdrpPass = new LegacyShaderPreviewPass(
            "HDRP/Cutout", "Forward", "ForwardOnly", [],
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true },
            new ShaderPreviewStage(vs, [new ShaderPreviewBuffer("PerDraw", 0, 64, [new ShaderPreviewParameter("gMvp", 0, 4, 4, true, 1, 0)])], []),
            new ShaderPreviewStage(ps, [], [new ShaderPreviewTextureBinding("_BaseColorMap", 0, 0, ShaderPreviewTextureDimension.Texture2D)]));
        var hdrpScene = new ShaderPreviewScene(
            "HDRP/Cutout",
            ShaderPreviewGeometry.Sphere,
            false,
            [new ShaderPreviewDraw(hdrpPass, new ShaderPreviewLight(NVec3.UnitZ, NVec3.One))],
            new NVec3(0.1f),
            [new ShaderPreviewLight(NVec3.UnitZ, NVec3.One)],
            new Dictionary<string, NVec4>(StringComparer.Ordinal)
            {
                ["_AlphaCutoffEnable"] = new(1f, 0f, 0f, 0f),
                ["_UseShadowThreshold"] = new(1f, 0f, 0f, 0f),
                ["_AlphaCutoffShadow"] = new(0.68f, 0f, 0f, 0f)
            },
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal) { ["_BaseColorMap"] = alphaTex },
            [],
            BuiltInLightingPass.None,
            null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            LinearColorSpace = true,
            RenderQueue = 2450,
            PipelineKind = RenderPipelineKind.Hdrp,
            PipelineProvider = HdrpRenderPipelineProvider.Instance
        };

        renderer.AddMaterial(10, urpScene);
        renderer.AddMaterial(11, hdrpScene);

        var tryGetMat = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod("TryGetMaterial", BindingFlags.Instance | BindingFlags.NonPublic)!;
        object?[] argsUrp = [10, null];
        Assert.True((bool)tryGetMat.Invoke(renderer, argsUrp)!);
        var urpMat = argsUrp[1]!;
        Assert.True((bool)urpMat.GetType().GetProperty("HasAlphaTestShadowFallback")!.GetValue(urpMat)!);
        Assert.Equal("_BaseMap", (string?)urpMat.GetType().GetProperty("AlphaTestShadowTextureName")!.GetValue(urpMat));
        Assert.Equal(0.42f, (float)urpMat.GetType().GetProperty("AlphaTestShadowCutoff")!.GetValue(urpMat)!, precision: 3);

        object?[] argsHdrp = [11, null];
        Assert.True((bool)tryGetMat.Invoke(renderer, argsHdrp)!);
        var hdrpMat = argsHdrp[1]!;
        Assert.True((bool)hdrpMat.GetType().GetProperty("HasAlphaTestShadowFallback")!.GetValue(hdrpMat)!);
        Assert.Equal("_BaseColorMap", (string?)hdrpMat.GetType().GetProperty("AlphaTestShadowTextureName")!.GetValue(hdrpMat));
        Assert.Equal(0.68f, (float)hdrpMat.GetType().GetProperty("AlphaTestShadowCutoff")!.GetValue(hdrpMat)!, precision: 3);

        ulong revBefore = (ulong)urpMat.GetType().GetProperty("ShadowRevision")!.GetValue(urpMat)!;
        var evictedList = new List<int>();
        var evicted = renderer.EvictDistantResources(new HashSet<int>(), new HashSet<int>(), targetBytesToFree: long.MaxValue, evictedMaterialKeysOut: evictedList);
        Assert.True(evicted.EvictedTextures >= 1);

        ulong revAfter = (ulong)urpMat.GetType().GetProperty("ShadowRevision")!.GetValue(urpMat)!;
        bool isEvicted = (bool)urpMat.GetType().GetProperty("AlphaTestShadowMapEvicted")!.GetValue(urpMat)!;
        Assert.True(isEvicted);
        Assert.True(revAfter > revBefore);

        // Rendering with an evicted cutout map must not cast a solid-white opaque shadow across the ground plane.
        var (groundVerts, groundIdx) = CreateQuadMesh(8f, 8f);
        var (cardVerts, cardIdx) = CreateQuadMesh(2f, 2f);
        renderer.AddMesh(1, groundVerts, groundIdx);
        renderer.AddMesh(2, cardVerts, cardIdx);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new NVec4(0.8f, 0.8f, 0.8f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), Metallic: 0f, Smoothness: 0.2f));
        var groundDraw = new Scene3DShaderDraw(1, 1, 1, NMatrix.Identity, 6f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1);
        var evictedCaster = new Scene3DShaderDraw(2, 10, 2, NMatrix.CreateTranslation(0f, 2f, 0f), 4f, IsFallbackPbr: false, CastShadows: 1, ReceiveShadows: 0, ShadowPassOnly: true);

        var (view, proj, eye) = CreateTopDownCamera(height: 10f, halfOrtho: 5f);
        var lighting = CreateLitDirectionalRig(cascadeCount: 1, shadowDistance: 60f);
        var frameWithEvicted = renderer.Render([groundDraw, evictedCaster], view, proj, eye, 128, 128, 0f, CancellationToken.None, Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);
        var frameGroundOnly = renderer.Render([groundDraw], view, proj, eye, 128, 128, 0f, CancellationToken.None, Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 100f);
        float centerEvicted = SampleLuminance(frameWithEvicted.RgbaPixels, 128, 64, 64);
        float centerBaseline = SampleLuminance(frameGroundOnly.RgbaPixels, 128, 64, 64);
        Assert.InRange(MathF.Abs(centerEvicted - centerBaseline), 0f, 8f);
    }

    [Fact]
    public void LitScene_Csm4_LocalShadows_Cutout_Emissive_Cookie_LightProbes_Lppv_CrossBackendParity()
    {
        var backends = new List<(string Name, IShaderPreviewDevice Device)>();
        try
        {
            Assert.True(OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost(), "D3D11 must be available on Windows.");
            backends.Add(("D3D11", new D3D11PreviewDevice()));

            backends.Add(("Vulkan", new VulkanPreviewDevice(new VulkanContextOptions(ForceSoftware: false))));
            backends.Add(("OpenGL", new OpenGlPreviewDevice()));
            string? captureDir = Environment.GetEnvironmentVariable("AS_CAPTURE_LIGHTING_DIR");
            var renders = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            const int w = 160;
            const int h = 128;

            foreach (var (name, device) in backends)
            {
                using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
                var (draws, view, proj, eye, lighting) = BuildComplexLitScene(renderer);
                var frame = renderer.Render(
                    draws, view, proj, eye, w, h, 0f, CancellationToken.None,
                    Scene3DShaderRenderOptions.UnifiedDefault, lighting, 0.1f, 200f);

                Assert.Equal(w * h * 4, frame.RgbaPixels.Length);
                if (!string.IsNullOrWhiteSpace(captureDir))
                {
                    VisualPngCodec.SaveRgba8(Path.Combine(captureDir, $"{name}.png"), new VisualImageBuffer(w, h, frame.RgbaPixels));
                }
                double avgLum = ComputeAverageLuminance(frame.RgbaPixels);
                Assert.True(avgLum > 12.0 && avgLum < 245.0, $"[{name}] Degenerate render luminance: {avgLum:F2}");

                // Lit ground pixel vs shadowed region under pillar must show clear shadow darkening.
                float litLum = SampleLuminance(frame.RgbaPixels, w, 24, 96);
                float shadowedLum = SampleLuminance(frame.RgbaPixels, w, 80, 68);
                _output.WriteLine($"[{name}] avg={avgLum:F2}, lit={litLum:F2}, shadowed={shadowedLum:F2}, shadowDraws={renderer.LastFrameDirShadowDrawCount}");
                Assert.True(litLum - shadowedLum > 8.0f,
                    $"[{name}] Expected measurable shadow contrast between lit ({litLum:F2}) and shadowed ({shadowedLum:F2}) ground.");

                renders[name] = frame.RgbaPixels;
            }

            if (renders.TryGetValue("D3D11", out var d3dPx))
            {
                foreach (var kv in renders)
                {
                    if (kv.Key == "D3D11") continue;
                    double mae = ComputeMae(d3dPx, kv.Value);
                    _output.WriteLine($"Parity D3D11 vs {kv.Key}: MAE={mae:F2}");
                    Assert.True(mae < 28.0, $"Cross-backend parity MAE too high between D3D11 and {kv.Key}: {mae:F2}");
                }
            }
        }
        finally
        {
            foreach (var (_, device) in backends)
            {
                device.Dispose();
            }
        }
    }

    [Fact]
    public void ShadowCache_DynamicCubeUpdates_StaticCacheReused_AndMovedStaticClearsGhost_LiveD3D11()
    {
        Assert.True(OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());
        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        var (groundVerts, groundIdx) = CreateQuadMesh(12f, 12f);
        var (cubeVerts, cubeIdx) = CreateBoxMesh(1f, 1f, 1f);
        var (pillarVerts, pillarIdx) = CreateBoxMesh(0.8f, 3f, 0.8f);
        renderer.AddMesh(1, groundVerts, groundIdx);
        renderer.AddMesh(2, cubeVerts, cubeIdx);
        renderer.AddMesh(3, pillarVerts, pillarIdx);

        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new NVec4(0.85f, 0.85f, 0.85f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), Metallic: 0f, Smoothness: 0.1f));
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new NVec4(0.25f, 0.5f, 0.9f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), Metallic: 0f, Smoothness: 0.2f));
        renderer.SetFallbackMaterial(3, new FallbackPbrMaterialData(new NVec4(0.75f, 0.35f, 0.2f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), Metallic: 0f, Smoothness: 0.2f));

        // Top-down camera with overhead sun slightly slanted toward -X so shadows fall clearly right next to casters.
        var (view, proj, eye) = CreateTopDownCamera(height: 11f, halfOrtho: 5.5f);
        var lighting = CreateLitDirectionalRig(
            cascadeCount: 1, shadowDistance: 60f,
            sunDirectionRH: NVec3.Normalize(new NVec3(-0.35f, -0.9f, 0f)));

        var ground = new Scene3DShaderDraw(1, 1, 1, NMatrix.Identity, 11f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1, StaticShadowCaster: true);
        var pillar = new Scene3DShaderDraw(2, 3, 3, NMatrix.CreateTranslation(0f, 1.5f, -2.0f), 9.5f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1, StaticShadowCaster: true);
        var cubeAtLeft = new Scene3DShaderDraw(3, 2, 2, NMatrix.CreateTranslation(-2.0f, 1.0f, 1.5f), 10f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1, StaticShadowCaster: false);

        const int size = 192;
        var opts = Scene3DShaderRenderOptions.UnifiedDefault;

        // Initial render populates static shadow map cache.
        var frame1 = renderer.Render([ground, pillar, cubeAtLeft], view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, 0.1f, 100f);
        Assert.False(renderer.LastFrameDirShadowCacheHit);
        int drawCountInitial = renderer.LastFrameDirShadowDrawCount;
        Assert.True(drawCountInitial >= 2);

        // Move ONLY dynamic cube from x=-2.0 to x=+2.0.
        var cubeAtRight = cubeAtLeft with { WorldUnity = NMatrix.CreateTranslation(2.0f, 1.0f, 1.5f) };
        var frame2 = renderer.Render([ground, pillar, cubeAtRight], view, proj, eye, size, size, 0.016f, CancellationToken.None, opts, lighting, 0.1f, 100f);
        // Second render classifies the cube as dynamic and rebuilds the static backup; third render hits the static backup cleanly.
        var cubeAtRightAgain = cubeAtLeft with { WorldUnity = NMatrix.CreateTranslation(2.5f, 1.0f, 1.5f) };
        var frame2b = renderer.Render([ground, pillar, cubeAtRightAgain], view, proj, eye, size, size, 0.032f, CancellationToken.None, opts, lighting, 0.1f, 100f);
        Assert.True(renderer.LastFrameDirShadowCacheHit, "Expected static shadow cache reuse when only a dynamic caster moves.");
        Assert.True(renderer.LastFrameDirShadowDrawCount < drawCountInitial,
            $"Expected only dynamic casters to re-render ({renderer.LastFrameDirShadowDrawCount} vs initial {drawCountInitial}).");

        // Compare whole left vs right ground bands around the dynamic cube's Z row (z = +1.5).
        double leftDiff = RegionAverageDiff(frame1.RgbaPixels, frame2.RgbaPixels, size, size, 10, 80, 92, 165);
        double rightDiff = RegionAverageDiff(frame1.RgbaPixels, frame2b.RgbaPixels, size, size, 100, 80, 182, 165);
        _output.WriteLine($"ShadowCache dynamic cube move diffs: left={leftDiff:F2}, right={rightDiff:F2}, drawInit={drawCountInitial}, drawCached={renderer.LastFrameDirShadowDrawCount}");
        Assert.True(leftDiff > 2.0, $"Expected left region to change when dynamic cube moved away (diff={leftDiff:F2}).");
        Assert.True(rightDiff > 2.0, $"Expected right region to change when dynamic cube moved in (diff={rightDiff:F2}).");

        // Move the formerly static pillar to x=+2.5, z=-2.0; static shadow cache must invalidate and old shadow must vanish.
        var pillarMoved = pillar with { WorldUnity = NMatrix.CreateTranslation(2.5f, 1.5f, -2.0f) };
        var frame3 = renderer.Render([ground, pillarMoved, cubeAtRightAgain], view, proj, eye, size, size, 0.048f, CancellationToken.None, opts, lighting, 0.1f, 100f);
        Assert.False(renderer.LastFrameDirShadowCacheHit, "Expected static shadow cache invalidation when static pillar moved.");

        var pillarMovedGroundCheck = renderer.Render([ground, cubeAtRightAgain], view, proj, eye, size, size, 0.064f, CancellationToken.None, opts, lighting, 0.1f, 100f);
        // Old pillar shadow area near x=-0.5, z=-2.0 should now match ground without pillar (no ghost shadow).
        double oldPillarSpotDiff = RegionAverageDiff(frame3.RgbaPixels, pillarMovedGroundCheck.RgbaPixels, size, size, 78, 52, 102, 74);
        Assert.True(oldPillarSpotDiff < 6.0, $"Expected old static pillar shadow to disappear cleanly without ghosting (diff={oldPillarSpotDiff:F2}).");
    }

    [Fact]
    public void ProvenanceDiagnostics_DistinguishOriginalApproximatedAndFallbackRig()
    {
        // useSceneLights == true with no valid directional light reports UsingSceneLights == false.
        var noSun = Scene3DSceneBuilder.ComputeEffectiveLighting([], useSceneLights: true);
        Assert.False(noSun.UsingSceneLights);

        var fallbackProv = Scene3DSceneBuilder.BuildLightingProvenance(
            environment: null, sceneLights: [], lightmaps: null, useSceneLights: true, usingSceneLights: false, studioSunSubstituted: true);
        Assert.Equal(Scene3DLightingDataSource.SynthesizedFallback, fallbackProv.DirectLights);
        Assert.True(fallbackProv.StudioSunSubstituted);
        Assert.Equal(Scene3DLightingDataSource.SynthesizedFallback, fallbackProv.AmbientSh);
        Assert.Equal(Scene3DLightingDataSource.SynthesizedFallback, fallbackProv.ShadowSettings);

        var fallbackTrace = RendererPipelineTracer.CaptureSceneTrace(
            ShaderPreviewBackendKind.Direct3D11, "TestGPU", false,
            noSun with { Provenance = fallbackProv },
            Scene3DShaderRenderOptions.UnifiedDefault);
        var fallbackLightStage = fallbackTrace.Stages.First(s => s.Stage == RendererPipelineStageKind.Lighting);
        Assert.Contains(fallbackLightStage.KnownDivergences, d => d.Contains("SynthesizedFallback", StringComparison.OrdinalIgnoreCase) || d.Contains("studio", StringComparison.OrdinalIgnoreCase));

        // Fully authored lighting/GI/shadow scene reports Original across all present sources.
        var sun = new Scene3DLightInfo("Sun", LightType.Directional, new NVec3(0f, -1f, 0f), NVec3.One, 2f, 0f, IsEnabled: true)
        {
            CookieRef = new Scene3DAssetRef("a.assets", 5, "cookie")
        };
        var area = new Scene3DLightInfo("Panel", LightType.Area, NVec3.Zero, NVec3.One, 5f, 10f, IsEnabled: true)
        {
            Hdrp = new Scene3DHdrpLight(0.1f, 100f, true, true, true, 0)
        };
        var env = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientProbeSh = new float[SphericalHarmonicsL2.CoefficientCount],
            LightProbesAsset = new Scene3DAssetRef("a.assets", 6, "probes"),
            LightProbeProxyVolumes = [new Scene3DLightProbeProxyVolumeInfo(7, "a.assets", 0, NVec3.Zero, NVec3.One, NMatrix.Identity, 0, 2, 2, 2, 0, 0)],
            AdaptiveProbeVolumeAsset = new Scene3DAssetRef("a.assets", 8, "apv"),
            LightmapsMode = 1,
            UseShadowmask = true,
            ShadowSettings = new Scene3DShadowSettingsInfo(120f, 4, 0.25f, new NVec3(0.067f, 0.2f, 0.467f), 0.1f, 2048, 1024, true, 2, 1, IsOriginalData: true)
        };
        var lm = new Scene3DLightmapEntry(0, new Scene3DAssetRef("a.assets", 9, "lm"), new Scene3DAssetRef("a.assets", 10, "dir"), new Scene3DAssetRef("a.assets", 11, "sm"));
        var origProv = Scene3DSceneBuilder.BuildLightingProvenance(env, [sun, area], [lm], true, true, false);
        Assert.Equal(Scene3DLightingDataSource.Original, origProv.DirectLights);
        Assert.True(origProv.HasApproximatedNonPunctualLights);
        Assert.Equal(Scene3DLightingDataSource.Original, origProv.Cookies);
        Assert.Equal(Scene3DLightingDataSource.Original, origProv.AmbientSh);
        Assert.Equal(Scene3DLightingDataSource.Original, origProv.LightProbes);
        Assert.Equal(Scene3DLightingDataSource.Original, origProv.LightProbeProxyVolumes);
        Assert.Equal(Scene3DLightingDataSource.Original, origProv.AdaptiveProbeVolumes);
        Assert.Equal(Scene3DLightingDataSource.Original, origProv.Lightmaps);
        Assert.True(origProv.LightmapsDirectional);
        Assert.Equal(Scene3DLightingDataSource.Original, origProv.Shadowmask);
        Assert.Equal(Scene3DLightingDataSource.Original, origProv.ShadowSettings);
    }

    [Theory]
    [InlineData("5.3.1p2", Quality5_3Hash, 0, false, false, false)]
    [InlineData("5.6.7f1", Quality5_6To2018_1Hash, 0, false, false, false)]
    [InlineData("2018.2.21f1", Quality2018_2Hash, 0, false, false, false)]
    [InlineData("2018.4.36f1", Quality2018_4Hash, 0, false, false, false)]
    [InlineData("2019.2.21f1", Quality2019_2Hash, 0, false, false, false)]
    [InlineData("2020.3.48f1", Quality2020Hash, 0, false, false, false)]
    [InlineData("2021.3.20f1", Quality2021Hash, 0, false, false, false)]
    [InlineData("2021.3.34f5", Quality2021_3VariantHash, 0, false, false, false)]
    [InlineData("2022.3.20f1", Quality2022Hash, 0, false, false, false)]
    [InlineData("2022.3.20f1", Quality2022Hash, 3, false, false, false)]
    [InlineData("2023.2.20f1", QualityAdaptiveVsyncHash, 2, true, false, false)]
    [InlineData("6000.3.6f1", QualityMeshLodThresholdHash, 1, true, true, false)]
    [InlineData("6000.7.0f1", "11111111111111111111111111111111", 1, true, true, false)]
    [InlineData("7000.0.1f1", "22222222222222222222222222222222", 2, true, true, false)]
    public void QualitySettings_SyntheticBinaryRoundTrip_AllVersionsAndPlatforms(
        string unityVersion,
        string hashHex,
        int mipLimitGroupCount,
        bool hasAdaptiveVsync,
        bool hasMeshLodThreshold,
        bool isLegacyFlagUnused)
    {
        _ = isLegacyFlagUnused;
        bool hasCrp = !unityVersion.StartsWith("5.", StringComparison.Ordinal)
            && !unityVersion.StartsWith("2018.", StringComparison.Ordinal)
            && !unityVersion.StartsWith("2019.2", StringComparison.Ordinal);
        bool hasMipGroups = unityVersion.StartsWith("2022.", StringComparison.Ordinal)
            || unityVersion.StartsWith("2023.", StringComparison.Ordinal)
            || unityVersion.StartsWith("6000.", StringComparison.Ordinal)
            || unityVersion.StartsWith("7000.", StringComparison.Ordinal);

        byte[] payload = BuildQualitySettingsBinary(unityVersion, hashHex, mipLimitGroupCount, hasAdaptiveVsync, hasMeshLodThreshold, hasCrp, hasMipGroups);
        using var reader = CreateStrippedObjectReader(payload, ClassIDType.QualitySettings, hashHex, unityVersion, BuildTarget.StandaloneWindows64);
        var qs = new QualitySettings(reader);

        Assert.False(qs.IsTruncated);
        Assert.Equal(2, qs.m_QualitySettings.Length);
        Assert.Equal(1, qs.m_CurrentQuality);
        Assert.Equal("Low", qs.m_QualitySettings[0].name);
        Assert.Equal("Ultra", qs.m_QualitySettings[1].name);
        Assert.Equal(4, qs.m_QualitySettings[1].shadowCascades);
        Assert.Equal(140f, qs.m_QualitySettings[1].shadowDistance, precision: 3);
        Assert.Equal(4, qs.m_QualitySettings[1].antiAliasing);
        Assert.Equal(1.75f, qs.m_QualitySettings[1].lodBias, precision: 3);
        if (hasCrp)
        {
            Assert.NotNull(qs.m_QualitySettings[1].customRenderPipeline);
            Assert.Equal(500L, qs.m_QualitySettings[1].customRenderPipeline!.m_PathID);
        }

        // Verify desktop, mobile, console, tvOS, and WSA platform resolution keys.
        Assert.Equal(0, qs.ResolveActiveQualityIndex(BuildTarget.Android));
        Assert.Equal(0, qs.ResolveActiveQualityIndex(BuildTarget.iOS));
        Assert.Equal(0, qs.ResolveActiveQualityIndex(BuildTarget.tvOS));
        Assert.Equal(0, qs.ResolveActiveQualityIndex(BuildTarget.WSAPlayer));
        Assert.Equal(0, qs.ResolveActiveQualityIndex(BuildTarget.Switch));
        Assert.Equal(1, qs.ResolveActiveQualityIndex(BuildTarget.StandaloneWindows64));
        Assert.Equal(1, qs.ResolveActiveQualityIndex(BuildTarget.StandaloneOSX));
        Assert.Equal(1, qs.ResolveActiveQualityIndex(BuildTarget.StandaloneLinux64));
        Assert.Equal(1, qs.ResolveActiveQualityIndex(BuildTarget.PS4));
        Assert.Equal(1, qs.ResolveActiveQualityIndex(BuildTarget.PS5));
        Assert.Equal(1, qs.ResolveActiveQualityIndex(BuildTarget.XboxOne));
        Assert.Equal(1, qs.ResolveActiveQualityIndex(BuildTarget.GameCoreXboxSeries));
    }

    [Fact]
    public void PlayerRenderPipelineSettings_GraphicsHashes_UnseenFallback_AndReadActivePipelineFallback()
    {
        // Graphics2022AltHash (6000.1-6000.3+): skip(8) after tiers, direct m_CurrentRenderPipelineGlobalSettings PPtr.
        byte[] g6000Alt = BuildBytes(w =>
        {
            w.Write(new byte[7 * 16]); // 7 built-in shader settings
            w.Write(0);                // m_VideoShadersIncludeMode
            w.Write(0);                // m_AlwaysIncludedShaders (count = 0)
            w.Write(0);                // m_PreloadedShaders (count = 0)
            w.Write(0);                // m_PreloadShadersBatchTimeLimit
            WritePPtr(w, 0, 0);        // m_SpritesDefaultMaterial
            WritePPtr(w, 0, 777L);     // m_CustomRenderPipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sort + 3 tier structs
            w.Write(0);                // platform tier overrides count = 0
            w.Write(new byte[8]);      // aligned flags before global settings PPtr
            WritePPtr(w, 0, 888L);     // m_CurrentRenderPipelineGlobalSettings
        });

        using (var manager = new AssetsManager())
        {
            var sf = LoadSerializedFileBytes(manager, "globalgamemanagers", BuildStrippedSerializedFile(
                "6000.3.6f1", BuildTarget.StandaloneWindows64,
                [(ClassIDType.GraphicsSettings, Graphics2022AltHash, -1)],
                [(1L, 0, g6000Alt)],
                ["globalgamemanagers.assets"]));

            var active = PlayerRenderPipelineSettings.ReadActivePipeline(sf, manager.TypeTreeStore, BuildTarget.StandaloneWindows64);
            Assert.NotNull(active);
            Assert.Equal(777L, active.m_PathID);
        }

        // ReadActivePipeline falls back to GraphicsSettings when QualitySettings provenance is Default.
        byte[] g2021Var = BuildBytes(w =>
        {
            w.Write(new byte[8 * 16]); // 8 built-in shader settings
            w.Write(0);                // m_VideoShadersIncludeMode
            w.Write(0);                // m_AlwaysIncludedShaders (count = 0)
            w.Write(0);                // m_PreloadedShaders (count = 0)
            w.Write(new byte[8]);      // extra 4B + preloading time limit
            WritePPtr(w, 0, 0);        // m_SpritesDefaultMaterial
            WritePPtr(w, 0, 612L);     // m_CustomRenderPipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sort + 3 tier structs
            w.Write(0);                // platform tier overrides count = 0
            w.Write(new byte[12]);     // post-tiers tail
        });
        using (var manager = new AssetsManager())
        {
            var sf = LoadSerializedFileBytes(manager, "globalgamemanagers", BuildStrippedSerializedFile(
                "2021.3.34f5", BuildTarget.StandaloneWindows64,
                [(ClassIDType.GraphicsSettings, Graphics2021_3VariantHash, -1)],
                [(1L, 0, g2021Var)],
                ["globalgamemanagers.assets"]));

            var qSnap = PlayerRenderPipelineSettings.ReadQualitySettingsSnapshot(sf, manager.TypeTreeStore, BuildTarget.StandaloneWindows64);
            Assert.Equal(SettingProvenance.Default, qSnap.Provenance);
            var active = PlayerRenderPipelineSettings.ReadActivePipeline(sf, manager.TypeTreeStore, BuildTarget.StandaloneWindows64);
            Assert.NotNull(active);
        }

        // Valid-length legacy 2017.4 and 2023.2 layouts + unseen-hash structural fallback (zero throw).
        byte[] g2017 = BuildBytes(w =>
        {
            w.Write(new byte[8 * 16]);      // 8 built-in shaders
            w.Write(0); w.Write(0);         // always included, preloaded
            WritePPtr(w, 0, 0);             // sprites default material
            WritePPtr(w, 0, 444L);          // m_CustomRenderPipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sort + 3 tier structs
            w.Write(0);                     // platform tier count = 0
        });
        byte[] g2023_2 = BuildBytes(w =>
        {
            w.Write(new byte[7 * 16]);      // 7 built-in shaders
            w.Write(0);                     // videoShadersIncludeMode
            w.Write(0); w.Write(0); w.Write(0); // always included, preloaded, preload time limit
            WritePPtr(w, 0, 0);             // sprites default material
            WritePPtr(w, 0, 555L);          // m_CustomRenderPipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sort + 3 tier structs
            w.Write(0);                     // platform tier count = 0
            w.Write(new byte[12]);          // aligned flags before map/ptr
            w.Write(0);                     // empty map
        });
        byte[] gUnseen = g2023_2;

        using (var manager = new AssetsManager())
        {
            var sf = LoadSerializedFileBytes(manager, "globalgamemanagers", BuildStrippedSerializedFile(
                "2017.4.40f1", BuildTarget.StandaloneWindows64,
                [(ClassIDType.GraphicsSettings, Graphics2018Hash, -1)],
                [(1L, 0, g2017)],
                ["globalgamemanagers.assets"]));
            var snap = PlayerRenderPipelineSettings.ReadGraphicsSettingsSnapshot(sf, manager.TypeTreeStore);
            Assert.Equal(444L, snap.CustomRenderPipeline!.m_PathID);
        }
        using (var manager = new AssetsManager())
        {
            var sf = LoadSerializedFileBytes(manager, "globalgamemanagers", BuildStrippedSerializedFile(
                "2023.2.20f1", BuildTarget.StandaloneWindows64,
                [(ClassIDType.GraphicsSettings, Graphics2023_2Hash, -1)],
                [(1L, 0, g2023_2)],
                ["globalgamemanagers.assets"]));
            var snap = PlayerRenderPipelineSettings.ReadGraphicsSettingsSnapshot(sf, manager.TypeTreeStore);
            Assert.Equal(555L, snap.CustomRenderPipeline!.m_PathID);
        }
        using (var manager = new AssetsManager())
        {
            var sf = LoadSerializedFileBytes(manager, "globalgamemanagers", BuildStrippedSerializedFile(
                "7000.0.1f1", BuildTarget.StandaloneWindows64,
                [(ClassIDType.GraphicsSettings, "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA", -1)],
                [(1L, 0, gUnseen)],
                ["globalgamemanagers.assets"]));
            var ex = Record.Exception(() => PlayerRenderPipelineSettings.ReadGraphicsSettingsSnapshot(sf, manager.TypeTreeStore));
            Assert.Null(ex);
        }
    }

    [Theory]
    [InlineData(2018, 4, 36, 4, true, "4")]
    [InlineData(2019, 1, 14, 5, true, "5")]
    [InlineData(2019, 2, 21, 6, true, "6")]
    [InlineData(2019, 4, 41, 4, false, "7")]
    [InlineData(2020, 1, 17, 5, false, "8")]
    [InlineData(2020, 3, 48, 6, false, "10")]
    [InlineData(2021, 3, 45, 7, false, "12")]
    [InlineData(2022, 1, 24, 9, false, "13")]
    [InlineData(2022, 3, 50, 10, false, "14")]
    [InlineData(2023, 1, 20, 11, false, "15")]
    [InlineData(2023, 2, 20, 11, false, "16")]
    [InlineData(6000, 0, 20, 12, false, "17")]
    [InlineData(6000, 3, 6, 12, false, "17.3")]
    [InlineData(6000, 5, 0, 12, false, "17.5")]
    [InlineData(6000, 7, 0, 12, false, "17.7")]
    [InlineData(7000, 0, 1, 16, false, "18.0")]
    public void UrpCameraColorReader_ResolvesEveryLwrpAndUrpGeneration(
        int major, int minor, int build, int assetVersion, bool isLwrp, string expectedGen)
    {
        using var manager = new AssetsManager();
        var sf = CreateUnpackedSerializedFile(manager, "level0", major, minor, build);
        typeof(SerializedFile).GetField("m_EnableTypeTree", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(sf, true);
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        string ns = isLwrp ? PlayerRenderPipelineSettings.LwrpNamespace : PlayerRenderPipelineSettings.UniversalNamespace;
        string cls = isLwrp ? "LightweightRenderPipelineAsset" : "UniversalRenderPipelineAsset";
        string asm = isLwrp ? "Unity.RenderPipelines.Lightweight.Runtime.dll" : "Unity.RenderPipelines.Universal.Runtime.dll";
        string rendCls = isLwrp ? "ForwardRendererData" : "UniversalRendererData";

        AddMonoScript(sf, 10, cls, ns, asm);
        AddMonoScript(sf, 11, rendCls, ns, asm);

        var fileStream = new MemoryStream();
        using var fw = new BinaryWriter(fileStream, Encoding.UTF8, leaveOpen: true);

        static void AppendObject(SerializedFile target, BinaryWriter writer, long pathId, ClassIDType classId, TypeTree tree, byte[] payload, Action<ObjectReader> addTyped)
        {
            long offset = writer.BaseStream.Position;
            writer.Write(payload);
            var st = new SerializedType { classID = (int)classId, m_Type = tree };
            target.m_Types.Add(st);
            var info = new ObjectInfo
            {
                m_PathID = pathId,
                byteStart = offset,
                byteSize = (uint)payload.Length,
                typeID = (int)classId,
                classID = (int)classId,
                serializedType = st
            };
            target.m_Objects.Add(info);
            target.ObjectInfoDic[pathId] = info;
            writer.Flush();
            byte[] snap = ((MemoryStream)writer.BaseStream).ToArray();
            using var r = new ObjectReader(new EndianBinaryReader(new MemoryStream(snap, writable: false), EndianType.LittleEndian), target, info);
            addTyped(r);
        }

        var rendererTree = new TypeTree
        {
            m_Nodes =
            [
                Node("MonoBehaviour", "Base", 0, false, -1),
                Node("PPtr<GameObject>", "m_GameObject", 1, false, 12),
                Node("int", "m_FileID", 2, false, 4),
                Node("SInt64", "m_PathID", 2, false, 8),
                Node("UInt8", "m_Enabled", 1, true, 1),
                Node("PPtr<MonoScript>", "m_Script", 1, false, 12),
                Node("int", "m_FileID", 2, false, 4),
                Node("SInt64", "m_PathID", 2, false, 8),
                Node("string", "m_Name", 1, false, -1),
                Node("Array", "Array", 2, true, -1),
                Node("int", "size", 3, false, 4),
                Node("char", "data", 3, false, 1),
                Node("int", "m_RenderingMode", 1, false, 4),
                Node("vector", "m_RendererFeatures", 1, false, -1),
                Node("Array", "Array", 2, false, -1),
                Node("int", "size", 3, false, 4),
                Node("PPtr<MonoBehaviour>", "data", 3, false, 12),
                Node("int", "m_FileID", 4, false, 4),
                Node("SInt64", "m_PathID", 4, false, 8)
            ]
        };
        byte[] rendererPayload = BuildBytes(w =>
        {
            WritePPtr(w, 0, 0);
            w.Write((byte)1); w.Write(new byte[3]);
            WritePPtr(w, 0, 11);
            WriteAlignedString(w, "Renderer");
            w.Write(0);
            w.Write(0);
        });
        AppendObject(sf, fw, 13, ClassIDType.MonoBehaviour, rendererTree, rendererPayload, r => sf.AddObject(new MonoBehaviour(r)));

        var pipeTree = new TypeTree
        {
            m_Nodes =
            [
                Node("MonoBehaviour", "Base", 0, false, -1),
                Node("PPtr<GameObject>", "m_GameObject", 1, false, 12),
                Node("int", "m_FileID", 2, false, 4),
                Node("SInt64", "m_PathID", 2, false, 8),
                Node("UInt8", "m_Enabled", 1, true, 1),
                Node("PPtr<MonoScript>", "m_Script", 1, false, 12),
                Node("int", "m_FileID", 2, false, 4),
                Node("SInt64", "m_PathID", 2, false, 8),
                Node("string", "m_Name", 1, false, -1),
                Node("Array", "Array", 2, true, -1),
                Node("int", "size", 3, false, 4),
                Node("char", "data", 3, false, 1),
                Node("int", "k_AssetVersion", 1, false, 4),
                Node("int", "m_DefaultRendererIndex", 1, false, 4),
                Node("vector", "m_RendererDataList", 1, false, -1),
                Node("Array", "Array", 2, false, -1),
                Node("int", "size", 3, false, 4),
                Node("PPtr<MonoBehaviour>", "data", 3, false, 12),
                Node("int", "m_FileID", 4, false, 4),
                Node("SInt64", "m_PathID", 4, false, 8),
                Node("UInt8", "m_SupportsHDR", 1, true, 1),
                Node("int", "m_MSAA", 1, false, 4),
                Node("float", "m_RenderScale", 1, false, 4)
            ]
        };
        byte[] pipePayload = BuildBytes(w =>
        {
            WritePPtr(w, 0, 0);
            w.Write((byte)1); w.Write(new byte[3]);
            WritePPtr(w, 0, 10);
            WriteAlignedString(w, "Pipe");
            w.Write(assetVersion);
            w.Write(0);
            w.Write(1);
            WritePPtr(w, 0, 13);
            WriteAlignedBool(w, true);
            w.Write(4);
            w.Write(1.0f);
        });
        AppendObject(sf, fw, 12, ClassIDType.MonoBehaviour, pipeTree, pipePayload, r => sf.AddObject(new MonoBehaviour(r)));

        var gfxTree = new TypeTree
        {
            m_Nodes =
            [
                Node("GraphicsSettings", "Base", 0, false, -1),
                Node("PPtr<MonoBehaviour>", "m_CustomRenderPipeline", 1, false, 12),
                Node("int", "m_FileID", 2, false, 4),
                Node("SInt64", "m_PathID", 2, false, 8)
            ]
        };
        byte[] gfxData = BuildBytes(w => WritePPtr(w, 0, 12));
        AppendObject(sf, fw, 1, ClassIDType.GraphicsSettings, gfxTree, gfxData, r => sf.AddObject(new Object(r)));

        fw.Flush();
        byte[] allBytes = fileStream.ToArray();
        sf.reader = new FileReader("level0", new MemoryStream(allBytes, writable: false)) { Endian = EndianType.LittleEndian };
        manager.assetsFileIndexCache["level0"] = manager.assetsFileList.Count - 1;

        var managers = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        managers.assetsManager = manager;
        managers.fileName = "globalgamemanagers";
        managers.fullName = "globalgamemanagers";
        managers.originalPath = string.Empty;
        managers.unityVersion = sf.unityVersion;
        managers.version = sf.version;
        managers.m_TargetPlatform = sf.m_TargetPlatform;
        managers.header = sf.header;
        managers.m_Types = sf.m_Types;
        managers.m_Objects = sf.m_Objects;
        managers.ObjectInfoDic = sf.ObjectInfoDic;
        managers.Objects = sf.Objects;
        managers.ObjectsDic = sf.ObjectsDic;
        managers.m_Externals = sf.m_Externals;
        managers.reader = new FileReader("globalgamemanagers", new MemoryStream(allBytes, writable: false)) { Endian = EndianType.LittleEndian };
        typeof(SerializedFile).GetField("m_EnableTypeTree", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(managers, true);
        typeof(SerializedFile).GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)?.SetValue(managers, new object());
        manager.assetsFileList.Add(managers);
        manager.assetsFileIndexCache["globalgamemanagers"] = manager.assetsFileList.Count - 1;

        var camData = SceneCameraReader.Read([sf], null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.NotNull(camData.PipelineDescriptor);
        Assert.Equal(isLwrp ? RenderPipelineFamily.Lwrp : RenderPipelineFamily.Urp, camData.PipelineDescriptor.Family);
        Assert.Equal(expectedGen, camData.PipelineDescriptor.Generation);
    }

    [Fact]
    public void StrippedExtendedUrpDecoders_AndHdrpGenerationsVisualEnv17Point3AndFrameSettings()
    {
        // Extended-size stripped PostProcess Volume header via LegacySrpStrippedDecoders.
        byte[] volBody = BuildBytes(w =>
        {
            WritePPtr(w, 0, 404L);     // sharedProfile
            WriteAlignedBool(w, true); // isGlobal
            w.Write(2.5f);             // blendDistance
            w.Write(0.75f);            // weight
            w.Write(3f);               // priority
            w.Write(new byte[32]);     // extended trailing fields
        });
        Assert.True(LegacySrpStrippedDecoders.TryDecodeLegacyPostProcessVolume(volBody, out var vol));
        Assert.True(vol.IsGlobal);
        Assert.Equal(3f, vol.Priority, precision: 3);
        Assert.Equal(2.5f, vol.BlendDistance, precision: 3);
        Assert.Equal(0.75f, vol.Weight, precision: 3);
        Assert.Equal(404L, vol.SharedProfile.PathId);

        // HDRP 7-10 / URP 7-9 VolumeComponent with m_AdvancedMode flag.
        byte[] colorAdjAdvanced = BuildBytes(w =>
        {
            WriteAlignedBool(w, true); // active
            WriteAlignedBool(w, true); // m_AdvancedMode
            WriteAlignedBool(w, true); w.Write(1.25f); // postExposure
            WriteAlignedBool(w, true); w.Write(15f);   // contrast
            WriteAlignedBool(w, true); w.Write(1f); w.Write(0.9f); w.Write(0.8f); w.Write(1f); // colorFilter
            WriteAlignedBool(w, false); w.Write(0f);   // hueShift
            WriteAlignedBool(w, true); w.Write(-10f);  // saturation
        });
        Assert.True(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("ColorAdjustments", colorAdjAdvanced, hasDisplayName: false, out var decodedCa));
        Assert.True(decodedCa.Active);
        Assert.Equal(1.25f, decodedCa.FloatParams["postExposure"], precision: 3);
        Assert.Equal(15f, decodedCa.FloatParams["contrast"], precision: 3);
        Assert.Equal(-10f, decodedCa.FloatParams["saturation"], precision: 3);

        // Extended-size stripped Bloom, Vignette, WhiteBalance, LiftGammaGain, ShadowsMidtonesHighlights.
        foreach (string compName in new[] { "Bloom", "Vignette", "WhiteBalance", "LiftGammaGain", "ShadowsMidtonesHighlights" })
        {
            byte[] buf = BuildBytes(w =>
            {
                WriteAlignedBool(w, true);
                w.Write(new byte[128]);
            });
            var ex = Record.Exception(() => LegacySrpStrippedDecoders.TryDecodeVolumeComponent(compName, buf, hasDisplayName: false, out _));
            Assert.Null(ex);
        }

        // HDRP detailed generation detection across 7-10, 12, 13, 14, 15, 17.0, 17.3, 17.5, 17.7, and 18.
        (int[] Ver, int ExpectedMaj, int ExpectedMin)[] hdrpVersions =
        [
            ([2019, 3, 15], 7, 0),
            ([2020, 1, 17], 8, 0),
            ([2020, 3, 48], 10, 0),
            ([2021, 2, 18], 12, 0),
            ([2021, 3, 30], 12, 1),
            ([2022, 1, 24], 13, 0),
            ([2022, 3, 20], 14, 0),
            ([2023, 2, 20], 15, 0),
            ([6000, 0, 22], 17, 0),
            ([6000, 3, 6], 17, 3),
            ([6000, 5, 0], 17, 5),
            ([6000, 7, 0], 17, 7),
            ([7000, 0, 1], 18, 0)
        ];
        foreach (var (ver, maj, min) in hdrpVersions)
        {
            Assert.Equal((maj, min), LegacySrpStrippedDecoders.DetectDetailedHdrpGeneration(ver));
        }

        // Stripped VisualEnvironment hash 52F6166572718025EF675E1E3546E767 (96 B, no leading m_Version).
        byte[] ve96 = BuildBytes(w =>
        {
            WritePPtr(w, 0, 0);        // m_GameObject
            w.Write((byte)1); w.Write(new byte[3]); // m_Enabled
            WritePPtr(w, 0, 20);       // m_Script
            WriteAlignedString(w, "VisualEnvironment");
            WriteAlignedBool(w, true); // active
            // skyType = 1 (HDRI Sky), cloudType = 0, skyAmbientMode = 1 (Dynamic), trailing bytes padded to 96B body.
            WriteAlignedBool(w, true); w.Write((int)Scene3DHdrpSkyType.Hdri);
            WriteAlignedBool(w, true); w.Write(0);
            WriteAlignedBool(w, true); w.Write(1);
            w.Write(new byte[68]);
        });
        using (var manager = new AssetsManager())
        {
            byte[] sfBytes = BuildStrippedSerializedFileWithTypes(
                "6000.3.6f1", BuildTarget.StandaloneWindows64,
                [(ClassIDType.MonoBehaviour, VisualEnvironmentHash17Point3, "52F6166572718025EF675E1E3546E767", 0)],
                [(30L, 0, ve96)],
                [(0, 20)],
                []);
            var sf = LoadSerializedFileBytes(manager, "level0", sfBytes);
            var mb = new MonoBehaviour(new ObjectReader(new EndianBinaryReader(new MemoryStream(sfBytes), EndianType.LittleEndian), sf, sf.m_Objects[0]));
            var veMethod = typeof(SceneCameraReader).GetMethod("ReadVisualEnvironment", BindingFlags.Instance | BindingFlags.NonPublic);
            Assert.NotNull(veMethod);
            using var reader = (IDisposable)Activator.CreateInstance(
                typeof(SceneCameraReader),
                BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
                binder: null,
                args: [null, manager.TypeTreeStore, CancellationToken.None, null, null, null, null],
                culture: null)!;
            var veResult = veMethod.Invoke(reader, [mb, null]);
            Assert.NotNull(veResult);
            var skyTypeProp = veResult.GetType().GetProperty("SkyType");
            if (skyTypeProp != null)
            {
                Assert.Equal(Scene3DHdrpSkyType.Hdri, skyTypeProp.GetValue(veResult));
            }
        }

        // HdrpFrameSettings.DetectDetailedGeneration recognizes 6000.3, 6000.5, 6000.7, and 7000.0 without flattening.
        var detectDet = typeof(HdrpFrameSettings).GetMethod("DetectDetailedGeneration", BindingFlags.Static | BindingFlags.NonPublic)!;
        foreach (var (major, minor, expMaj, expMin) in new[]
        {
            (6000, 3, 17, 3),
            (6000, 5, 17, 5),
            (6000, 7, 17, 7),
            (7000, 0, 18, 0)
        })
        {
            using var manager = new AssetsManager();
            var sf = CreateUnpackedSerializedFile(manager, "globalgamemanagers.assets", major, minor, 1);
            var mb = (MonoBehaviour)RuntimeHelpers.GetUninitializedObject(typeof(MonoBehaviour));
            mb.assetsFile = sf;
            mb.serializedType = new SerializedType { m_OldTypeHash = new byte[16] };
            var actual = ((int Major, int Minor))detectDet.Invoke(null, [mb, mb, null])!;
            Assert.Equal((expMaj, expMin), actual);
        }

        // Verify URP 17 / 17.7 stripped hash constants remain distinct and non-colliding.
        Assert.NotEqual(Urp14PipelineAssetTypeHash, Urp17PipelineAssetTypeHash);
        Assert.NotEqual(Urp17PipelineAssetTypeHash, Urp17_7PipelineAssetTypeHash);
        Assert.NotEqual(LwrpPipelineAssetTypeHash, Urp14PipelineAssetTypeHash);
    }

    [Fact]
    public void CoreAssets_LegacyLight_StrippedRenderSettings_PlayerSettings_LightmapLayouts_AndSrpPackageExport()
    {
        // Light < 5.4 player layout (no m_CustomResolution, no m_AreaSize, m_ActuallyLightmapped byte flag).
        byte[] light53 = BuildBytes(w =>
        {
            WritePPtr(w, 0, 100);      // m_GameObject
            w.Write((byte)1); w.Write(new byte[3]); // m_Enabled
            w.Write((int)LightType.Spot);
            w.Write(1f); w.Write(0.5f); w.Write(0.25f); w.Write(1f);
            w.Write(2.5f);             // m_Intensity
            w.Write(18f);              // m_Range
            w.Write(42f);              // m_SpotAngle
            w.Write(5f);               // m_CookieSize
            w.Write(2);                // m_Shadows.m_Type
            w.Write(2);                // m_Shadows.m_Resolution
            w.Write(0.8f);             // m_Shadows.m_Strength
            w.Write(0.05f);            // m_Shadows.m_Bias
            w.Write(0.4f);             // m_Shadows.m_NormalBias
            w.Write(0.2f);             // m_Shadows.m_NearPlane
            WritePPtr(w, 0, 55);       // m_Cookie
            w.Write((byte)1);          // m_DrawHalo
            w.Write((byte)1);          // m_ActuallyLightmapped
            w.Write(new byte[2]);      // align4
            WritePPtr(w, 0, 0);        // m_Flare
            w.Write(1);                // m_RenderMode
            w.Write(0x000000FFu);      // m_CullingMask
            w.Write(LightBakingOutput.Mixed);
            w.Write(1.2f);             // m_BounceIntensity
        });
        using (var reader53 = CreateStrippedObjectReader(light53, ClassIDType.Light, "00000000000000000000000000000000", "5.3.1p2", BuildTarget.StandaloneWindows64))
        {
            var light = new Light(reader53);
            Assert.False(light.IsTruncated);
            Assert.Equal(LightType.Spot, light.m_Type);
            Assert.Equal(2.5f, light.m_Intensity, precision: 3);
            Assert.Equal(18f, light.m_Range, precision: 3);
            Assert.Equal(42f, light.m_SpotAngle, precision: 3);
            Assert.True(light.m_DrawHalo);
            Assert.True(light.m_BakingOutput.m_IsBaked);
            Assert.Equal(LightBakingOutput.Mixed, light.m_BakingOutput.m_LightmapBakeType);
            Assert.Equal(0x000000FFu, light.m_CullingMask);
            Assert.Equal(1.2f, light.m_BounceIntensity, precision: 3);
        }

        // RenderSettings 5.4+ stripped omitting m_IndirectSpecularColor before m_UseRadianceAmbientProbe.
        byte[] rsNoIndirectSpec = BuildBytes(w =>
        {
            WriteAlignedBool(w, true); // m_Fog
            w.Write(0.2f); w.Write(0.3f); w.Write(0.4f); w.Write(1f); // fogColor
            w.Write(3);                // fogMode
            w.Write(0.02f);            // fogDensity
            w.Write(10f); w.Write(100f); // linear start/end
            w.Write(0.2f); w.Write(0.2f); w.Write(0.2f); w.Write(1f); // sky
            w.Write(0.1f); w.Write(0.1f); w.Write(0.1f); w.Write(1f); // equator
            w.Write(0.05f); w.Write(0.05f); w.Write(0.05f); w.Write(1f); // ground
            w.Write(1f);               // ambientIntensity
            w.Write(0);                // ambientMode
            w.Write(0.4f); w.Write(0.4f); w.Write(0.6f); w.Write(1f); // subtractiveShadowColor
            WritePPtr(w, 0, 0);        // skyboxMaterial
            w.Write(0.5f); w.Write(1f); w.Write(3f); // halo/flare
            WritePPtr(w, 0, 0);        // haloTexture
            WritePPtr(w, 0, 0);        // spotCookie
            w.Write(0); w.Write(128); w.Write(1); w.Write(1f); // default reflection
            WritePPtr(w, 0, 0);        // customReflection
            for (int i = 0; i < 27; i++) w.Write(i == 0 ? 0.5f : 0f); // ambientProbe
            WritePPtr(w, 0, 0);        // generatedSkyboxReflection
            WritePPtr(w, 0, 99);       // sun
            WriteAlignedBool(w, true); // m_UseRadianceAmbientProbe (no m_IndirectSpecularColor)
        });
        using (var rsReader = CreateStrippedObjectReader(rsNoIndirectSpec, ClassIDType.RenderSettings, "00000000000000000000000000000000", "2022.3.20f1", BuildTarget.StandaloneWindows64))
        {
            var rs = new RenderSettings(rsReader);
            Assert.False(rs.IsTruncated);
            Assert.True(rs.m_UseRadianceAmbientProbe);
            Assert.Equal(99L, rs.m_Sun!.m_PathID);
        }

        // RenderSettings 2021.3.34f5 two-probe variant (sets m_AmbientProbeInGamma).
        byte[] rsTwoProbe = BuildBytes(w =>
        {
            WriteAlignedBool(w, false);
            w.Write(0.5f); w.Write(0.5f); w.Write(0.5f); w.Write(1f);
            w.Write(3); w.Write(0.01f); w.Write(0f); w.Write(300f);
            w.Write(0.2f); w.Write(0.2f); w.Write(0.2f); w.Write(1f);
            w.Write(0.1f); w.Write(0.1f); w.Write(0.1f); w.Write(1f);
            w.Write(0.05f); w.Write(0.05f); w.Write(0.05f); w.Write(1f);
            w.Write(1f); w.Write(0);
            w.Write(0.4f); w.Write(0.4f); w.Write(0.6f); w.Write(1f);
            WritePPtr(w, 0, 0); w.Write(0.5f); w.Write(1f); w.Write(3f);
            WritePPtr(w, 0, 0); WritePPtr(w, 0, 0);
            w.Write(0); w.Write(128); w.Write(1); w.Write(1f);
            WritePPtr(w, 0, 0);
            for (int i = 0; i < 27; i++) w.Write(i == 0 ? 0.4f : 0f);
            for (int i = 0; i < 27; i++) w.Write(i == 0 ? 0.65f : 0f);
            WritePPtr(w, 0, 0); WritePPtr(w, 0, 123);
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f); // m_IndirectSpecularColor
            w.Write((byte)1); // m_UseRadianceAmbientProbe
        });
        using (var rs2Reader = CreateStrippedObjectReader(rsTwoProbe, ClassIDType.RenderSettings, "00000000000000000000000000000000", "2021.3.34f5", BuildTarget.StandaloneWindows64))
        {
            var rs2 = new RenderSettings(rs2Reader);
            Assert.False(rs2.IsTruncated);
            Assert.True(rs2.m_AmbientProbeInGamma);
            Assert.Equal(123L, rs2.m_Sun!.m_PathID);
        }

        // PlayerSettings 2022.1-7000.x trailing PPtr probing (6 trailing PPtrs beyond the historical 5-PPtr ceiling).
        byte[] psPayload = BuildBytes(w =>
        {
            w.Write(1); w.Write(0); w.Write(0); w.Write(0); // productGUID
            WriteAlignedBool(w, false); // AndroidProfiler
            w.Write(0);                 // defaultScreenOrientation
            w.Write(0);                 // targetDevice
            w.Write((byte)0); w.Write(new byte[3]); // useOnDemandResources
            w.Write(60);                // accelerometerFrequency
            WriteAlignedString(w, "TestOrg");
            WriteAlignedString(w, "TestApp");
            WritePPtr(w, 0, 0);         // defaultCursor
            w.Write(0f); w.Write(0f);   // cursorHotspot
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f); // splash background color
            w.Write((byte)1); w.Write((byte)1); w.Write(new byte[2]); // showUnitySplash, showUnityLogo
            w.Write(0.5f);              // overlayOpacity
            w.Write(1); w.Write(0); w.Write(0); // anim, logoStyle, drawMode
            w.Write(1f); w.Write(1f); w.Write(1f); w.Write(1f); // zoom/aspect
            w.Write(new byte[32]);      // landscape/portrait UVs
            w.Write(0);                 // logoCount = 0
            for (int p = 0; p < 6; p++) WritePPtr(w, 0, 0);
            w.Write(1920); w.Write(1080); // defaultScreenWidth/Height
            w.Write(0); w.Write(0);       // webWidth/webHeight
            w.Write(0);                   // stereoRenderingPath
            w.Write(1);                   // m_ActiveColorSpace = Linear
        });
        using (var psReader = CreateStrippedObjectReader(psPayload, ClassIDType.PlayerSettings, "00000000000000000000000000000000", "7000.0.1f1", BuildTarget.StandaloneWindows64))
        {
            var ps = new PlayerSettings(psReader);
            Assert.False(ps.IsTruncated);
            Assert.True(ps.HasSerializedScreenResolution);
            Assert.Equal(1920, ps.defaultScreenWidth);
            Assert.Equal(1080, ps.defaultScreenHeight);
            Assert.True(ps.HasSerializedColorSpace);
            Assert.Equal(1, ps.m_ActiveColorSpace);
        }

        // Only a stripped asset uses the binary layout. A malformed tree must fail explicitly.
        byte[] lmBinary = BuildBytes(w =>
        {
            w.Write(0); // enlighten m_Renderers
            w.Write(0); // m_Systems
            w.Write(0); // m_Probesets
            w.Write(0); // m_SystemAtlases
            w.Write(0); // m_TerrainChunks
            WritePPtr(w, 0, 300); // m_LightProbes
            w.Write(1);           // m_Lightmaps.Count
            WritePPtr(w, 0, 301); // m_Lightmap
            WritePPtr(w, 0, 302); // m_DirLightmap
            WritePPtr(w, 0, 303); // m_ShadowMask
            w.Write(1);           // m_LightmapsMode = CombinedDirectional
            w.Write(1f); w.Write(1f); w.Write(1f); // GI settings
            w.Write(1u);
            w.Write((byte)1); w.Write((byte)0); w.Write(new byte[2]);
            w.Write((byte)1); w.Write(new byte[3]); // m_UseShadowmask (pre-2020.1)
        });
        var badTree = new TypeTree
        {
            m_Nodes =
            [
                Node("LightmapSettings", "Base", 0, false, -1),
                Node("int", "m_Field0", 1, false, 4),
                Node("string", "m_InvalidLengthString", 1, false, -1),
                Node("Array", "Array", 2, false, -1),
                Node("int", "size", 3, false, 4),
                Node("char", "data", 3, false, 1),
                Node("int", "m_MissingTail0", 1, false, 4),
                Node("int", "m_MissingTail1", 1, false, 4),
                Node("int", "m_MissingTail2", 1, false, 4),
                Node("int", "m_MissingTail3", 1, false, 4),
                Node("int", "m_MissingTail4", 1, false, 4),
                Node("int", "m_MissingTail5", 1, false, 4),
                Node("int", "m_MissingTail6", 1, false, 4),
                Node("int", "m_MissingTail7", 1, false, 4),
                Node("int", "m_MissingTail8", 1, false, 4),
                Node("int", "m_MissingTail9", 1, false, 4),
                Node("int", "m_MissingTail10", 1, false, 4),
                Node("int", "m_MissingTail11", 1, false, 4),
                Node("int", "m_MissingTail12", 1, false, 4),
                Node("int", "m_MissingTail13", 1, false, 4),
                Node("int", "m_MissingTail14", 1, false, 4),
                Node("int", "m_MissingTail15", 1, false, 4),
                Node("int", "m_MissingTail16", 1, false, 4),
                Node("int", "m_MissingTail17", 1, false, 4),
                Node("int", "m_MissingTail18", 1, false, 4),
                Node("int", "m_MissingTail19", 1, false, 4),
                Node("int", "m_MissingTail20", 1, false, 4),
                Node("int", "m_MissingTail21", 1, false, 4),
                Node("int", "m_MissingTail22", 1, false, 4),
                Node("int", "m_MissingTail23", 1, false, 4),
                Node("int", "m_MissingTail24", 1, false, 4)
            ]
        };
        using var lmManager = new AssetsManager();
        var lmSf = CreateUnpackedSerializedFile(lmManager, "level0", 2019, 4, 41);
        using (var invalidReader = CreateTypedObjectReader(lmSf, 50, ClassIDType.LightmapSettings, badTree, lmBinary))
        {
            var error = Assert.Throws<InvalidDataException>(() => new LightmapSettings(invalidReader));
            Assert.Contains("LightmapSettings", error.Message);
        }
        using (var lmReader = CreateStrippedObjectReader(lmBinary, ClassIDType.LightmapSettings, "00000000000000000000000000000000", "2019.4.41f1", BuildTarget.StandaloneWindows64))
        {
            var lmSettings = new LightmapSettings(lmReader);
            Assert.False(lmSettings.IsTruncated);
            Assert.Equal(300L, lmSettings.m_LightProbes!.m_PathID);
            Assert.Single(lmSettings.m_Lightmaps);
            Assert.Equal(301L, lmSettings.m_Lightmaps[0].m_Lightmap!.m_PathID);
            Assert.Equal(302L, lmSettings.m_Lightmaps[0].m_DirLightmap!.m_PathID);
            Assert.Equal(303L, lmSettings.m_Lightmaps[0].m_ShadowMask!.m_PathID);
            Assert.Equal(1, lmSettings.m_LightmapsMode);
            Assert.True(lmSettings.m_UseShadowmask);
        }

        // UnityProjectExporterService.ResolveSrpPackageVersion maps 2019 through 7000.x accurately.
        var resolvePkg = typeof(UnityProjectExporterService).GetMethod("ResolveSrpPackageVersion", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(resolvePkg);
        Assert.Equal("5.16.1", resolvePkg.Invoke(null, ["2019.1.14f1"]));
        Assert.Equal("6.9.2", resolvePkg.Invoke(null, ["2019.2.21f1"]));
        Assert.Equal("7.7.1", resolvePkg.Invoke(null, ["2019.4.41f1"]));
        Assert.Equal("8.3.1", resolvePkg.Invoke(null, ["2020.1.17f1"]));
        Assert.Equal("10.10.1", resolvePkg.Invoke(null, ["2020.3.48f1"]));
        Assert.Equal("12.1.15", resolvePkg.Invoke(null, ["2021.3.45f1"]));
        Assert.Equal("14.0.12", resolvePkg.Invoke(null, ["2022.3.50f1"]));
        Assert.Equal("16.0.6", resolvePkg.Invoke(null, ["2023.2.20f1"]));
        Assert.Equal("17.0.4", resolvePkg.Invoke(null, ["6000.0.20f1"]));
        Assert.Equal("17.3.0", resolvePkg.Invoke(null, ["6000.3.6f1"]));
        Assert.Equal("17.5.0", resolvePkg.Invoke(null, ["6000.5.0f1"]));
        Assert.Equal("17.7.0", resolvePkg.Invoke(null, ["6000.7.0f1"]));
        Assert.Equal("17.7.0", resolvePkg.Invoke(null, ["7000.0.1f1"]));
    }

    private static (List<Scene3DShaderDraw> Draws, NMatrix View, NMatrix Proj, NVec3 Eye, Scene3DEffectiveLighting Lighting) BuildComplexLitScene(
        D3D11ShaderPreviewRenderer.SceneRenderer renderer)
    {
        var (groundVerts, groundIdx) = CreateQuadMesh(16f, 16f);
        var (pillarVerts, pillarIdx) = CreateBoxMesh(1.0f, 3.0f, 1.0f);
        var (panelVerts, panelIdx) = CreateBoxMesh(1.2f, 1.2f, 0.2f);
        renderer.AddMesh(1, groundVerts, groundIdx);
        renderer.AddMesh(2, pillarVerts, pillarIdx);
        renderer.AddMesh(3, panelVerts, panelIdx);

        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new NVec4(0.8f, 0.8f, 0.8f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), Metallic: 0f, Smoothness: 0.2f));
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new NVec4(0.65f, 0.3f, 0.2f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), Metallic: 0.1f, Smoothness: 0.4f));
        renderer.SetFallbackMaterial(3, new FallbackPbrMaterialData(new NVec4(0.2f, 0.2f, 0.25f, 1f), new NVec4(3f, 2f, 0.8f, 1f), new NVec4(1f, 1f, 0f, 0f), Metallic: 0f, Smoothness: 0.3f));
        renderer.SetFallbackMaterial(4, new FallbackPbrMaterialData(new NVec4(0.9f, 0.9f, 0.9f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), Metallic: 0f, Smoothness: 0.1f, AlphaCutoff: 0.5f, AlphaMode: 1, BaseMap: CreateCheckerAlphaTexture(16, 16)));

        var cookieRef = new Scene3DAssetRef("cookies.assets", 99, "spot_cookie");
        renderer.SetLightCookie(cookieRef, CreateSolidRgbaTexture(8, 8, 255, 220, 180, 255));

        var probePositions = new[]
        {
            new NVec3(-4f, 0f, -4f), new NVec3(4f, 0f, -4f),
            new NVec3(-4f, 4f, 4f),  new NVec3(4f, 4f, 4f)
        };
        var probeCoeffs = new float[probePositions.Length * SphericalHarmonicsL2.CoefficientCount];
        for (int i = 0; i < probePositions.Length; i++)
        {
            probeCoeffs[i * 27 + 0] = 0.25f;
            probeCoeffs[i * 27 + 9] = 0.28f;
            probeCoeffs[i * 27 + 18] = 0.32f;
        }
        renderer.SetLightProbeField(LightProbeField.FromFlatCoefficients(probePositions, probeCoeffs));
        renderer.SetLightProbeProxyVolumes(
        [
            new Scene3DLightProbeProxyVolumeInfo(50, "scene.assets", 0, new NVec3(0f, 2f, 0f), new NVec3(12f, 6f, 12f), NMatrix.Identity, 0, 2, 2, 2, 0, 0)
        ]);

        var eye = new NVec3(0f, 7f, 9f);
        var view = NMatrix.CreateLookAt(eye, new NVec3(0f, 0.5f, 0f), NVec3.UnitY);
        var proj = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 160f / 128f, 0.1f, 200f);

        var sun = new Scene3DLightInfo(
            "Sun", LightType.Directional, NVec3.Normalize(new NVec3(-0.4f, -0.8f, -0.4f)), NVec3.One, 2.2f, 0f,
            IsEnabled: true, ShadowType: 2, ShadowStrength: 1f, ShadowBias: 0.05f, ShadowNormalBias: 0.2f);
        var spot = new Scene3DLightInfo(
            "SpotKey", LightType.Spot, new NVec3(-3f, 5f, 2f), new NVec3(1f, 0.85f, 0.6f), 4.0f, 18f,
            IsEnabled: true, DirectionRH: NVec3.Normalize(new NVec3(0.5f, -1f, -0.3f)), SpotAngle: 55f, ShadowType: 2, ShadowStrength: 0.9f)
        {
            CookieRef = cookieRef
        };
        var point = new Scene3DLightInfo(
            "PointFill", LightType.Point, new NVec3(3f, 2.5f, -1f), new NVec3(0.5f, 0.75f, 1f), 2.5f, 12f,
            IsEnabled: true, ShadowType: 1, ShadowStrength: 0.8f);

        var env = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 3,
            AmbientSkyColor = new NVec3(0.18f, 0.2f, 0.24f),
            AmbientIntensity = 1f,
            ShadowSettings = new Scene3DShadowSettingsInfo(120f, 4, 0.25f, new NVec3(0.067f, 0.2f, 0.467f), 0.1f, 1024, 512, true, 2, 0, IsOriginalData: true)
        };
        var lighting = new Scene3DEffectiveLighting(
            NVec3.Normalize(new NVec3(0.4f, 0.8f, 0.4f)),
            new NVec3(2.2f, 2.2f, 2.2f),
            NVec3.Normalize(new NVec3(-0.3f, 0.4f, -0.5f)),
            new NVec3(0.3f, 0.35f, 0.4f),
            new NVec3(0.15f, 0.17f, 0.2f),
            UsingSceneLights: true,
            "Scene Lights")
        {
            MainLightInfo = sun,
            AdditionalLights = [spot, point],
            UseSceneLights = true,
            Environment = env
        };

        var draws = new List<Scene3DShaderDraw>
        {
            new(1, 1, 1, NMatrix.Identity, 11f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1, LightProbeUsage: 2),
            new(2, 2, 2, NMatrix.CreateTranslation(0f, 1.5f, 0f), 9f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1, LightProbeUsage: 1),
            new(3, 3, 3, NMatrix.CreateTranslation(-2.8f, 1.2f, -1.5f), 10f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1),
            new(4, 4, 3, NMatrix.CreateTranslation(2.4f, 1.8f, 0.5f), 8.5f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1)
        };
        return (draws, view, proj, eye, lighting);
    }

    [Fact]
    public void Vignette_StrippedUrp60ByteLayout_DecodesColorCenterIntensitySmoothnessAndRounded()
    {
        byte[] body = BuildBytes(w =>
        {
            WriteAlignedBool(w, true); // active
            WriteAlignedBool(w, true); // color override
            w.Write(0.1f); w.Write(0.2f); w.Write(0.3f); w.Write(1.0f);
            WriteAlignedBool(w, true); // center override
            w.Write(0.4f); w.Write(0.6f);
            WriteAlignedBool(w, true); // intensity override
            w.Write(0.35f);
            WriteAlignedBool(w, true); // smoothness override
            w.Write(0.55f);
            WriteAlignedBool(w, true); // rounded override
            WriteAlignedBool(w, true);
        });
        Assert.Equal(60, body.Length);

        bool ok = LegacySrpStrippedDecoders.TryDecodeVolumeComponent("Vignette", body, hasDisplayName: false, out var data);
        Assert.True(ok);
        Assert.True(data.Active);
        Assert.Equal(new NVec4(0.1f, 0.2f, 0.3f, 1.0f), data.VectorParams["color"]);
        Assert.Equal(new NVec4(0.4f, 0.6f, 0f, 0f), data.VectorParams["center"]);
        Assert.Equal(0.35f, data.FloatParams["intensity"], precision: 5);
        Assert.Equal(0.55f, data.FloatParams["smoothness"], precision: 5);
        Assert.True(data.BoolParams["rounded"]);

        byte[] truncated = body[..59];
        Assert.False(LegacySrpStrippedDecoders.TryDecodeVolumeComponent("Vignette", truncated, hasDisplayName: false, out _));
    }

    [Theory]
    [InlineData("2019.4.9f1", 4, 960, 600, 0, true)]
    [InlineData("6000.3.28f1", 5, 960, 600, 1, true)]
    [InlineData("6000.3.28f1", 5, 0, 0, 0, false)]
    public void PlayerSettings_BinaryReleaseZeroDesktopResolution_ValidatesWebResolution(
        string unityVersion,
        int trailingPptrs,
        int webWidth,
        int webHeight,
        int colorSpace,
        bool expectParsed)
    {
        byte[] payload = BuildBytes(w =>
        {
            w.Write(1); w.Write(0); w.Write(0); w.Write(0); // productGUID
            WriteAlignedBool(w, false); // AndroidProfiler
            w.Write(0);                 // defaultScreenOrientation
            w.Write(0);                 // targetDevice
            w.Write((byte)0); w.Write(new byte[3]); // useOnDemandResources
            w.Write(60);                // accelerometerFrequency
            WriteAlignedString(w, "TestOrg");
            WriteAlignedString(w, "TestApp");
            WritePPtr(w, 0, 0);         // defaultCursor
            w.Write(0f); w.Write(0f);   // cursorHotspot
            w.Write(0f); w.Write(0f); w.Write(0f); w.Write(1f); // splash background color
            w.Write((byte)1); w.Write((byte)1); w.Write(new byte[2]); // showUnitySplash, showUnityLogo
            w.Write(0.5f);              // overlayOpacity
            w.Write(1); w.Write(0); w.Write(0); // anim, logoStyle, drawMode
            w.Write(1f); w.Write(1f); w.Write(1f); w.Write(1f); // zoom/aspect
            w.Write(new byte[32]);      // landscape/portrait UVs
            w.Write(0);                 // logoCount = 0
            for (int p = 0; p < trailingPptrs; p++) WritePPtr(w, 0, 0);
            w.Write(0); w.Write(0);     // defaultScreenWidth/Height = 0
            w.Write(webWidth); w.Write(webHeight);
            w.Write(0);                 // stereoRenderingPath
            w.Write(colorSpace);        // m_ActiveColorSpace
        });

        using var reader = CreateStrippedObjectReader(payload, ClassIDType.PlayerSettings, "00000000000000000000000000000000", unityVersion, BuildTarget.StandaloneWindows64);
        var ps = new PlayerSettings(reader);
        Assert.False(ps.IsTruncated);
        Assert.Equal(expectParsed, ps.HasSerializedColorSpace);
        Assert.Equal(expectParsed, ps.HasSerializedScreenResolution);
        if (expectParsed)
        {
            Assert.Equal(0, ps.defaultScreenWidth);
            Assert.Equal(0, ps.defaultScreenHeight);
            Assert.Equal(colorSpace, ps.m_ActiveColorSpace);
            Assert.Equal(colorSpace == 1 ? "Linear" : "Gamma", ps.ActiveColorSpaceName);
        }
        else
        {
            Assert.Equal(-1, ps.m_ActiveColorSpace);
        }
    }

    [Fact]
    public void ResolveShadowCascades_UsesEnvironmentShadowSettingsAndPreservesHdrpVolumeOverride()
    {
        var method = typeof(Scene3DVisualCaptureService).GetMethod(
            "ResolveShadowCascades",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(method);

        int Invoke(Scene3DEnvironmentInfo? env) => (int)method!.Invoke(null, [env])!;

        Assert.Equal(1, Invoke(null));

        var urpEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            ShadowSettings = new Scene3DShadowSettingsInfo(50f, 4, 0.25f, new NVec3(0.067f, 0.2f, 0.467f), 0.1f, 2048, 2048, true, 1, 0, true)
        };
        Assert.Equal(4, Invoke(urpEnv));

        var hdrpFallbackEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            ShadowSettings = new Scene3DShadowSettingsInfo(150f, 3, 0.25f, new NVec3(0.067f, 0.2f, 0.467f), 0.1f, 2048, 1024, true, 1, 0, true)
        };
        Assert.Equal(3, Invoke(hdrpFallbackEnv));

        var hdrpVolumeEnv = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            ShadowSettings = new Scene3DShadowSettingsInfo(150f, 4, 0.25f, new NVec3(0.067f, 0.2f, 0.467f), 0.1f, 2048, 1024, true, 1, 0, true),
            HdrpVolumes = new Scene3DHdrpVolumeStack(null,
            [
                new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                    ShadowSettings: new Scene3DHdrpShadowSettingsOverride(CascadeShadowSplitCount: 2))
            ])
        };
        Assert.Equal(2, Invoke(hdrpVolumeEnv));
    }

    [Fact]
    public void HdrpPhysicalSunlight_WithoutExposureOverride_AppliesAutomaticExposureInsteadOfBlowingOut()
    {
        const int size = 64;
        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        var (verts, idx) = CreateQuadMesh(10f, 10f);
        renderer.AddMesh(1, verts, idx);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            new NVec4(0.5f, 0.5f, 0.5f, 1f),
            NVec4.Zero,
            new NVec4(1f, 1f, 0f, 0f),
            Metallic: 0f,
            Smoothness: 0.25f));

        var (view, proj, eye) = CreateTopDownCamera(6f, 3.5f);
        var sun = new Scene3DLightInfo(
            "Sun",
            LightType.Directional,
            NVec3.Normalize(new NVec3(0.2f, -0.9f, -0.35f)),
            NVec3.One,
            100000f,
            0f,
            IsEnabled: true);
        var draws = new List<Scene3DShaderDraw>
        {
            new(1, 1, 1, NMatrix.Identity, 6f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 0)
        };
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false, RequireCpuReadback = true };

        var envNullVolumes = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = null
        };
        var envNoExpOverride = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings = new Scene3DHdrpFrameSettings(false, false, 0),
            HdrpVolumes = new Scene3DHdrpVolumeStack(null,
            [
                new Scene3DHdrpVolume(true, 0f, 1f, 0f, 0,
                    VisualEnvironment: new(Scene3DHdrpSkyType.None),
                    Tonemapping: new(Scene3DHdrpTonemappingMode.Aces))
            ])
        };

        foreach (var env in new[] { envNullVolumes, envNoExpOverride })
        {
            var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([sun], useSceneLights: true, env, eye);
            var frame = renderer.Render(draws, view, proj, eye, size, size, 0f, CancellationToken.None, opts, lighting, 0.1f, 100f);
            byte[] px = frame.RgbaPixels;
            int total = px.Length / 4;
            int white = 0;
            double lum = ComputeAverageLuminance(px);
            for (int i = 0; i < px.Length; i += 4)
            {
                if (px[i] >= 250 && px[i + 1] >= 250 && px[i + 2] >= 250) white++;
            }
            Assert.True(white < total / 20, $"Expected physical HDRP sun without Exposure override to avoid whiteout (white={white}/{total}, meanLum={lum:F2}).");
            Assert.InRange(lum, 20.0, 235.0);
        }
    }

    [Fact]
    public void UrpFullScreenPass_BindsCameraOpaqueToBlitTextureForIntegerLoadWithoutCrushingScene()
    {
        const int size = 64;
        const string vsHlsl = @"
struct VsOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
VsOut main(uint vid : SV_VertexID)
{
    VsOut o;
    float2 uv = float2((vid << 1) & 2, vid & 2);
    o.uv = uv;
    o.pos = float4(uv.x * 2.0 - 1.0, 1.0 - uv.y * 2.0, 0.0, 1.0);
    return o;
}";
        const string psHlsl = @"
cbuffer Params : register(b0) { float4 _ScreenSize; };
Texture2D<float4> _BlitTexture : register(t0);
float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target
{
    int2 coord = int2(uv * _ScreenSize.xy);
    return _BlitTexture.Load(int3(coord, 0));
}";
        byte[] vsBc = CompileHlsl(vsHlsl, "main", "vs_4_0");
        byte[] psBc = CompileHlsl(psHlsl, "main", "ps_4_0");
        var vsStage = new ShaderPreviewStage(vsBc,
            [new ShaderPreviewBuffer("Params", 0, 16, [new ShaderPreviewParameter("_ScreenSize", 1, 1, 4, false, 0, 0)])],
            []);
        var psStage = new ShaderPreviewStage(psBc,
            [new ShaderPreviewBuffer("Params", 0, 16, [new ShaderPreviewParameter("_ScreenSize", 1, 1, 4, false, 0, 0)])],
            [new ShaderPreviewTextureBinding("_BlitTexture", 0, -1, ShaderPreviewTextureDimension.Texture2D)]);
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Always, ZWrite = false, Blend = false, ColorMask = 15 };
        var fsPass = new LegacyShaderPreviewPass("Hidden/SyntheticFullScreen", "DrawProcedural", "Always", [], state, vsStage, psStage);
        var fsScene = new ShaderPreviewScene(
            "Hidden/SyntheticFullScreen",
            ShaderPreviewGeometry.Sphere,
            IsAnimated: false,
            [new ShaderPreviewDraw(fsPass, new ShaderPreviewLight(NVec3.UnitY, NVec3.One))],
            NVec3.Zero,
            [],
            new Dictionary<string, NVec4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal)
            {
                ["_BlitTexture"] = CreateSolidRgbaTexture(1, 1, 140, 148, 160, 255)
            },
            [],
            BuiltInLightingPass.None,
            ImageEffect: null,
            new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.Urp,
            PipelineProvider = UrpRenderPipelineProvider.Instance,
            LinearColorSpace = true
        };

        var feature = new Scene3DRendererFeatureDescriptor(
            Name: "SyntheticBlit",
            ClassName: "UnityEngine.Rendering.Universal.FullScreenPassRendererFeature",
            AssemblyName: "Unity.RenderPipelines.Universal.Runtime",
            Kind: Scene3DUrpFeatureKind.FullScreenPass,
            IsActive: true,
            RenderPassEvent: (int)UrpRenderPassEvent.BeforeRenderingPostProcessing,
            OrderIndex: 1,
            SupportKind: Scene3DRendererFeatureSupportKind.Supported,
            Detail: "Synthetic fullscreen blit",
            FullScreenRequirements: 4,
            FullScreenPassIndex: 0);

        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            HasRenderSettings = true,
            RendererFeatures = [feature]
        };
        var cam = new Scene3DCameraInfo(
            default, "Cam", new(0f, 0f, 4f), new(0f, 0f, -1f), NVec3.UnitY,
            0.1f, 50f, 60f, null, uint.MaxValue, true, true, false, null, null)
        {
            ClearFlags = Scene3DCameraInfo.ClearFlagsSolidColor,
            BackgroundColor = new(0.25f, 0.55f, 0.85f, 1f)
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], useSceneLights: true, env, cam.PositionRH) with { Camera = cam };
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false, EnableFog = false, RequireCpuReadback = true };

        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        renderer.SetUrpFeatureMaterial(feature.OrderIndex, fsScene, bindBlitToCameraOpaque: true);
        var frame = renderer.Render([], cam.View, cam.Projection(size, size), cam.PositionRH, size, size, 0f, CancellationToken.None, opts, lighting, 0.1f, 50f);

        int nonZero = 0;
        byte[] px = frame.RgbaPixels;
        for (int i = 0; i < px.Length; i += 4)
        {
            if (px[i] != 0 || px[i + 1] != 0 || px[i + 2] != 0) nonZero++;
        }
        Assert.Equal(size * size, nonZero);
        int center = ((size / 2) * size + (size / 2)) * 4;
        Assert.True(px[center + 2] > px[center] + 40, $"Expected blue camera color preserved through _BlitTexture.Load, got ({px[center]},{px[center + 1]},{px[center + 2]}).");
    }

    [Fact]
    public void UrpMissingSkyboxWithZeroAmbient_PreservesCameraClearColorInsteadOfPaintingBlackSky()
    {
        const int size = 64;
        var env = new Scene3DEnvironmentInfo
        {
            ActiveRenderPipeline = PlayerRenderPipelineSettings.Universal,
            UrpSettings = new Scene3DUrpRendererSettings(),
            HasRenderSettings = true,
            SkyboxMaterial = Scene3DAssetRef.Empty,
            AmbientMode = 0,
            AmbientProbeSh = new float[SphericalHarmonicsL2.CoefficientCount]
        };
        var cam = new Scene3DCameraInfo(
            default, "Cam", new(0f, 1f, -10f), new(0f, 0f, 1f), NVec3.UnitY,
            0.3f, 1000f, 60f, null, uint.MaxValue, true, true, false, null, null)
        {
            ClearFlags = Scene3DCameraInfo.ClearFlagsSkybox,
            BackgroundColor = new(0.19215687f, 0.3019608f, 0.4745098f, 1f)
        };
        var lighting = Scene3DSceneBuilder.ComputeEffectiveLighting([], useSceneLights: true, env, cam.PositionRH) with { Camera = cam };
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = true, EnableFog = true, RequireCpuReadback = true };

        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);
        var frame = renderer.Render([], cam.View, cam.Projection(size, size), cam.PositionRH, size, size, 0f, CancellationToken.None, opts, lighting, 0.3f, 1000f);

        double lum = ComputeAverageLuminance(frame.RgbaPixels);
        Assert.InRange(lum, 50.0, 120.0);
        int center = ((size / 2) * size + (size / 2)) * 4;
        Assert.True(frame.RgbaPixels[center + 2] > frame.RgbaPixels[center] + 40,
            $"Expected camera clear color blue channel preserved, got ({frame.RgbaPixels[center]},{frame.RgbaPixels[center + 1]},{frame.RgbaPixels[center + 2]}).");
    }

    private static Scene3DEffectiveLighting CreateLitDirectionalRig(
        int cascadeCount,
        float shadowDistance,
        NVec3? sunDirectionRH = null)
    {
        var dir = sunDirectionRH ?? NVec3.Normalize(new NVec3(0f, -1f, 0.05f));
        var sun = new Scene3DLightInfo(
            "Sun", LightType.Directional, dir, NVec3.One, 2.4f, 0f,
            IsEnabled: true, ShadowType: 2, ShadowStrength: 1f, ShadowBias: 0.04f, ShadowNormalBias: 0.1f);
        var env = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 3,
            AmbientSkyColor = new NVec3(0.15f, 0.15f, 0.15f),
            AmbientIntensity = 1f,
            ShadowSettings = new Scene3DShadowSettingsInfo(shadowDistance, cascadeCount, 0.25f, new NVec3(0.067f, 0.2f, 0.467f), 0.1f, 1024, 512, true, 1, 0, IsOriginalData: true)
        };
        return new Scene3DEffectiveLighting(
            -dir, new NVec3(2.4f, 2.4f, 2.4f), NVec3.UnitY, NVec3.Zero, new NVec3(0.1f, 0.1f, 0.1f),
            UsingSceneLights: true, "Sun")
        {
            MainLightInfo = sun,
            UseSceneLights = true,
            Environment = env
        };
    }

    private static (NMatrix View, NMatrix Proj, NVec3 Eye) CreateTopDownCamera(float height, float halfOrtho)
    {
        var eye = new NVec3(0f, height, 0.01f);
        var view = NMatrix.CreateLookAt(eye, NVec3.Zero, NVec3.UnitY);
        var proj = NMatrix.CreateOrthographic(halfOrtho * 2f, halfOrtho * 2f, 0.1f, 100f);
        return (view, proj, eye);
    }

    private static ShaderPreviewRenderer.Vertex V(float x, float y, float z, float nx, float ny, float nz, float tx, float ty, float tz, float tw, float u, float v) =>
        new(new NVec4(x, y, z, 1f), new NVec4(nx, ny, nz, 0f), new NVec4(tx, ty, tz, tw), NVec4.One, new NVec4(u, v, 0f, 0f));

    private static (ShaderPreviewRenderer.Vertex[] Verts, uint[] Indices) CreateQuadMesh(float width, float depth)
    {
        float hx = width * 0.5f;
        float hz = depth * 0.5f;
        var verts = new ShaderPreviewRenderer.Vertex[]
        {
            V(-hx, 0f, -hz, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 0f),
            V( hx, 0f, -hz, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 1f, 0f),
            V( hx, 0f,  hz, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 1f, 1f),
            V(-hx, 0f,  hz, 0f, 1f, 0f, 1f, 0f, 0f, 1f, 0f, 1f)
        };
        uint[] idx = [0, 2, 1, 0, 3, 2];
        return (verts, idx);
    }

    private static (ShaderPreviewRenderer.Vertex[] Verts, uint[] Indices) CreateBoxMesh(float sx, float sy, float sz)
    {
        float hx = sx * 0.5f;
        float hy = sy * 0.5f;
        float hz = sz * 0.5f;
        var verts = new ShaderPreviewRenderer.Vertex[]
        {
            V(-hx,  hy, -hz,  0f, 1f,  0f,  1f, 0f,  0f, 1f, 0f, 0f),
            V( hx,  hy, -hz,  0f, 1f,  0f,  1f, 0f,  0f, 1f, 1f, 0f),
            V( hx,  hy,  hz,  0f, 1f,  0f,  1f, 0f,  0f, 1f, 1f, 1f),
            V(-hx,  hy,  hz,  0f, 1f,  0f,  1f, 0f,  0f, 1f, 0f, 1f),
            V(-hx, -hy,  hz,  0f, 0f,  1f,  1f, 0f,  0f, 1f, 0f, 0f),
            V( hx, -hy,  hz,  0f, 0f,  1f,  1f, 0f,  0f, 1f, 1f, 0f),
            V( hx,  hy,  hz,  0f, 0f,  1f,  1f, 0f,  0f, 1f, 1f, 1f),
            V(-hx,  hy,  hz,  0f, 0f,  1f,  1f, 0f,  0f, 1f, 0f, 1f),
            V( hx, -hy, -hz,  0f, 0f, -1f, -1f, 0f,  0f, 1f, 0f, 0f),
            V(-hx, -hy, -hz,  0f, 0f, -1f, -1f, 0f,  0f, 1f, 1f, 0f),
            V(-hx,  hy, -hz,  0f, 0f, -1f, -1f, 0f,  0f, 1f, 1f, 1f),
            V( hx,  hy, -hz,  0f, 0f, -1f, -1f, 0f,  0f, 1f, 0f, 1f),
            V( hx, -hy,  hz,  1f, 0f,  0f,  0f, 0f, -1f, 1f, 0f, 0f),
            V( hx, -hy, -hz,  1f, 0f,  0f,  0f, 0f, -1f, 1f, 1f, 0f),
            V( hx,  hy, -hz,  1f, 0f,  0f,  0f, 0f, -1f, 1f, 1f, 1f),
            V( hx,  hy,  hz,  1f, 0f,  0f,  0f, 0f, -1f, 1f, 0f, 1f),
            V(-hx, -hy, -hz, -1f, 0f,  0f,  0f, 0f,  1f, 1f, 0f, 0f),
            V(-hx, -hy,  hz, -1f, 0f,  0f,  0f, 0f,  1f, 1f, 1f, 0f),
            V(-hx,  hy,  hz, -1f, 0f,  0f,  0f, 0f,  1f, 1f, 1f, 1f),
            V(-hx,  hy, -hz, -1f, 0f,  0f,  0f, 0f,  1f, 1f, 0f, 1f)
        };
        uint[] idx =
        [
            0, 2, 1, 0, 3, 2,
            4, 5, 6, 4, 6, 7,
            8, 9, 10, 8, 10, 11,
            12, 13, 14, 12, 14, 15,
            16, 17, 18, 16, 18, 19
        ];
        return (verts, idx);
    }

    private static ShaderPreviewTexture CreateSolidRgbaTexture(int width, int height, byte r, byte g, byte b, byte a)
    {
        var data = new byte[width * height * 4];
        for (int i = 0; i < data.Length; i += 4)
        {
            data[i] = r;
            data[i + 1] = g;
            data[i + 2] = b;
            data[i + 3] = a;
        }
        return new ShaderPreviewTexture(width, height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, data, Filter: 1, Wrap: 1, Anisotropy: 1, MipBias: 0f);
    }

    private static ShaderPreviewTexture CreateCheckerAlphaTexture(int width, int height)
    {
        var data = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool solid = ((x / 4) + (y / 4)) % 2 == 0;
                int i = (y * width + x) * 4;
                data[i] = 240;
                data[i + 1] = 240;
                data[i + 2] = 240;
                data[i + 3] = solid ? (byte)255 : (byte)0;
            }
        }
        return new ShaderPreviewTexture(width, height, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, data, Filter: 0, Wrap: 0, Anisotropy: 1, MipBias: 0f);
    }

    private static float SampleLuminance(byte[] rgba, int width, int x, int y)
    {
        int i = (y * width + x) * 4;
        return 0.2126f * rgba[i] + 0.7152f * rgba[i + 1] + 0.0722f * rgba[i + 2];
    }

    private static double ComputeAverageLuminance(byte[] rgba)
    {
        double sum = 0;
        int count = rgba.Length / 4;
        for (int i = 0; i < rgba.Length; i += 4)
        {
            sum += 0.2126 * rgba[i] + 0.7152 * rgba[i + 1] + 0.0722 * rgba[i + 2];
        }
        return count > 0 ? sum / count : 0.0;
    }

    private static double ComputeMae(byte[] a, byte[] b)
    {
        double sum = 0;
        for (int i = 0; i < a.Length; i += 4)
        {
            sum += Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2]);
        }
        return sum / ((a.Length / 4) * 3.0);
    }

    private static double RegionAverageDiff(byte[] a, byte[] b, int width, int height, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        int count = 0;
        for (int y = Math.Max(0, y0); y < Math.Min(height, y1); y++)
        {
            for (int x = Math.Max(0, x0); x < Math.Min(width, x1); x++)
            {
                int i = (y * width + x) * 4;
                sum += (Math.Abs(a[i] - b[i]) + Math.Abs(a[i + 1] - b[i + 1]) + Math.Abs(a[i + 2] - b[i + 2])) / 3.0;
                count++;
            }
        }
        return count > 0 ? sum / count : 0.0;
    }

    private static OrderedDictionary DictVec4(float x, float y, float z, float w) => new()
    {
        ["x"] = x,
        ["y"] = y,
        ["z"] = z,
        ["w"] = w
    };

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobGetBufferPointerProc(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobGetBufferSizeProc(nint self);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate uint ComReleaseProc(nint self);

    private static byte[] CompileHlsl(string hlsl, string entryPoint, string profile)
    {
        byte[] srcBytes = Encoding.UTF8.GetBytes(hlsl);
        int hr = D3DCompile(srcBytes, (nuint)srcBytes.Length, 0, 0, 0, entryPoint, profile, 0, 0, out nint codeBlob, out nint errBlob);
        try
        {
            if (hr < 0 || codeBlob == 0)
            {
                string errText = errBlob != 0 ? Encoding.UTF8.GetString(ReadBlobBytes(errBlob)) : $"HRESULT 0x{hr:X8}";
                throw new InvalidOperationException($"HLSL compilation ({profile}/{entryPoint}) failed: {errText}");
            }
            return ReadBlobBytes(codeBlob);
        }
        finally
        {
            ReleaseCom(codeBlob);
            ReleaseCom(errBlob);
        }
    }

    private static byte[] ReadBlobBytes(nint blob)
    {
        nint vtbl = Marshal.ReadIntPtr(blob);
        var getPtr = Marshal.GetDelegateForFunctionPointer<BlobGetBufferPointerProc>(Marshal.ReadIntPtr(vtbl, 3 * IntPtr.Size));
        var getSize = Marshal.GetDelegateForFunctionPointer<BlobGetBufferSizeProc>(Marshal.ReadIntPtr(vtbl, 4 * IntPtr.Size));
        nint ptr = getPtr(blob);
        int size = checked((int)getSize(blob));
        if (ptr == 0 || size == 0)
        {
            return [];
        }
        var result = new byte[size];
        Marshal.Copy(ptr, result, 0, size);
        return result;
    }

    private static void ReleaseCom(nint comPtr)
    {
        if (comPtr != 0)
        {
            nint vtbl = Marshal.ReadIntPtr(comPtr);
            var release = Marshal.GetDelegateForFunctionPointer<ComReleaseProc>(Marshal.ReadIntPtr(vtbl, 2 * IntPtr.Size));
            _ = release(comPtr);
        }
    }

    private static byte[] BuildQualitySettingsBinary(
        string unityVersion,
        string hashHex,
        int mipLimitGroupCount,
        bool hasAdaptiveVsync,
        bool hasMeshLodThreshold,
        bool hasCrp,
        bool hasMipGroups) =>
        BuildBytes(w =>
        {
            w.Write(1); // m_CurrentQuality
            w.Write(2); // count
            WriteQualityEntry(w, "Low", 0L, 1, 1, 1, 1, 30f, 0, 0.5f, 1);
            WriteQualityEntry(w, "Ultra", 500L, 4, 2, 3, 4, 140f, 4, 1.75f, 0);

            if (hasMipGroups)
            {
                w.Write(mipLimitGroupCount);
                for (int g = 0; g < mipLimitGroupCount; g++)
                {
                    WriteAlignedString(w, $"Group{g}");
                }
            }

            string[] platformKeys = ["Android", "iPhone", "tvOS", "Windows Store Apps", "Nintendo Switch", "StandaloneWindows64", "StandaloneOSX", "StandaloneLinux64", "PS4", "PS5", "XboxOne", "GameCoreXboxSeries"];
            w.Write(platformKeys.Length);
            for (int i = 0; i < platformKeys.Length; i++)
            {
                WriteAlignedString(w, platformKeys[i]);
                w.Write(i < 5 ? 0 : 1);
            }

            void WriteQualityEntry(BinaryWriter bw, string name, long crpPathId, int pixelLights, int shadows, int shadowRes, int shadowCascades, float shadowDist, int aa, float lodBias, int maxLod)
            {
                WriteAlignedString(bw, name);
                bw.Write(pixelLights);
                bw.Write(shadows);
                bw.Write(shadowRes);
                bw.Write(1); // shadowProjection
                bw.Write(shadowCascades);
                bw.Write(shadowDist);
                bw.Write(3f); // shadowNearPlaneOffset
                bw.Write(0.333f); // cascade2Split
                bw.Write(0.067f); bw.Write(0.2f); bw.Write(0.467f); // cascade4Split

                if (hashHex == Quality5_3Hash)
                {
                    bw.Write(new byte[12]);
                    bw.Write(aa);
                    bw.Write(new byte[8]);
                    bw.Write(lodBias);
                    bw.Write(maxLod);
                    bw.Write(new byte[12]); // particleRaycastBudget + asyncUpload*
                }
                else if (hashHex == Quality5_6To2018_1Hash)
                {
                    bw.Write(0); // shadowmaskMode
                    bw.Write(new byte[12]);
                    bw.Write(aa);
                    bw.Write(new byte[8]);
                    bw.Write(lodBias);
                    bw.Write(maxLod);
                    bw.Write(new byte[16]);
                }
                else if (hashHex == Quality2018_2Hash)
                {
                    bw.Write(0);
                    bw.Write(new byte[12]);
                    bw.Write(aa);
                    bw.Write(new byte[8]);
                    bw.Write(lodBias);
                    bw.Write(maxLod);
                    bw.Write(new byte[4 + 7 * 4 + 4]);
                }
                else if (hashHex is Quality2018_4Hash or Quality2019_2Hash)
                {
                    bw.Write(0);
                    bw.Write(new byte[12]);
                    bw.Write(aa);
                    bw.Write(new byte[8]);
                    bw.Write(lodBias);
                    bw.Write(maxLod);
                    bw.Write(new byte[4 + 7 * 4 + 4 + 4]);
                }
                else if (hashHex == Quality2020Hash)
                {
                    bw.Write(0);
                    bw.Write(new byte[12]);
                    bw.Write(aa);
                    bw.Write(new byte[8]);
                    bw.Write(lodBias);
                    bw.Write(maxLod);
                    bw.Write(new byte[4 + 7 * 4 + 4 + 4]);
                    WritePPtr(bw, 0, crpPathId);
                }
                else if (hashHex == Quality2021Hash)
                {
                    bw.Write(0);
                    bw.Write(new byte[12]);
                    bw.Write(aa);
                    bw.Write(new byte[12]);
                    bw.Write(lodBias);
                    bw.Write(maxLod);
                    bw.Write(new byte[4 + 7 * 4 + 4 + 4]);
                    WritePPtr(bw, 0, crpPathId);
                }
                else if (hashHex == Quality2021_3VariantHash)
                {
                    bw.Write(0);
                    bw.Write(new byte[12]);
                    bw.Write(aa);
                    bw.Write(new byte[16]);
                    bw.Write(lodBias);
                    bw.Write(maxLod);
                    bw.Write(new byte[52]);
                    WritePPtr(bw, 0, crpPathId);
                    bw.Write(new byte[8]);
                }
                else
                {
                    bw.Write(0); // shadowmaskMode
                    bw.Write(new byte[8]); // skinWeights, globalTextureMipmapLimit
                    bw.Write(0); // mipLimitCount
                    bw.Write(0); // anisotropicTextures
                    bw.Write(aa);
                    bw.Write(new byte[16]); // flags (5+align=8) + vSyncCount/realtimeGICPUUsage (8)
                    if (hasAdaptiveVsync)
                    {
                        bw.Write(new byte[8]);
                    }
                    bw.Write(lodBias);
                    if (hasMeshLodThreshold)
                    {
                        bw.Write(1.0f);
                    }
                    bw.Write(maxLod);
                    bw.Write(new byte[4 + 7 * 4 + 4 + 4]);
                    if (hasCrp)
                    {
                        WritePPtr(bw, 0, crpPathId);
                    }
                    bw.Write(new byte[9 * 4]);
                }
            }
        });

    private static byte[] BuildBytes(Action<BinaryWriter> write)
    {
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);
        write(bw);
        bw.Flush();
        return ms.ToArray();
    }

    private static void WriteAlignedString(BinaryWriter w, string value)
    {
        byte[] bytes = Encoding.UTF8.GetBytes(value);
        w.Write(bytes.Length);
        w.Write(bytes);
        int pad = (4 - (bytes.Length & 3)) & 3;
        for (int i = 0; i < pad; i++) w.Write((byte)0);
    }

    private static void WriteAlignedBool(BinaryWriter w, bool value)
    {
        w.Write(value ? (byte)1 : (byte)0);
        w.Write((byte)0);
        w.Write((byte)0);
        w.Write((byte)0);
    }

    private static void WritePPtr(BinaryWriter w, int fileId, long pathId)
    {
        w.Write(fileId);
        w.Write(pathId);
    }

    private static void Align4(BinaryWriter w)
    {
        while ((w.BaseStream.Position & 3L) != 0) w.Write((byte)0);
    }

    private static TypeTreeNode Node(string type, string name, int level, bool align, int byteSize) => new()
    {
        m_Type = type,
        m_Name = name,
        m_Level = level,
        m_MetaFlag = align ? 0x4000 : 0,
        m_ByteSize = byteSize
    };

    private static ObjectReader CreateStrippedObjectReader(byte[] data, ClassIDType classId, string hashHex, string unityVersion, BuildTarget platform)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.fileName = "synthetic";
        sf.fullName = "synthetic";
        sf.originalPath = string.Empty;
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_TargetPlatform = platform;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.SetVersion(unityVersion);
        var st = new SerializedType
        {
            classID = (int)classId,
            m_OldTypeHash = Convert.FromHexString(hashHex)
        };
        var info = new ObjectInfo
        {
            m_PathID = 1,
            byteStart = 0,
            byteSize = (uint)data.Length,
            typeID = (int)classId,
            classID = (int)classId,
            serializedType = st
        };
        return new ObjectReader(new EndianBinaryReader(new MemoryStream(data), EndianType.LittleEndian), sf, info);
    }

    private static ObjectReader CreateTypedObjectReader(SerializedFile sf, long pathId, ClassIDType classId, TypeTree typeTree, byte[] data)
    {
        var st = new SerializedType
        {
            classID = (int)classId,
            m_Type = typeTree
        };
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = 0,
            byteSize = (uint)data.Length,
            typeID = (int)classId,
            classID = (int)classId,
            serializedType = st
        };
        return new ObjectReader(new EndianBinaryReader(new MemoryStream(data), EndianType.LittleEndian), sf, info);
    }

    private static SerializedFile CreateUnpackedSerializedFile(AssetsManager manager, string fileName, int major, int minor, int build)
    {
        var sf = (SerializedFile)RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<Object>();
        sf.ObjectsDic = new Dictionary<long, Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.m_Types = new List<SerializedType>
        {
            new() { classID = (int)ClassIDType.GameObject },
            new() { classID = (int)ClassIDType.GraphicsSettings }
        };
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        sf.SetVersion($"{major}.{minor}.{build}f1");
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static void AddMonoScript(SerializedFile sf, long pathId, string className, string ns, string assembly)
    {
        var ms = (MonoScript)RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = sf;
        ms.m_PathID = pathId;
        ms.type = ClassIDType.MonoScript;
        ms.m_Name = className;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = assembly;
        sf.AddObject(ms);
    }

    private static MonoBehaviour CreateTypedMonoBehaviour(SerializedFile sf, long pathId, long scriptPathId, string name, TypeTree tree, byte[] bodyBytes)
    {
        byte[] payload = BuildBytes(w =>
        {
            WritePPtr(w, 0, 0);
            w.Write((byte)1); w.Write(new byte[3]);
            WritePPtr(w, 0, scriptPathId);
            WriteAlignedString(w, name);
            w.Write(bodyBytes);
        });
        using var r = CreateTypedObjectReader(sf, pathId, ClassIDType.MonoBehaviour, tree, payload);
        var mb = new MonoBehaviour(r);
        mb.m_Script = new PPtr<MonoScript>(0, scriptPathId, sf);
        mb.m_Name = name;
        return mb;
    }

    private static SerializedFile LoadSerializedFileBytes(AssetsManager manager, string fileName, byte[] fileBytes)
    {
        var reader = new FileReader(fileName, new MemoryStream(fileBytes, writable: false));
        var sf = new SerializedFile(reader, manager);
        manager.assetsFileList.Add(sf);
        return sf;
    }

    private static byte[] BuildStrippedSerializedFile(
        string unityVersion,
        BuildTarget platform,
        (ClassIDType ClassId, string OldTypeHashHex, short ScriptTypeIndex)[] types,
        IReadOnlyList<(long PathId, int TypeIndex, byte[] Data)> objects,
        string[] externals) =>
        BuildStrippedSerializedFileWithTypes(
            unityVersion, platform,
            types.Select(t => (t.ClassId, t.OldTypeHashHex, (string?)null, t.ScriptTypeIndex)).ToArray(),
            objects, [], externals);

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

        byte[] metaBytes = meta.ToArray();
        long dataOffset = (headerSize + metaBytes.Length + 15L) & ~15L;
        using var body = new MemoryStream();
        for (int i = 0; i < objects.Count; i++)
        {
            body.Write(objects[i].Data);
            while ((body.Position & 7L) != 0) body.WriteByte(0);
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

    [Fact]
    public void Scene3DLayoutCache_RoundTrip_PreservesAllLightingAndGiFields()
    {
        Assert.Equal(43, SQLiteProjectIndexCache.Scene3DLayoutCacheFormatVersion);

        var overrideRef = new Scene3DAssetRef("overrides.assets", 4242L, "lppv_override");
        var cookieRef = new Scene3DAssetRef("cookies.assets", 9001L, "spot_cookie");
        var apvRef = new Scene3DAssetRef("apv.assets", 7777L, "baking_set");
        var lppvMatrix = NMatrix.CreateTranslation(2f, 3f, -4f);

        var itemWithGi = new Scene3DRenderItem
        {
            Name = "HeroMesh",
            SourceFileName = "scene.assets",
            GameObjectPathId = 101L,
            StaticShadowCaster = true,
            HasProbeAnchor = true,
            ProbeAnchorWorldPos = new NVec3(1.5f, 2.25f, -3.75f),
            LightProbeVolumeOverride = overrideRef
        };
        var itemDefault = new Scene3DRenderItem
        {
            Name = "DefaultMesh",
            SourceFileName = "scene.assets",
            GameObjectPathId = 102L
        };

        var light = new Scene3DLightInfo(
            Name: "AreaKey",
            Kind: LightType.Area,
            DirectionOrPositionRH: new NVec3(0f, 4f, 0f),
            ColorRgb: new NVec3(1f, 0.9f, 0.8f),
            Intensity: 12f,
            Range: 25f,
            IsEnabled: true,
            SourceFileName: "scene.assets",
            LightPathId: 505L)
        {
            CullingMask = 0x00001F0Fu,
            ProbeOcclusionLightIndex = 3,
            CookieRef = cookieRef,
            CookieSize2D = new NVec2(4.5f, 6.25f),
            AreaSize = new NVec2(3.0f, 1.75f),
            Shape = 2,
            ShapeRadius = 0.65f,
            ShadowCustomResolution = 1536
        };

        var lppv = new Scene3DLightProbeProxyVolumeInfo(
            GameObjectPathId: 808L,
            SourceFileName: "lppv.assets",
            BoundingBoxMode: 2,
            Origin: new NVec3(0.5f, 1.5f, -2.5f),
            Size: new NVec3(10f, 6f, 8f),
            WorldToLocal: lppvMatrix,
            ProbePositionMode: 1,
            ResolutionX: 4,
            ResolutionY: 3,
            ResolutionZ: 5,
            RefreshMode: 2,
            DataFormat: 1);

        var shadowSettings = new Scene3DShadowSettingsInfo(
            ShadowDistance: 175.5f,
            CascadeCount: 4,
            Cascade2Split: 0.28f,
            Cascade4Split: new NVec3(0.08f, 0.22f, 0.51f),
            CascadeBorder: 0.14f,
            MainLightShadowResolution: 4096,
            AdditionalLightShadowResolution: 2048,
            SoftShadows: true,
            SoftShadowQuality: 3,
            ShadowmaskMode: 1,
            IsOriginalData: true)
        {
            ShadowsEnabled = false
        };

        var provenance = new Scene3DLightingProvenance(
            DirectLights: Scene3DLightingDataSource.Original,
            StudioSunSubstituted: false,
            HasApproximatedNonPunctualLights: true,
            Cookies: Scene3DLightingDataSource.Original,
            BakedMixedDedup: Scene3DLightingDataSource.Original,
            AmbientSh: Scene3DLightingDataSource.Original,
            LightProbes: Scene3DLightingDataSource.Original,
            LightProbeProxyVolumes: Scene3DLightingDataSource.Original,
            AdaptiveProbeVolumes: Scene3DLightingDataSource.Original,
            Lightmaps: Scene3DLightingDataSource.Original,
            LightmapsDirectional: true,
            Shadowmask: Scene3DLightingDataSource.Original,
            ShadowSettings: Scene3DLightingDataSource.Original,
            CutoutShadowMaps: Scene3DLightingDataSource.Original,
            Summary: "Round-trip verified");

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "LightingRoundTrip",
            BoundsMin = new NVec3(-5f),
            BoundsMax = new NVec3(5f),
            FocusBoundsMin = new NVec3(-5f),
            FocusBoundsMax = new NVec3(5f),
            Items = [itemWithGi, itemDefault],
            SceneLights = [light],
            Environment = new Scene3DEnvironmentInfo
            {
                HasRenderSettings = true,
                LightProbeProxyVolumes = [lppv],
                ShadowSettings = shadowSettings,
                AdaptiveProbeVolumeAsset = apvRef,
                LightingProvenance = provenance
            }
        };

        byte[] blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var restored = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "lighting_round_trip");
        Assert.NotNull(restored);
        Assert.Equal(2, restored!.Items.Count);

        var rItem = restored.Items[0];
        Assert.True(rItem.StaticShadowCaster);
        Assert.True(rItem.HasProbeAnchor);
        Assert.Equal(new NVec3(1.5f, 2.25f, -3.75f), rItem.ProbeAnchorWorldPos);
        Assert.Equal(overrideRef.SourceFileName, rItem.LightProbeVolumeOverride.SourceFileName);
        Assert.Equal(overrideRef.PathId, rItem.LightProbeVolumeOverride.PathId);
        Assert.Equal(overrideRef.AssetUniqueId, rItem.LightProbeVolumeOverride.AssetUniqueId);

        var rDefault = restored.Items[1];
        Assert.False(rDefault.StaticShadowCaster);
        Assert.False(rDefault.HasProbeAnchor);
        Assert.False(rDefault.LightProbeVolumeOverride.IsValid);

        var rLight = Assert.Single(restored.SceneLights);
        Assert.Equal(0x00001F0Fu, rLight.CullingMask);
        Assert.Equal(3, rLight.ProbeOcclusionLightIndex);
        Assert.Equal(cookieRef.SourceFileName, rLight.CookieRef.SourceFileName);
        Assert.Equal(cookieRef.PathId, rLight.CookieRef.PathId);
        Assert.Equal(cookieRef.AssetUniqueId, rLight.CookieRef.AssetUniqueId);
        Assert.Equal(new NVec2(4.5f, 6.25f), rLight.CookieSize2D);
        Assert.Equal(new NVec2(3.0f, 1.75f), rLight.AreaSize);
        Assert.Equal(2, rLight.Shape);
        Assert.Equal(0.65f, rLight.ShapeRadius, precision: 5);
        Assert.Equal(1536, rLight.ShadowCustomResolution);

        var rEnv = restored.Environment;
        Assert.NotNull(rEnv);
        var rLppv = Assert.Single(rEnv!.LightProbeProxyVolumes);
        Assert.Equal(lppv, rLppv);
        Assert.Equal(shadowSettings, rEnv.ShadowSettings);
        Assert.Equal(apvRef.SourceFileName, rEnv.AdaptiveProbeVolumeAsset.SourceFileName);
        Assert.Equal(apvRef.PathId, rEnv.AdaptiveProbeVolumeAsset.PathId);
        Assert.Equal(apvRef.AssetUniqueId, rEnv.AdaptiveProbeVolumeAsset.AssetUniqueId);
        Assert.Equal(provenance, rEnv.LightingProvenance);
    }

    [Fact]
    public void ShadowCascadeMath_HardCutoffFadeParams_MatchesLinearFadePolarity()
    {
        ShadowCascadeMath.ComputeBorderAndDistanceFade(100f, 0f, out _, out _, out var hardFade);
        ShadowCascadeMath.ComputeBorderAndDistanceFade(100f, 0.2f, out _, out _, out var softFade);

        Assert.True(hardFade.Z < 0f);
        Assert.True(hardFade.W > 0f);
        Assert.True(50f * hardFade.Z + hardFade.W >= 1f);
        Assert.True(105f * hardFade.Z + hardFade.W <= 0f);
        Assert.True(50f * softFade.Z + softFade.W >= 1f);
        Assert.True(105f * softFade.Z + softFade.W <= 0f);
    }

    [Fact]
    public void LightProbeField_ReenteringHullUsesInteriorCoefficientsAndOcclusion()
    {
        NVec3[] positions = [NVec3.Zero, NVec3.UnitX, NVec3.UnitY, NVec3.UnitZ];
        var coeffs = new float[positions.Length * SphericalHarmonicsL2.CoefficientCount];
        coeffs[3 * SphericalHarmonicsL2.CoefficientCount] = 8f;
        NVec4[] occlusion = [NVec4.Zero, NVec4.Zero, NVec4.Zero, NVec4.One];
        ProbeTetrahedron[] tetrahedra =
        [
            new(0, 1, 2, 3, -1, -1, -1, 1, default),
            new(0, 1, 2, -1, -1, -1, -1, 0, default)
        ];
        var field = LightProbeField.FromFlatCoefficients(positions, coeffs, occlusion, tetrahedra);
        int hint = 0;
        var outside = field.Evaluate(new NVec3(0.1f, 0.1f, -1f), ref hint);
        Assert.True(outside.UsedHullExtrapolation);
        Assert.Equal(1, outside.TetraIndex);
        Assert.Equal(NVec4.Zero, outside.ProbesOcclusion);

        var inside = field.Evaluate(new NVec3(0.1f, 0.1f, 0.5f), ref hint);
        Assert.False(inside.UsedHullExtrapolation);
        Assert.Equal(0, inside.TetraIndex);
        Assert.True(inside.Sh.ShAr.W > 0f);
        Assert.Equal(0.5f, inside.ProbesOcclusion.X, precision: 5);
        Assert.Equal(inside, field.Evaluate(new NVec3(0.1f, 0.1f, 0.5f)));

        tetrahedra[0] = tetrahedra[0] with { Index3 = positions.Length };
        Assert.Throws<InvalidDataException>(() => LightProbeField.FromFlatCoefficients(positions, coeffs, occlusion, tetrahedra));
    }

    [Fact]
    public void LightProbeField_DistantSampleRetainsConstantIrradianceAndOcclusion()
    {
        NVec3[] positions = [NVec3.Zero, NVec3.UnitX];
        var coeffs = new float[positions.Length * SphericalHarmonicsL2.CoefficientCount];
        coeffs[0] = coeffs[SphericalHarmonicsL2.CoefficientCount] = 8f;
        var occ = new NVec4(0.25f);
        var field = LightProbeField.FromFlatCoefficients(positions, coeffs, [occ, occ]);
        var distant = field.Evaluate(new NVec3(0f, 100000f, 0f));
        Assert.Equal(field.Evaluate(NVec3.Zero).Sh.ShAr.W, distant.Sh.ShAr.W, precision: 5);
        Assert.Equal(occ, distant.ProbesOcclusion);
    }

    [Fact]
    public void LightProbeField_IdwSearch_FindsNearestProbesBeyondRingThree()
    {
        const int count = 1000;
        var positions = new NVec3[count];
        var coeffs = new float[count * SphericalHarmonicsL2.CoefficientCount];

        // Bounds [0, 10]^3 with 1000 probes yield _cellSize = 1.0f.
        // Four diagonal ring-3 probes lie ~5.89 units from (0.5, 0.5, 0.5) (SH=0),
        // while four ring-4 probes along +X lie ~3.53 units away (SH=10).
        positions[0] = new NVec3(0f, 0f, 0f);
        positions[1] = new NVec3(3.9f, 3.9f, 3.9f);
        positions[2] = new NVec3(3.91f, 3.9f, 3.9f);
        positions[3] = new NVec3(3.9f, 3.91f, 3.9f);
        positions[4] = new NVec3(3.9f, 3.9f, 3.91f);
        positions[5] = new NVec3(4.02f, 0.5f, 0.5f);
        positions[6] = new NVec3(4.03f, 0.5f, 0.5f);
        positions[7] = new NVec3(4.04f, 0.5f, 0.5f);
        positions[8] = new NVec3(4.05f, 0.5f, 0.5f);
        for (int i = 5; i <= 8; i++)
        {
            coeffs[i * SphericalHarmonicsL2.CoefficientCount] = 10f;
            coeffs[i * SphericalHarmonicsL2.CoefficientCount + 9] = 10f;
            coeffs[i * SphericalHarmonicsL2.CoefficientCount + 18] = 10f;
        }
        for (int i = 9; i < count; i++)
        {
            positions[i] = new NVec3(10f, 10f, 10f);
        }

        // Move probe 0 to the far corner so ring 0..2 stay empty around the query point (0.5, 0.5, 0.5).
        positions[0] = new NVec3(10f, 10f, 10f);

        var field = LightProbeField.FromFlatCoefficients(positions, coeffs);
        var eval = field.Evaluate(new NVec3(0.5f, 0.5f, 0.5f));
        Assert.False(eval.UsedTetrahedralWalk);
        Assert.True(eval.Sh.ShAr.W > 2.0f, $"Expected closer ring-4 probes to dominate IDW result, got ShAr.W={eval.Sh.ShAr.W:F4}.");
    }

    [Fact]
    public void LightProbeField_OuterHullDegenerateMatrix_FallsBackToTriangleProjection()
    {
        NVec3[] positions = [new(0f, 0f, 0f), new(1f, 0f, 0f), new(0f, 1f, 0f)];
        var coeffs = new float[3 * SphericalHarmonicsL2.CoefficientCount];
        coeffs[0] = 10f;                                          // vertex 0: red
        coeffs[SphericalHarmonicsL2.CoefficientCount + 9] = 10f;  // vertex 1: green
        coeffs[2 * SphericalHarmonicsL2.CoefficientCount + 18] = 10f; // vertex 2: blue

        var outerHullZeroMatrix = new ProbeTetrahedron(0, 1, 2, -1, -1, -1, -1, -1, default);
        var field = LightProbeField.FromFlatCoefficients(positions, coeffs, tetrahedra: [outerHullZeroMatrix]);

        var eval = field.Evaluate(new NVec3(0f, 0f, 0f));
        Assert.True(eval.UsedTetrahedralWalk);
        Assert.True(eval.UsedHullExtrapolation);
        Assert.True(eval.Sh.ShAr.W > 2.0f);
        Assert.True(eval.Sh.ShAb.W < 0.01f);
    }

    [Fact]
    public void LightProbeField_LargeTetrahedralization_FollowsNeighborToFirstEntry()
    {
        NVec3[] positions = [new(0f, 0f, 0f), new(1f, 0f, 0f), new(0f, 1f, 0f), new(0f, 0f, 1f)];
        var coeffs = new float[4 * SphericalHarmonicsL2.CoefficientCount];
        for (int i = 0; i < 4; i++)
        {
            coeffs[i * SphericalHarmonicsL2.CoefficientCount] = 4f;
        }
        Assert.True(ProbeTetrahedron.TryComputeBarycentricMatrix(positions[0], positions[1], positions[2], positions[3], out var mat));

        const int tetCount = 265_000;
        var tets = new ProbeTetrahedron[tetCount];
        var validTet = new ProbeTetrahedron(0, 1, 2, 3, -1, -1, -1, -1, mat);
        var outsideMat = mat;
        outsideMat.M14 -= 10f;
        var walkToZeroTet = new ProbeTetrahedron(0, 1, 2, 3, 0, 0, 0, 0, outsideMat);
        tets[0] = validTet;
        for (int t = 1; t < tetCount - 1; t++)
        {
            tets[t] = validTet;
        }
        tets[tetCount - 1] = walkToZeroTet;

        var field = LightProbeField.FromFlatCoefficients(positions, coeffs, tetrahedra: tets);
        int hint = tetCount - 1;
        var eval = field.Evaluate(new NVec3(0.2f, 0.2f, 0.2f), ref hint);
        Assert.True(eval.UsedTetrahedralWalk);
        Assert.Equal(0, eval.TetraIndex);
        Assert.True(eval.Sh.ShAr.W > 0.5f);
    }

    [Fact]
    public void ExtractLightProbeProxyVolumeInfo_StrippedStandardLayoutWithoutSkip_ReadsExactFields()
    {
        byte[] lppvData = BuildBytes(w =>
        {
            WritePPtr(w, 0, 777L); // m_GameObject
            w.Write((byte)1); w.Write((byte)0); w.Write((byte)0); w.Write((byte)0); // m_Enabled (aligned)
            w.Write(2);            // m_RefreshMode
            w.Write(1.5f);         // m_ProbeDensity
            w.Write(12f); w.Write(6f); w.Write(8f);   // m_BoundingBoxSize
            w.Write(-1f); w.Write(2f); w.Write(3f);   // m_BoundingBoxOrigin
            w.Write(2);            // m_BoundingBoxMode
            w.Write(4); w.Write(3); w.Write(5);       // m_ResolutionX/Y/Z
            w.Write(0.75f);        // m_ResolutionProbesPerUnit
            w.Write(1);            // m_ProbePositionMode
            w.Write(1);            // m_DataFormat
        });

        using var manager = new AssetsManager();
        var sf = LoadSerializedFileBytes(manager, "level0", BuildStrippedSerializedFile(
            "6000.0.23f1", BuildTarget.StandaloneWindows64,
            [(ClassIDType.LightProbeProxyVolume, "00000000000000000000000000000000", -1)],
            [(10L, 0, lppvData)],
            []));
        var info = sf.ObjectInfoDic[10L];
        using var readerClone = sf.reader.Clone();
        var objReader = new ObjectReader(readerClone, sf, info);
        var obj = Assert.IsType<LightProbeProxyVolume>(AssetsManager.CreateObjectFromReader(objReader));
        Assert.IsAssignableFrom<Component>(obj);
        var extracted = Scene3DSceneBuilder.ExtractLightProbeProxyVolumeInfo(obj, NMatrix.Identity);
        Assert.NotNull(extracted);
        Assert.Equal(777L, extracted!.GameObjectPathId);
        Assert.Equal(2, extracted.RefreshMode);
        Assert.Equal(new NVec3(12f, 6f, 8f), extracted.Size);
        Assert.Equal(new NVec3(-1f, 2f, 3f), extracted.Origin);
        Assert.Equal(2, extracted.BoundingBoxMode);
        Assert.Equal(4, extracted.ResolutionX);
        Assert.Equal(3, extracted.ResolutionY);
        Assert.Equal(5, extracted.ResolutionZ);
        Assert.Equal(1, extracted.ProbePositionMode);
        Assert.Equal(1, extracted.DataFormat);
        obj.m_Enabled = 0;
        Assert.Null(Scene3DSceneBuilder.ExtractLightProbeProxyVolumeInfo(obj, NMatrix.Identity));
    }

    [Fact]
    public void PlayerRenderPipelineSettings_Urp17_7PrepassAndUrp17DepthFormats_DecodeExactTail()
    {
        byte[] urd177 = BuildBytes(w =>
        {
            WritePPtr(w, 0, 0);    // m_GameObject
            w.Write(1);            // m_Enabled
            WritePPtr(w, 0, 100);  // m_Script
            w.Write(0);            // m_Name empty
            for (int i = 0; i < 9; i++) WritePPtr(w, 0, 10 + i);
            w.Write(1);
            WritePPtr(w, 0, 888);
            w.Write(1);
            w.Write(9001L);
            w.Write(0);
            WritePPtr(w, 0, 200);
            WritePPtr(w, 0, 201);
            w.Write(4);            // m_AssetVersion
            w.Write(0xFFFFFFFFu);  // m_PrepassLayerMask (URP 17.7)
            w.Write(0x00000FFFu);  // m_OpaqueLayerMask
            w.Write(0x000000FFu);  // m_TransparentLayerMask
            w.Write(0); w.Write(0); w.Write(3); w.Write(0); w.Write(0); w.Write(0); // m_DefaultStencilState
            w.Write(1);            // m_ShadowTransparentReceive
            w.Write(1);            // m_RenderingMode = Deferred
            w.Write(0);            // m_DepthPrimingMode
            w.Write(0);            // m_CopyDepthMode
            w.Write(0);            // m_DepthAttachmentFormat
            w.Write(1);            // m_DepthTextureFormat
            w.Write(0);            // m_ShadowmapStencil
            w.Write(1);            // m_AccurateGbufferNormals
            w.Write(0);            // m_IntermediateTextureMode
            w.Write(0);            // m_TileOnlyMode
        });

        byte[] urd170 = BuildBytes(w =>
        {
            WritePPtr(w, 0, 0);
            w.Write(1);
            WritePPtr(w, 0, 100);
            w.Write(0);
            for (int i = 0; i < 9; i++) WritePPtr(w, 0, 10 + i);
            w.Write(1);
            WritePPtr(w, 0, 889);
            w.Write(1);
            w.Write(9002L);
            w.Write(0);
            WritePPtr(w, 0, 200);
            WritePPtr(w, 0, 201);
            w.Write(3);            // m_AssetVersion
            w.Write(0x00000FFFu);  // m_OpaqueLayerMask
            w.Write(0x000000FFu);  // m_TransparentLayerMask
            w.Write(0); w.Write(0); w.Write(3); w.Write(0); w.Write(0); w.Write(0); // m_DefaultStencilState
            w.Write(1);            // m_ShadowTransparentReceive
            w.Write(1);            // m_RenderingMode = Deferred
            w.Write(0);            // m_DepthPrimingMode
            w.Write(0);            // m_CopyDepthMode
            w.Write(0);            // m_DepthAttachmentFormat
            w.Write(1);            // m_DepthTextureFormat (must not be misread as AccurateGbufferNormals)
            w.Write(0);            // m_AccurateGbufferNormals
            w.Write(1);            // m_IntermediateTextureMode
        });

        using var manager = new AssetsManager();
        var sf = LoadSerializedFileBytes(manager, "globalgamemanagers.assets", BuildStrippedSerializedFile(
            "6000.7.0f1", BuildTarget.StandaloneWindows64,
            [(ClassIDType.MonoBehaviour, "11111111111111111111111111111111", 0), (ClassIDType.MonoBehaviour, "22222222222222222222222222222222", 1)],
            [(1L, 0, urd177), (2L, 1, urd170)],
            []));
        AddMonoScript(sf, 100L, "UniversalRendererData", PlayerRenderPipelineSettings.UniversalNamespace, "Unity.RenderPipelines.Universal.Runtime");
        var script = (MonoScript)sf.ObjectsDic[100L];

        using var clone1 = sf.reader.Clone();
        var mb177 = new MonoBehaviour(new ObjectReader(clone1, sf, sf.ObjectInfoDic[1L]));
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererDetails(mb177, script, out var details177));
        Assert.Equal(1, details177.RenderingMode);
        Assert.True(details177.AccurateGbufferNormals);
        Assert.False(details177.IntermediateTextureMode);

        using var clone2 = sf.reader.Clone();
        var mb170 = new MonoBehaviour(new ObjectReader(clone2, sf, sf.ObjectInfoDic[2L]));
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererDetails(mb170, script, out var details170));
        Assert.Equal(1, details170.RenderingMode);
        Assert.False(details170.AccurateGbufferNormals);
        Assert.True(details170.IntermediateTextureMode);
    }

    [Fact]
    public void PlayerRenderPipelineSettings_Graphics2023_2EmptyMap_DoesNotMisreadDirectPPtr()
    {
        byte[] g2023Empty = BuildBytes(w =>
        {
            w.Write(new byte[7 * 16]);      // 7 built-in shaders
            w.Write(0);                     // videoShadersIncludeMode
            w.Write(0); w.Write(0); w.Write(0);
            WritePPtr(w, 0, 0);             // sprites default material
            WritePPtr(w, 0, 555L);          // m_CustomRenderPipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sort + 3 tier structs
            w.Write(0);                     // platform tier count = 0
            w.Write(new byte[12]);          // aligned flags
            w.Write(0);                     // empty m_SRPDefaultSettings map count = 0 at exact end
        });

        using var manager = new AssetsManager();
        var sf = LoadSerializedFileBytes(manager, "globalgamemanagers", BuildStrippedSerializedFile(
            "2023.2.20f1", BuildTarget.StandaloneWindows64,
            [(ClassIDType.GraphicsSettings, Graphics2023_2Hash, -1)],
            [(1L, 0, g2023Empty)],
            ["globalgamemanagers.assets"]));
        var snap = PlayerRenderPipelineSettings.ReadGraphicsSettingsSnapshot(sf, manager.TypeTreeStore);
        Assert.Equal(555L, snap.CustomRenderPipeline!.m_PathID);
        Assert.Empty(snap.SrpDefaultSettings);
        Assert.Null(snap.CurrentGlobalSettings);
        Assert.Equal(SettingProvenance.SerializedProven, snap.GlobalSettingsProvenance);
    }

    [Fact]
    public void AdditionalLightShadowPass_WithoutDirectionalShadowCaster_ExecutesCleanlyLiveD3D11()
    {
        Assert.True(OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());
        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        var (groundVerts, groundIdx) = CreateQuadMesh(12f, 12f);
        var (boxVerts, boxIdx) = CreateBoxMesh(1f, 2f, 1f);
        renderer.AddMesh(1, groundVerts, groundIdx);
        renderer.AddMesh(2, boxVerts, boxIdx);
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(new NVec4(0.8f, 0.8f, 0.8f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), Metallic: 0f, Smoothness: 0.2f));
        renderer.SetFallbackMaterial(2, new FallbackPbrMaterialData(new NVec4(0.7f, 0.4f, 0.25f, 1f), NVec4.Zero, new NVec4(1f, 1f, 0f, 0f), Metallic: 0f, Smoothness: 0.3f));

        var eye = new NVec3(0f, 6f, 8f);
        var view = NMatrix.CreateLookAt(eye, new NVec3(0f, 0.5f, 0f), NVec3.UnitY);
        var proj = NMatrix.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);

        var spot = new Scene3DLightInfo(
            "SpotCaster", LightType.Spot, new NVec3(-2f, 5f, 2f), new NVec3(1f, 0.9f, 0.75f), 8f, 24f,
            IsEnabled: true, DirectionRH: NVec3.Normalize(new NVec3(0.4f, -1f, -0.4f)), SpotAngle: 60f,
            ShadowType: 2, ShadowStrength: 1f, ShadowBias: 0.05f, ShadowNormalBias: 0.4f);
        var point = new Scene3DLightInfo(
            "PointCaster", LightType.Point, new NVec3(2f, 3f, 1f), new NVec3(0.6f, 0.8f, 1f), 4f, 16f,
            IsEnabled: true, ShadowType: 2, ShadowStrength: 1f);
        var env = new Scene3DEnvironmentInfo
        {
            HasRenderSettings = true,
            AmbientMode = 3,
            AmbientSkyColor = new NVec3(0.15f, 0.15f, 0.18f),
            AmbientIntensity = 1f,
            ShadowSettings = new Scene3DShadowSettingsInfo(80f, 1, 0.25f, new NVec3(0.067f, 0.2f, 0.467f), 0.1f, 1024, 512, true, 1, 0, IsOriginalData: true)
        };
        var lighting = new Scene3DEffectiveLighting(
            NVec3.UnitY, NVec3.Zero, -NVec3.UnitY, NVec3.Zero, new NVec3(0.12f, 0.12f, 0.15f),
            UsingSceneLights: true, "PunctualOnly")
        {
            MainLightInfo = null,
            AdditionalLights = [spot, point],
            UseSceneLights = true,
            Environment = env
        };
        var draws = new List<Scene3DShaderDraw>
        {
            new(1, 1, 1, NMatrix.Identity, 10f, IsFallbackPbr: true, CastShadows: 0, ReceiveShadows: 1),
            new(2, 2, 2, NMatrix.CreateTranslation(0f, 1f, 0f), 8f, IsFallbackPbr: true, CastShadows: 1, ReceiveShadows: 1)
        };
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = true, EnableSkybox = false, EnableFog = false, RequireCpuReadback = true };

        var frame = renderer.Render(draws, view, proj, eye, 128, 128, 0f, CancellationToken.None, opts, lighting, 0.1f, 100f);
        Assert.Equal(128 * 128 * 4, frame.RgbaPixels.Length);
        Assert.True(ComputeAverageLuminance(frame.RgbaPixels) > 1.0);
    }

    [Fact]
    public void Light_Unity2017_3Plus_NoTarget_Reads20ByteBakingOutputAndPreservesCullingMask()
    {
        const uint expectedMask = 0x00001234u;
        byte[] payloadWithBaking = BuildBytes(w =>
        {
            w.Write(0u);                          // Object m_ObjectHideFlags
            WritePPtr(w, 0, 0);                   // EditorExtension m_PrefabParentObject
            WritePPtr(w, 0, 0);                   // EditorExtension m_PrefabInternal
            WritePPtr(w, 0, 100);                 // m_GameObject
            w.Write((byte)1); w.Write(new byte[3]); // m_Enabled
            w.Write((int)LightType.Spot);         // m_Type
            w.Write(1f); w.Write(0.8f); w.Write(0.6f); w.Write(1f); // m_Color
            w.Write(3.5f);                        // m_Intensity
            w.Write(20f);                         // m_Range
            w.Write(50f);                         // m_SpotAngle
            w.Write(8f);                          // m_CookieSize
            w.Write(2); w.Write(2); w.Write(1024); // m_Shadows type, res, customRes
            w.Write(0.9f); w.Write(0.05f); w.Write(0.4f); w.Write(0.2f); // strength, bias, normalBias, near
            WritePPtr(w, 0, 0);                   // m_Cookie
            w.Write((byte)0); w.Write(new byte[3]); // m_DrawHalo (aligned)
            w.Write(1);                           // m_BakingOutput.m_ProbeOcclusionLightIndex
            w.Write(2);                           // m_BakingOutput.m_OcclusionMaskChannel
            w.Write(LightBakingOutput.Mixed);     // m_BakingOutput.m_LightmapBakeType
            w.Write(2);                           // m_BakingOutput.m_MixedLightingMode
            w.Write((byte)1); w.Write(new byte[3]); // m_BakingOutput.m_IsBaked (aligned)
            WritePPtr(w, 0, 0);                   // m_Flare
            w.Write(1);                           // m_RenderMode
            w.Write(expectedMask);                // m_CullingMask
            w.Write(LightBakingOutput.Mixed);     // m_Lightmapping
            w.Write(0);                           // m_LightShadowCasterMode
            w.Write(1f); w.Write(1f);             // m_AreaSize
            w.Write(1.5f);                        // m_BounceIntensity
            w.Write(6500f);                       // m_ColorTemperature
            w.Write((byte)1); w.Write(new byte[3]); // m_UseColorTemperature (aligned)
            w.Write(0.25f);                       // m_ShadowRadius
            w.Write(1.5f);                        // m_ShadowAngle
        });

        using (var reader = CreateStrippedObjectReader(payloadWithBaking, ClassIDType.Light, "00000000000000000000000000000000", "2018.4.36f1", BuildTarget.NoTarget))
        {
            var light = new Light(reader);
            Assert.False(light.IsTruncated);
            Assert.True(light.m_BakingOutput.m_IsBaked);
            Assert.Equal(1, light.m_BakingOutput.m_ProbeOcclusionLightIndex);
            Assert.Equal(2, light.m_BakingOutput.m_OcclusionMaskChannel);
            Assert.Equal(LightBakingOutput.Mixed, light.m_BakingOutput.m_LightmapBakeType);
            Assert.Equal(expectedMask, light.m_CullingMask);
            Assert.Equal(1.5f, light.m_BounceIntensity, precision: 3);
        }

        byte[] payloadWithoutBaking = BuildBytes(w =>
        {
            w.Write(0u);                          // Object m_ObjectHideFlags
            WritePPtr(w, 0, 0);                   // EditorExtension m_PrefabParentObject
            WritePPtr(w, 0, 0);                   // EditorExtension m_PrefabInternal
            WritePPtr(w, 0, 100);
            w.Write((byte)1); w.Write(new byte[3]);
            w.Write((int)LightType.Point);
            w.Write(1f); w.Write(1f); w.Write(1f); w.Write(1f);
            w.Write(2f);
            w.Write(15f);
            w.Write(30f);
            w.Write(10f);
            w.Write(0); w.Write(-1); w.Write(-1);
            w.Write(1f); w.Write(0.05f); w.Write(0.4f); w.Write(0.2f);
            WritePPtr(w, 0, 0);
            w.Write((byte)0); w.Write(new byte[3]);
            WritePPtr(w, 0, 0);
            w.Write(0);
            w.Write(expectedMask);
            w.Write(LightBakingOutput.Realtime);
            w.Write(0);
            w.Write(1f); w.Write(1f);
            w.Write(1.25f);
            w.Write(6570f);
            w.Write((byte)0); w.Write(new byte[3]);
            w.Write(0f);
            w.Write(0f);
        });

        using (var readerNoBake = CreateStrippedObjectReader(payloadWithoutBaking, ClassIDType.Light, "00000000000000000000000000000000", "2018.4.36f1", BuildTarget.NoTarget))
        {
            var lightNoBake = new Light(readerNoBake);
            Assert.False(lightNoBake.IsTruncated);
            Assert.False(lightNoBake.m_BakingOutput.m_IsBaked);
            Assert.Equal(expectedMask, lightNoBake.m_CullingMask);
            Assert.Equal(1.25f, lightNoBake.m_BounceIntensity, precision: 3);
        }
    }

    [Fact]
    public void ShadowUniforms_StageClassificationAndDynamicLightingKeys_IncludeAllCascadeAndShadowColorKeys()
    {
        string[] expectedKeys =
        [
            "unity_ShadowSplitSpheres0",
            "unity_ShadowSplitSpheres1",
            "unity_ShadowSplitSpheres2",
            "unity_ShadowSplitSpheres3",
            "unity_ShadowSplitSqRadii",
            "_MainLightShadowFadeParams",
            "unity_ShadowColor"
        ];

        var dynamicField = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetField(
            "DynamicLightingKeys",
            BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(dynamicField);
        var dynamicKeys = (string[])dynamicField!.GetValue(null)!;

        var emptyPass = new LegacyShaderPreviewPass(
            "Test/Shadow", "Forward", "UniversalForward", [],
            new ShaderPreviewState(),
            new ShaderPreviewStage([], [], []),
            new ShaderPreviewStage([], [], []));
        var emptyDraw = new ShaderPreviewDraw(emptyPass, new ShaderPreviewLight(NVec3.UnitY, NVec3.One));
        var emptyScene = new ShaderPreviewScene(
            "Test/Shadow", ShaderPreviewGeometry.Sphere, false, [emptyDraw], NVec3.Zero, [],
            new Dictionary<string, NVec4>(StringComparer.Ordinal),
            new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            [], BuiltInLightingPass.None, null, new HashSet<string>(StringComparer.Ordinal));

        foreach (string key in expectedKeys)
        {
            Assert.Contains(key, dynamicKeys);
            var param = new ShaderPreviewParameter(key, 0, 1, 4, false, 1, 0);
            Assert.True(D3D11ShaderPreviewRenderer.SceneRenderer.IsFrameDependentParameter(param, emptyScene, emptyDraw),
                $"Expected {key} to be classified as frame-dependent.");
        }
    }

    [Fact]
    public void HdrpSky_AmbientModeZeroWithZeroProbe_DoesNotHijackIblWithBuiltinAmbientSkyColor()
    {
        Assert.True(OperatingSystem.IsWindows() && D3D11PreviewDevice.IsSupportedOnCurrentHost());
        using var device = new D3D11PreviewDevice();
        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(device);

        var resolveMethod = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetMethod(
            "ResolveHdrpFrameEnvironment",
            BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(resolveMethod);
        var frameCtxType = typeof(D3D11ShaderPreviewRenderer.SceneRenderer).GetNestedType("SceneFrameContext", BindingFlags.NonPublic)!;

        object InvokeResolve(float[] ambientProbe)
        {
            var env = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = PlayerRenderPipelineSettings.HighDefinition,
                HasRenderSettings = true,
                AmbientMode = 0,
                AmbientIntensity = 1f,
                AmbientSkyColor = new NVec3(1f, 0f, 0f),
                AmbientEquatorColor = new NVec3(0.5f, 0f, 0f),
                AmbientGroundColor = new NVec3(0.25f, 0f, 0f),
                AmbientProbeSh = ambientProbe
            };
            var lighting = new Scene3DEffectiveLighting(
                NVec3.UnitY, NVec3.One, -NVec3.UnitY, NVec3.Zero, NVec3.Zero, UsingSceneLights: true, "hdrp")
            {
                UseSceneLights = true,
                Environment = env
            };
            var frameCtx = Activator.CreateInstance(frameCtxType)!;
            frameCtxType.GetField("Eye")!.SetValue(frameCtx, new NVec3(0f, 2f, 5f));
            frameCtxType.GetField("SceneLighting")!.SetValue(frameCtx, lighting);
            frameCtxType.GetField("Options")!.SetValue(frameCtx, Scene3DShaderRenderOptions.UnifiedDefault);
            using (device.EnterContextScope())
            {
                resolveMethod!.Invoke(renderer, [frameCtx, CancellationToken.None]);
            }
            return frameCtx;
        }

        var zeroCtx = InvokeResolve(new float[SphericalHarmonicsL2.CoefficientCount]);
        Assert.False((bool)frameCtxType.GetField("HasHdrpLightingIbl")!.GetValue(zeroCtx)!);
        Assert.Equal(default(UnityShaderShVectors), (UnityShaderShVectors)frameCtxType.GetField("AmbientSh")!.GetValue(zeroCtx)!);
        Assert.Equal(NVec3.Zero, (NVec3)frameCtxType.GetField("AmbientSkyLinear")!.GetValue(zeroCtx)!);

        var authoredProbe = new float[SphericalHarmonicsL2.CoefficientCount];
        authoredProbe[0] = 0.5f;
        authoredProbe[9] = 0.6f;
        authoredProbe[18] = 0.7f;
        var validCtx = InvokeResolve(authoredProbe);
        Assert.True((bool)frameCtxType.GetField("HasHdrpLightingIbl")!.GetValue(validCtx)!);
        var sh = (UnityShaderShVectors)frameCtxType.GetField("AmbientSh")!.GetValue(validCtx)!;
        Assert.True(sh.ShAr.W > 0f && sh.ShAg.W > 0f && sh.ShAb.W > 0f);
    }

    [Fact]
    public void PlayerRenderPipelineSettings_TailRemaining16WithPrepassExtra4_DecodesAccurateNormalsAndIntermediateTexMode()
    {
        byte[] BuildUrd(int accurateNormals, int intermediateTexMode) => BuildBytes(w =>
        {
            WritePPtr(w, 0, 0);
            w.Write(1);
            WritePPtr(w, 0, 100);
            w.Write(0);
            for (int i = 0; i < 9; i++) WritePPtr(w, 0, 10 + i);
            w.Write(1);
            WritePPtr(w, 0, 888);
            w.Write(1);
            w.Write(9001L);
            w.Write(0);
            WritePPtr(w, 0, 200);
            WritePPtr(w, 0, 201);
            w.Write(4);
            w.Write(0xFFFFFFFFu);
            w.Write(0x00000FFFu);
            w.Write(0x000000FFu);
            w.Write(0); w.Write(0); w.Write(3); w.Write(0); w.Write(0); w.Write(0);
            w.Write(1);
            w.Write(1);
            w.Write(0);
            w.Write(0);
            w.Write(0);
            w.Write(1);
            w.Write(accurateNormals);
            w.Write(intermediateTexMode);
        });

        using var manager = new AssetsManager();
        var sf = LoadSerializedFileBytes(manager, "globalgamemanagers.assets", BuildStrippedSerializedFile(
            "6000.7.0f1", BuildTarget.StandaloneWindows64,
            [(ClassIDType.MonoBehaviour, "33333333333333333333333333333333", 0), (ClassIDType.MonoBehaviour, "44444444444444444444444444444444", 1)],
            [(1L, 0, BuildUrd(1, 1)), (2L, 1, BuildUrd(0, 1))],
            []));
        AddMonoScript(sf, 100L, "UniversalRendererData", PlayerRenderPipelineSettings.UniversalNamespace, "Unity.RenderPipelines.Universal.Runtime");
        var script = (MonoScript)sf.ObjectsDic[100L];

        using var clone1 = sf.reader.Clone();
        var mb1 = new MonoBehaviour(new ObjectReader(clone1, sf, sf.ObjectInfoDic[1L]));
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererDetails(mb1, script, out var details1));
        Assert.Equal(1, details1.RenderingMode);
        Assert.True(details1.AccurateGbufferNormals);
        Assert.True(details1.IntermediateTextureMode);

        using var clone2 = sf.reader.Clone();
        var mb2 = new MonoBehaviour(new ObjectReader(clone2, sf, sf.ObjectInfoDic[2L]));
        Assert.True(PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererDetails(mb2, script, out var details2));
        Assert.Equal(1, details2.RenderingMode);
        Assert.False(details2.AccurateGbufferNormals);
        Assert.True(details2.IntermediateTextureMode);
    }

    [Fact]
    public void QualitySettings_PlatformFallbackKeys_ResolveGameCoreScarlettAppleTvAndSwitch2()
    {
        byte[] BuildWithPlatformKeys((string Key, int Index)[] entries) => BuildBytes(w =>
        {
            w.Write(0);
            w.Write(2);
            foreach (string name in new[] { "Low", "High" })
            {
                WriteAlignedString(w, name);
                w.Write(2); w.Write(2); w.Write(2); w.Write(1); w.Write(4);
                w.Write(100f); w.Write(3f); w.Write(0.333f);
                w.Write(0.067f); w.Write(0.2f); w.Write(0.467f);
                w.Write(0);
                w.Write(new byte[8]);
                w.Write(0);
                w.Write(0);
                w.Write(4);
                w.Write(new byte[16]);
                w.Write(new byte[8]);
                w.Write(1.0f);
                w.Write(1.0f);
                w.Write(0);
                w.Write(new byte[4 + 7 * 4 + 4 + 4]);
                WritePPtr(w, 0, 500L);
                w.Write(new byte[9 * 4]);
            }
            w.Write(0);
            w.Write(entries.Length);
            foreach (var (key, index) in entries)
            {
                WriteAlignedString(w, key);
                w.Write(index);
            }
        });

        byte[] fallbackPayload = BuildWithPlatformKeys([("GameCoreScarlett", 1), ("Apple TV", 0), ("Switch", 0)]);
        using (var reader = CreateStrippedObjectReader(fallbackPayload, ClassIDType.QualitySettings, QualityMeshLodThresholdHash, "6000.3.6f1", BuildTarget.StandaloneWindows64))
        {
            var qs = new QualitySettings(reader);
            Assert.False(qs.IsTruncated);
            Assert.Equal(1, qs.ResolveActiveQualityIndex(BuildTarget.GameCoreXboxSeries));
            Assert.Equal(0, qs.ResolveActiveQualityIndex(BuildTarget.tvOS));
            Assert.Equal(0, qs.ResolveActiveQualityIndex(BuildTarget.Switch2));
        }

        byte[] switch2PriorityPayload = BuildWithPlatformKeys([("Switch", 0), ("Nintendo Switch 2", 1)]);
        using (var reader = CreateStrippedObjectReader(switch2PriorityPayload, ClassIDType.QualitySettings, QualityMeshLodThresholdHash, "6000.3.6f1", BuildTarget.StandaloneWindows64))
        {
            var qs = new QualitySettings(reader);
            Assert.False(qs.IsTruncated);
            Assert.Equal(1, qs.ResolveActiveQualityIndex(BuildTarget.Switch2));
        }
    }
}
