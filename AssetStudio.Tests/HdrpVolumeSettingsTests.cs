#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Indexing;
using AssetStudio.Models;
using Xunit;
using Mat4 = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class HdrpVolumeSettingsTests
{
    [Fact]
    public void Evaluate_NullStack_ReturnsOfficialHdrp14Defaults()
    {
        var state = HdrpVolumeSettings.Evaluate(null, Vec3.Zero);

        Assert.Equal(Scene3DHdrpSkyType.None, state.SkyType);
        Assert.Equal(Scene3DHdrpSkyAmbientMode.Dynamic, state.SkyAmbientMode);
        Assert.Equal(0f, state.SkyIntensityMultiplier);
        Assert.Equal(1f, state.IndirectLighting.IndirectDiffuseMultiplier);
        Assert.Equal(255u, state.IndirectLighting.IndirectDiffuseLayers);
        Assert.Equal(1f, state.IndirectLighting.ReflectionLightingMultiplier);
        Assert.Equal(255u, state.IndirectLighting.ReflectionLayers);
        Assert.Equal(1f, state.IndirectLighting.ReflectionProbeIntensityMultiplier);
        Assert.Equal(Scene3DHdrpExposureMode.Fixed, state.Exposure.Mode);
        Assert.Equal(0f, state.Exposure.EffectiveEv100);
        Assert.Equal(1f / 1.2f, state.Exposure.ExposureMultiplier, precision: 5);
        Assert.Equal(1.2f, state.Exposure.InverseExposureMultiplier, precision: 5);
        Assert.Equal(Scene3DHdrpTonemappingMode.None, state.TonemappingMode);
        Assert.Equal(0f, state.ColorAdjustments.PostExposure);
        Assert.Equal(0f, state.ColorAdjustments.Contrast);
        Assert.Equal(Vec3.One, state.ColorAdjustments.ColorFilter);
        Assert.Equal(0f, state.ColorAdjustments.HueShift);
        Assert.Equal(0f, state.ColorAdjustments.Saturation);
        Assert.True(state.Shadows.InterCascadeBorders);
        Assert.Equal(500f, state.Shadows.MaxShadowDistance);
        Assert.Equal(1f, state.Shadows.DirectionalTransmissionMultiplier);
        Assert.Equal(4, state.Shadows.CascadeShadowSplitCount);
        Assert.Equal(0.05f, state.Shadows.CascadeShadowSplit0, precision: 5);
        Assert.Equal(0.15f, state.Shadows.CascadeShadowSplit1, precision: 5);
        Assert.Equal(0.3f, state.Shadows.CascadeShadowSplit2, precision: 5);
        Assert.Equal(0.2f, state.Shadows.CascadeShadowBorder0, precision: 5);
        Assert.Equal(0.2f, state.Shadows.CascadeShadowBorder1, precision: 5);
        Assert.Equal(0.2f, state.Shadows.CascadeShadowBorder2, precision: 5);
        Assert.Equal(0.2f, state.Shadows.CascadeShadowBorder3, precision: 5);
        Assert.False(state.Fog.Enabled);
        Assert.Equal(1, state.Fog.ColorMode);
        Assert.Equal(5000f, state.Fog.MaxFogDistance);
        Assert.Equal(400f, state.Fog.MeanFreePath);
        Assert.Equal(0f, state.Bloom.Threshold);
        Assert.Equal(0f, state.Bloom.Intensity);
        Assert.Equal(0.7f, state.Bloom.Scatter, precision: 5);
        Assert.Equal(0, state.Vignette.Mode);
        Assert.Equal(new Vec2(0.5f, 0.5f), state.Vignette.Center);
        Assert.Equal(0f, state.Vignette.Intensity);
        Assert.Equal(0.2f, state.Vignette.Smoothness, precision: 5);
        Assert.Equal(1f, state.Vignette.Opacity);
        Assert.Equal(0f, state.AmbientOcclusion.Intensity);
        Assert.Equal(2.0f, state.AmbientOcclusion.Radius, precision: 5);
        Assert.Equal(6, state.AmbientOcclusion.StepCount);
        Assert.Equal(40, state.AmbientOcclusion.MaximumRadiusInPixels);
        Assert.False(state.ContactShadows.Enable);
        Assert.Equal(0.15f, state.ContactShadows.Length, precision: 5);
        Assert.Equal(10, state.ContactShadows.SampleCount);
        Assert.Equal(2, state.Exposure.MeteringMode);
        Assert.Equal(1, state.Exposure.AdaptationMode);
        Assert.Equal(3f, state.Exposure.AdaptationSpeedDarkToLight);
        Assert.Equal(1f, state.Exposure.AdaptationSpeedLightToDark);
        Assert.Equal(40f, state.Exposure.HistogramLowPercent);
        Assert.Equal(90f, state.Exposure.HistogramHighPercent);
        Assert.Equal(0, state.Exposure.TargetMidGray);
        Assert.Equal(12.5f, HdrpVolumeSettings.ComputeExposureCalibrationK(0));
        Assert.Equal(14.0f, HdrpVolumeSettings.ComputeExposureCalibrationK(1));
        Assert.Equal(18.0f, HdrpVolumeSettings.ComputeExposureCalibrationK(2));
    }

    [Fact]
    public void Evaluate_ShadowSettings_AppliesDefaultProfileAndBlendsLocalVolumeOverrides()
    {
        var defaultProfile = new Scene3DHdrpVolume(
            IsGlobal: true, Priority: float.NegativeInfinity, Weight: 1f, BlendDistance: 0f, Layer: 0,
            ShadowSettings: new Scene3DHdrpShadowSettingsOverride(
                InterCascadeBorders: true,
                MaxShadowDistance: 35f,
                CascadeShadowSplitCount: 2,
                CascadeShadowBorder0: 0.05f,
                CascadeShadowBorder1: 0.1f));

        // Without scene volumes, DefaultProfile overrides C# defaults while preserving non-overridden splits
        var defaultOnly = HdrpVolumeSettings.Evaluate(new Scene3DHdrpVolumeStack(defaultProfile, []), Vec3.Zero);
        Assert.Equal(35f, defaultOnly.Shadows.MaxShadowDistance, precision: 5);
        Assert.Equal(2, defaultOnly.Shadows.CascadeShadowSplitCount);
        Assert.Equal(0.05f, defaultOnly.Shadows.CascadeShadowSplit0, precision: 5);
        Assert.Equal(0.15f, defaultOnly.Shadows.CascadeShadowSplit1, precision: 5);
        Assert.Equal(0.3f, defaultOnly.Shadows.CascadeShadowSplit2, precision: 5);
        Assert.Equal(0.05f, defaultOnly.Shadows.CascadeShadowBorder0, precision: 5);
        Assert.Equal(0.1f, defaultOnly.Shadows.CascadeShadowBorder1, precision: 5);
        Assert.Equal(0.2f, defaultOnly.Shadows.CascadeShadowBorder2, precision: 5);

        // Local volume overrides DefaultProfile inside its BoxCollider and blends across BlendDistance
        var localCollider = new Scene3DVolumeCollider(
            Center: new Vec3(20f, 0f, 0f),
            Rotation: Quat.Identity,
            Extents: new Vec3(2f, 2f, 2f),
            Radius: 0f);
        var localVol = new Scene3DHdrpVolume(
            IsGlobal: false, Priority: 10f, Weight: 1f, BlendDistance: 4f, Layer: 0,
            Colliders: [localCollider],
            ShadowSettings: new Scene3DHdrpShadowSettingsOverride(
                InterCascadeBorders: false,
                MaxShadowDistance: 100f,
                DirectionalTransmissionMultiplier: 0.5f,
                CascadeShadowSplitCount: 4,
                CascadeShadowSplit0: 0.125f,
                CascadeShadowSplit1: 0.375f,
                CascadeShadowSplit2: 0.8f,
                CascadeShadowBorder0: 0.125f,
                CascadeShadowBorder1: 0.55f,
                CascadeShadowBorder2: 1f,
                CascadeShadowBorder3: 1f));

        var stack = new Scene3DHdrpVolumeStack(defaultProfile, [localVol]);

        // Outside local blend range (x=0, dist to box face x=18 is 18 > 4) -> DefaultProfile applies
        var outside = HdrpVolumeSettings.Evaluate(stack, Vec3.Zero, volumeLayerMask: 1u);
        Assert.Equal(35f, outside.Shadows.MaxShadowDistance, precision: 4);
        Assert.Equal(2, outside.Shadows.CascadeShadowSplitCount);
        Assert.True(outside.Shadows.InterCascadeBorders);

        // Halfway in blend range (x=16, dist=2, blend=4 -> w=0.75)
        var half = HdrpVolumeSettings.Evaluate(stack, new Vec3(16f, 0f, 0f), volumeLayerMask: 1u);
        Assert.Equal(83.75f, half.Shadows.MaxShadowDistance, precision: 4);
        Assert.Equal(3, half.Shadows.CascadeShadowSplitCount);
        Assert.Equal(0.625f, half.Shadows.DirectionalTransmissionMultiplier, precision: 4);

        // Inside local volume (x=20 -> w=1)
        var inside = HdrpVolumeSettings.Evaluate(stack, new Vec3(20f, 0f, 0f), volumeLayerMask: 1u);
        Assert.False(inside.Shadows.InterCascadeBorders);
        Assert.Equal(100f, inside.Shadows.MaxShadowDistance, precision: 4);
        Assert.Equal(4, inside.Shadows.CascadeShadowSplitCount);
        Assert.Equal(0.125f, inside.Shadows.CascadeShadowSplit0, precision: 5);
        Assert.Equal(0.375f, inside.Shadows.CascadeShadowSplit1, precision: 5);
        Assert.Equal(0.8f, inside.Shadows.CascadeShadowSplit2, precision: 5);
        Assert.Equal(1f, inside.Shadows.CascadeShadowBorder3, precision: 5);
    }

    [Fact]
    public void ComputeDecalProjectorTransform_HandlesScaleModeNegativeScaleAndNonZeroOffset()
    {
        // 1. ScaleInvariant ignores hierarchy lossyScale, projects along +Z (box -Y), and applies pivot offset
        HdrpVolumeSettings.ComputeDecalProjectorTransform(
            worldPosLH: new Vec3(10f, 20f, 30f),
            worldRotLH: Quat.Identity,
            lossyScaleLH: new Vec3(5f, 6f, 7f),
            scaleMode: 0,
            size: new Vec3(2f, 4f, 6f), // W=2 (X), H=4 (Y), Depth=6 (Z)
            offset: new Vec3(1f, 2f, 3f),
            out var d2wInv,
            out var rotInv,
            out var minInv,
            out var maxInv,
            out var centerInv,
            out float radiusInv);

        Assert.True(d2wInv.GetDeterminant() > 0f);
        AssertVec3Equal(new Vec3(11f, 22f, 33f), centerInv);
        Assert.Equal(0.5f * MathF.Sqrt(2f * 2f + 4f * 4f + 6f * 6f), radiusInv, precision: 4);
        AssertVec3Equal(new Vec3(10f, 20f, 30f), minInv);
        AssertVec3Equal(new Vec3(12f, 24f, 36f), maxInv);
        // Box +Y is opposite projection (+Z), so box +Y points along -Z
        var rotMatInv = Mat4.CreateFromQuaternion(rotInv);
        AssertVec3Equal(new Vec3(1f, 0f, 0f), new Vec3(rotMatInv.M11, rotMatInv.M12, rotMatInv.M13));
        AssertVec3Equal(new Vec3(0f, 0f, -1f), new Vec3(rotMatInv.M21, rotMatInv.M22, rotMatInv.M23));
        AssertVec3Equal(new Vec3(0f, 1f, 0f), new Vec3(rotMatInv.M31, rotMatInv.M32, rotMatInv.M33));

        // 2. InheritFromHierarchy scales size & offset by lossyScale
        HdrpVolumeSettings.ComputeDecalProjectorTransform(
            worldPosLH: Vec3.Zero,
            worldRotLH: Quat.Identity,
            lossyScaleLH: new Vec3(2f, 3f, 4f),
            scaleMode: 1,
            size: new Vec3(1f, 1f, 1f),
            offset: new Vec3(1f, 2f, 3f),
            out var d2wInherit,
            out _,
            out _,
            out _,
            out var centerInherit,
            out float radiusInherit);

        Assert.True(d2wInherit.GetDeterminant() > 0f);
        AssertVec3Equal(new Vec3(2f, 6f, 12f), centerInherit);
        Assert.Equal(0.5f * MathF.Sqrt(4f + 9f + 16f), radiusInherit, precision: 4);

        // 3. InheritFromHierarchy with negative Z scale flips rotAdj (+PI/2), preserves offset sign and positive determinant
        HdrpVolumeSettings.ComputeDecalProjectorTransform(
            worldPosLH: Vec3.Zero,
            worldRotLH: Quat.Identity,
            lossyScaleLH: new Vec3(1f, 1f, -1f),
            scaleMode: 1,
            size: new Vec3(2f, 4f, 6f),
            offset: new Vec3(1f, 2f, 3f),
            out var d2wNegZ,
            out var rotNegZ,
            out _,
            out _,
            out var centerNegZ,
            out _);

        Assert.True(d2wNegZ.GetDeterminant() > 0f);
        AssertVec3Equal(new Vec3(1f, 2f, -3f), centerNegZ);
        var rotMatNegZ = Mat4.CreateFromQuaternion(rotNegZ);
        AssertVec3Equal(new Vec3(0f, 0f, 1f), new Vec3(rotMatNegZ.M21, rotMatNegZ.M22, rotMatNegZ.M23));

        // 4. InheritFromHierarchy with negative X scale preserves positive determinant (so backface culling works)
        HdrpVolumeSettings.ComputeDecalProjectorTransform(
            worldPosLH: Vec3.Zero,
            worldRotLH: Quat.CreateFromAxisAngle(Vec3.UnitY, MathF.PI * 0.25f),
            lossyScaleLH: new Vec3(-2f, 1f, 1f),
            scaleMode: 1,
            size: new Vec3(2f, 2f, 2f),
            offset: Vec3.Zero,
            out var d2wNegX,
            out _,
            out var minRot,
            out var maxRot,
            out _,
            out _);

        Assert.True(d2wNegX.GetDeterminant() > 0f);
        // Tight AABB must enclose all 8 corners of [-0.5, 0.5]^3
        for (int cx = -1; cx <= 1; cx += 2)
        for (int cy = -1; cy <= 1; cy += 2)
        for (int cz = -1; cz <= 1; cz += 2)
        {
            var corner = Vec3.Transform(new Vec3(0.5f * cx, 0.5f * cy, 0.5f * cz), d2wNegX);
            Assert.True(corner.X >= minRot.X - 1e-4f && corner.X <= maxRot.X + 1e-4f);
            Assert.True(corner.Y >= minRot.Y - 1e-4f && corner.Y <= maxRot.Y + 1e-4f);
            Assert.True(corner.Z >= minRot.Z - 1e-4f && corner.Z <= maxRot.Z + 1e-4f);
        }
    }

    [Fact]
    public void ComputeDecalProjectorDrawParams_PacksSwappedNormalToWorldAngleFadeAndDistanceCull()
    {
        HdrpVolumeSettings.ComputeDecalProjectorTransform(
            worldPosLH: new Vec3(0f, 0f, 10f),
            worldRotLH: Quat.Identity,
            lossyScaleLH: Vec3.One,
            scaleMode: 0,
            size: new Vec3(2f, 2f, 2f),
            offset: Vec3.Zero,
            out var decalToWorld,
            out var resolvedRot,
            out var boundsMin,
            out var boundsMax,
            out var center,
            out float radius);

        var projector = new Scene3DHdrpDecalProjectorInfo(
            Name: "TestDecal",
            GameObjectPathId: 100L,
            Layer: 0,
            MaterialName: "DecalMat",
            MaterialSourceFileName: "CAB-mat",
            MaterialOriginalPath: null,
            MaterialPathId: 200L,
            DecalToWorldLH: decalToWorld,
            ResolvedRotationLH: resolvedRot,
            WorldBoundsMinLH: boundsMin,
            WorldBoundsMaxLH: boundsMax,
            BoundingCenterLH: center,
            BoundingRadius: radius,
            DrawDistance: 50f,
            FadeScale: 0.5f,
            StartAngleFade: 18f,
            EndAngleFade: 108f,
            UVScale: new Vec2(2f, 3f),
            UVBias: new Vec2(0.25f, 0.75f),
            FadeFactor: 0.8f,
            DecalLayerMask: 0x5u,
            AffectsTransparency: false,
            ScaleMode: 0,
            Size: new Vec3(2f, 2f, 2f),
            Offset: Vec3.Zero);

        // Inside close range -> fadeDist = 1, combined fade = 0.8 * 0.5 = 0.4
        Assert.True(HdrpVolumeSettings.ComputeDecalProjectorDrawParams(
            in projector,
            eyeUnity: new Vec3(0f, 0f, 10f),
            globalDrawDistance: 1000f,
            materialDecalBlend: 0.5f,
            out var normalToWorld,
            out float effectiveFade));

        Assert.Equal(0.4f, effectiveFade, precision: 5);
        // Verify Y/Z row swap in _NormalToWorld:
        // Row1 = (boxX, uvScale.X) = (1, 0, 0, 2)
        // Row2 = (boxZ, uvScale.Y) = (0, 1, 0, 3)
        // Row3 = (boxY, uvBias.X)  = (0, 0, -1, 0.25)
        // Row4 = (fade, angleFadeX, angleFadeY, uvBias.Y)
        Assert.Equal(1f, normalToWorld.M11, precision: 5);
        Assert.Equal(0f, normalToWorld.M12, precision: 5);
        Assert.Equal(0f, normalToWorld.M13, precision: 5);
        Assert.Equal(2f, normalToWorld.M14, precision: 5);

        Assert.Equal(0f, normalToWorld.M21, precision: 5);
        Assert.Equal(1f, normalToWorld.M22, precision: 5);
        Assert.Equal(0f, normalToWorld.M23, precision: 5);
        Assert.Equal(3f, normalToWorld.M24, precision: 5);

        Assert.Equal(0f, normalToWorld.M31, precision: 5);
        Assert.Equal(0f, normalToWorld.M32, precision: 5);
        Assert.Equal(-1f, normalToWorld.M33, precision: 5);
        Assert.Equal(0.25f, normalToWorld.M34, precision: 5);

        // s = 18/180 = 0.1, e = 108/180 = 0.6, r = 0.5 -> angleFadeX = (2/9)/0.5 = 4/9, angleFadeY = (0.6 - 0.5)/0.5 = 0.2
        Assert.Equal(0.4f, normalToWorld.M41, precision: 5);
        Assert.Equal(4f / 9f, normalToWorld.M42, precision: 5);
        Assert.Equal(0.2f, normalToWorld.M43, precision: 5);
        Assert.Equal(0.75f, normalToWorld.M44, precision: 5);

        // Angle fade disabled when StartAngleFade == 180 -> angleFade = (0, 0)
        var noAngleFade = projector with { StartAngleFade = 180f, EndAngleFade = 180f };
        Assert.True(HdrpVolumeSettings.ComputeDecalProjectorDrawParams(
            in noAngleFade, new Vec3(0f, 0f, 10f), 1000f, 1f, out var ntwNoAngle, out _));
        Assert.Equal(0f, ntwNoAngle.M42);
        Assert.Equal(0f, ntwNoAngle.M43);

        // Distance fade halfway through fade region: maxDist = 50 + radius; fade region = [0.5 * maxDist, maxDist]
        float maxDist = 50f + radius;
        float threeQuarterDist = 0.75f * maxDist;
        Assert.True(HdrpVolumeSettings.ComputeDecalProjectorDrawParams(
            in projector, new Vec3(0f, 0f, 10f + threeQuarterDist), 1000f, 1f, out _, out float faded));
        Assert.Equal(0.5f * 0.8f, faded, precision: 4);

        // Distance cull when dist >= min(DrawDistance, globalDrawDistance) + radius
        Assert.False(HdrpVolumeSettings.ComputeDecalProjectorDrawParams(
            in projector, new Vec3(0f, 0f, 10f + maxDist), 1000f, 1f, out _, out _));

        // Global draw distance cap culls closer than projector DrawDistance
        Assert.False(HdrpVolumeSettings.ComputeDecalProjectorDrawParams(
            in projector, new Vec3(0f, 0f, 10f + 20f + radius), globalDrawDistance: 20f, 1f, out _, out _));

        // Zero material blend culls immediately
        Assert.False(HdrpVolumeSettings.ComputeDecalProjectorDrawParams(
            in projector, new Vec3(0f, 0f, 10f), 1000f, materialDecalBlend: 0f, out _, out _));
    }

    [Fact]
    public void ReadHdrpLight_ParsesShadowFieldsResolvesTiersAndConvertsTintToLinear()
    {
        var frame = new Scene3DHdrpFrameSettings(
            LightLayers: true, Decals: true, DecalBufferCount: 4, DecalLayers: true, DecalDrawDistance: 1000f,
            DirectionalShadowResolution0: 256, DirectionalShadowResolution1: 512, DirectionalShadowResolution2: 1024, DirectionalShadowResolution3: 2048,
            PunctualShadowResolution0: 128, PunctualShadowResolution1: 256, PunctualShadowResolution2: 512, PunctualShadowResolution3: 1024);

        var dirBase = new Scene3DLightInfo(
            "Sun", LightType.Directional, new Vec3(0f, -1f, 0f), Vec3.One, 1.5f, 10f, true,
            ShadowType: 1, RenderingLayerMask: 0xA5u, OcclusionMaskChannel: 0);
        var dirFields = new System.Collections.Hashtable
        {
            ["m_LinkShadowLayers"] = true,
            ["m_LightlayersMask"] = 1,
            ["m_InnerSpotPercent"] = 0f,
            ["m_LightDimmer"] = 1.8f,
            ["m_ShapeRadius"] = 0.025f,
            ["m_FadeDistance"] = 10000f,
            ["m_ApplyRangeAttenuation"] = true,
            ["m_AffectDiffuse"] = true,
            ["m_AffectSpecular"] = true,
            ["m_SpotLightShape"] = 0,
            ["m_ShadowDimmer"] = 0.95f,
            ["m_ShadowTint"] = new System.Collections.Hashtable { ["r"] = 0.5f, ["g"] = 0.04045f, ["b"] = 0f, ["a"] = 1f },
            ["m_PenumbraTint"] = true,
            ["m_NormalBias"] = 0.75f,
            ["m_SlopeBias"] = 0.5f,
            ["m_ShadowNearPlane"] = 0.1f,
            ["m_ShadowFadeDistance"] = 100f,
            ["m_ShadowResolution"] = new System.Collections.Hashtable { ["m_UseOverride"] = false, ["m_Override"] = 512, ["m_Level"] = 2 },
            ["m_UseCustomSpotLightShadowCone"] = false,
            ["m_CustomSpotLightShadowCone"] = 30f
        };

        var dirLight = SceneCameraReader.ReadHdrpLight(dirBase, dirFields, frame);
        Assert.NotNull(dirLight.Hdrp);
        var hd = dirLight.Hdrp!.Value;
        Assert.Equal(0.5f, hd.AngularDiameter);
        dirFields["m_AngularDiameter"] = 1.25f;
        Assert.Equal(1.25f, SceneCameraReader.ReadHdrpLight(dirBase, dirFields, frame).Hdrp!.Value.AngularDiameter);
        dirFields["m_AngularDiameter"] = 0f;
        Assert.Equal(0f, SceneCameraReader.ReadHdrpLight(dirBase, dirFields, frame).Hdrp!.Value.AngularDiameter);
        dirFields["m_AngularDiameter"] = float.NaN;
        Assert.Throws<InvalidDataException>(() => SceneCameraReader.ReadHdrpLight(dirBase, dirFields, frame));
        dirFields.Remove("m_AngularDiameter");
        Assert.True(hd.CastsShadows);
        Assert.Equal(0.95f, hd.ShadowDimmer, precision: 5);
        Assert.Equal(MathF.Pow((0.5f + 0.055f) / 1.055f, 2.4f), hd.ShadowTintLinear.X, precision: 5);
        Assert.Equal(0.04045f / 12.92f, hd.ShadowTintLinear.Y, precision: 5);
        Assert.Equal(0f, hd.ShadowTintLinear.Z);
        Assert.True(hd.PenumbraTint);
        Assert.Equal(0.75f, hd.NormalBias);
        Assert.Equal(0.5f, hd.SlopeBias);
        Assert.Equal(0.1f, hd.ShadowNearPlane);
        Assert.Equal(100f, hd.ShadowFadeDistance);
        Assert.Equal(1024, hd.ShadowResolution);
        Assert.Equal(0, hd.ShadowMaskChannel);

        // Spot light with explicit resolution override and custom shadow cone
        var spotBase = new Scene3DLightInfo("Spot", LightType.Spot, Vec3.Zero, Vec3.One, 100f, 20f, true, ShadowType: 1, OcclusionMaskChannel: -1);
        dirFields["m_ShadowResolution"] = new System.Collections.Hashtable { ["m_UseOverride"] = true, ["m_Override"] = 768, ["m_Level"] = 0 };
        dirFields["m_UseCustomSpotLightShadowCone"] = true;
        dirFields["m_CustomSpotLightShadowCone"] = 65f;
        var spotLight = SceneCameraReader.ReadHdrpLight(spotBase, dirFields, frame);
        Assert.Equal(768, spotLight.Hdrp!.Value.ShadowResolution);
        Assert.True(spotLight.Hdrp.Value.UseCustomSpotShadowCone);
        Assert.Equal(65f, spotLight.Hdrp.Value.CustomSpotShadowCone);
        Assert.Equal(-1, spotLight.Hdrp.Value.ShadowMaskChannel);

        // Shadow dimmer 0 disables CastsShadows even when Light.m_Shadows.m_Type == 1
        dirFields["m_ShadowDimmer"] = 0f;
        var noShadow = SceneCameraReader.ReadHdrpLight(spotBase, dirFields, frame);
        Assert.False(noShadow.Hdrp!.Value.CastsShadows);
    }

    [Fact]
    public void Evaluate_ExposureModes_AvoidsStaleFixedExposureTrapInAutomaticModes()
    {
        // AutomaticHistogram with stale fixedExposure=14.5 must use [limitMin, limitMax], never 14.5!
        var autoHistStack = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.AutomaticHistogram,
                        FixedExposure: 14.5f,
                        Compensation: 0f,
                        LimitMin: -2.0f,
                        LimitMax: -1.0f))
            ]);
        var autoHist = HdrpVolumeSettings.Evaluate(autoHistStack, Vec3.Zero);
        Assert.Equal(Scene3DHdrpExposureMode.AutomaticHistogram, autoHist.Exposure.Mode);
        Assert.Equal(-1.5f, autoHist.Exposure.EffectiveEv100, precision: 5);
        float expectedAutoExp = 1f / (1.2f * MathF.Pow(2f, -1.5f));
        Assert.Equal(expectedAutoExp, autoHist.Exposure.ExposureMultiplier, precision: 4);
        Assert.Equal(1f / expectedAutoExp, autoHist.Exposure.InverseExposureMultiplier, precision: 4);

        // Automatic mode with compensation lowers EV100 (brighter image)
        var autoStack = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.Automatic,
                        FixedExposure: 14.5f,
                        Compensation: 0.5f,
                        LimitMin: -3.0f,
                        LimitMax: -1.0f))
            ]);
        var autoState = HdrpVolumeSettings.Evaluate(autoStack, Vec3.Zero);
        Assert.Equal(-2.5f, autoState.Exposure.EffectiveEv100, precision: 5);

        // Fixed mode uses FixedExposure - Compensation and respects PerfectLens (mode 1 -> 1.0)
        var fixedStack = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.Fixed,
                        FixedExposure: -2.0f,
                        Compensation: 0.25f))
            ],
            LensAttenuationMode: 1);
        var fixedState = HdrpVolumeSettings.Evaluate(fixedStack, Vec3.Zero);
        Assert.Equal(-2.25f, fixedState.Exposure.EffectiveEv100, precision: 5);
        Assert.Equal(1f / MathF.Pow(2f, -2.25f), fixedState.Exposure.ExposureMultiplier, precision: 4);

        // UsePhysicalCamera clamps FixedExposure to [LimitMin, LimitMax] when limits are set
        var physicalWithLimits = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.UsePhysicalCamera,
                        FixedExposure: 14.5f,
                        Compensation: 0.2f,
                        LimitMin: -2.5f,
                        LimitMax: -1.5f))
            ]);
        var physState = HdrpVolumeSettings.Evaluate(physicalWithLimits, Vec3.Zero);
        Assert.Equal(-1.7f, physState.Exposure.EffectiveEv100, precision: 5);

        // CurveMapping without limit overrides falls back to 0 - Compensation
        var curveNoLimits = new Scene3DHdrpVolumeStack(
            null,
            [
                new Scene3DHdrpVolume(
                    IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
                    Exposure: new Scene3DHdrpExposureOverride(
                        Mode: Scene3DHdrpExposureMode.CurveMapping,
                        FixedExposure: 14.5f,
                        Compensation: 1.0f))
            ]);
        var curveState = HdrpVolumeSettings.Evaluate(curveNoLimits, Vec3.Zero);
        Assert.Equal(-1.0f, curveState.Exposure.EffectiveEv100, precision: 5);
    }

    [Fact]
    public void Evaluate_PrioritySortingPartialOverridesAndLocalColliderBlending_MatchHdrpVolumeManager()
    {
        var boxCollider = new Scene3DVolumeCollider(
            Center: new Vec3(10f, 0f, 0f),
            Rotation: Quat.Identity,
            Extents: new Vec3(2f, 2f, 2f),
            Radius: 0f);

        // Intentionally unsorted priorities to verify stable ascending Priority sorting
        var highPriorityLocal = new Scene3DHdrpVolume(
            IsGlobal: false, Priority: 10f, Weight: 1f, BlendDistance: 4f, Layer: 0,
            Colliders: [boxCollider],
            ColorAdjustments: new Scene3DHdrpColorAdjustmentsOverride(Contrast: 20f));

        var lowPriorityGlobal = new Scene3DHdrpVolume(
            IsGlobal: true, Priority: 1f, Weight: 1f, BlendDistance: 0f, Layer: 0,
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(SkyType: Scene3DHdrpSkyType.Hdri),
            HdriSky: new Scene3DHdrpHdriSkyOverride(
                Sky: new Scene3DHdrpSkyBaseOverride(
                    IntensityMode: Scene3DHdrpSkyIntensityMode.Lux,
                    UpperHemisphereLuxValue: 2.796304f,
                    DesiredLuxValue: 0.3f),
                Cubemap: new Scene3DAssetRef("CAB-sky", 42L, "CAB-sky#42")),
            PhysicallyBasedSky: new Scene3DHdrpPhysicallyBasedSkyOverride(
                Sky: new Scene3DHdrpSkyBaseOverride(Exposure: 11f)),
            IndirectLighting: new Scene3DHdrpIndirectLightingOverride(
                IndirectDiffuseMultiplier: 2f,
                ReflectionLightingMultiplier: 3f,
                ReflectionProbeIntensityMultiplier: 1.5f),
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Neutral),
            ColorAdjustments: new Scene3DHdrpColorAdjustmentsOverride(Contrast: 4f, Saturation: 8f));

        var wrongLayerGlobal = new Scene3DHdrpVolume(
            IsGlobal: true, Priority: 100f, Weight: 1f, BlendDistance: 0f, Layer: 5,
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces));

        var stack = new Scene3DHdrpVolumeStack(null, [highPriorityLocal, wrongLayerGlobal, lowPriorityGlobal]);

        // Outside local volume (x=0, dist to box face x=8 is 8 > blendDistance 4), layer mask = 1 (layer 0 only)
        var outside = HdrpVolumeSettings.Evaluate(stack, Vec3.Zero, volumeLayerMask: 1u);
        Assert.Equal(Scene3DHdrpSkyType.Hdri, outside.SkyType);
        Assert.Equal(0.3f / 2.796304f, outside.SkyIntensityMultiplier, precision: 5);
        Assert.Equal(new Scene3DAssetRef("CAB-sky", 42L, "CAB-sky#42"), outside.HdriSky.Cubemap);
        Assert.Equal(11f, outside.PhysicallyBasedSky.Sky.Exposure);
        Assert.Equal(Scene3DHdrpTonemappingMode.Neutral, outside.TonemappingMode);
        Assert.Equal(4f, outside.ColorAdjustments.Contrast, precision: 4);
        Assert.Equal(8f, outside.ColorAdjustments.Saturation, precision: 4);

        // Halfway through blend distance (box face at x=8, eye at x=6 -> dist=2, blend=4 -> w=0.75)
        var half = HdrpVolumeSettings.Evaluate(stack, new Vec3(6f, 0f, 0f), volumeLayerMask: 1u);
        Assert.Equal(16f, half.ColorAdjustments.Contrast, precision: 4); // lerp(4, 20, 0.75)
        Assert.Equal(8f, half.ColorAdjustments.Saturation, precision: 4); // not overridden by local volume!
        Assert.Equal(Scene3DHdrpTonemappingMode.Neutral, half.TonemappingMode);

        // Strictly inside local volume (x=10 -> dist=0 -> w=1.0)
        var inside = HdrpVolumeSettings.Evaluate(stack, new Vec3(10f, 0f, 0f), volumeLayerMask: 1u);
        Assert.Equal(20f, inside.ColorAdjustments.Contrast, precision: 4);
        Assert.Equal(8f, inside.ColorAdjustments.Saturation, precision: 4);

        // Camera anchor override redirects local volume evaluation
        var camera = new Scene3DCameraInfo(
            new Scene3DAssetRef("scene", 1), "Cam", Vec3.Zero, Vec3.UnitZ, Vec3.UnitY,
            0.1f, 100f, 60f, null, uint.MaxValue, true, true, false, null, null)
        {
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Sky, Vec4.Zero, VolumeLayerMask: 1u,
                VolumeAnchorOverrideUnity: new Vec3(10f, 0f, 0f))
        };
        var anchored = HdrpVolumeSettings.Evaluate(stack, Vec3.Zero, camera);
        Assert.Equal(20f, anchored.ColorAdjustments.Contrast, precision: 4);
    }

    [Fact]
    public void SelectBestReflectionProbes_RespectsInfluenceShapeBlendWeightLayersAndPriority()
    {
        var globalProbe = new Scene3DReflectionProbeInfo(
            "GlobalProbe",
            WorldPositionRH: Vec3.Zero,
            BoxSize: new Vec3(100f, 100f, 100f),
            BoxOffsetRH: Vec3.Zero,
            Intensity: 1f,
            BlendDistance: 5f,
            BoxProjection: true,
            Importance: 1,
            IsHdr: true,
            Mode: 0,
            IsEnabled: true,
            BakedTexture: new Scene3DAssetRef("CAB-p", 10L, "CAB-p#10"),
            CustomBakedTexture: Scene3DAssetRef.Empty)
        {
            IsHdrpProbe = true,
            LightLayerMask = 0xFFu,
            ProbeWeight = 1f
        };

        var localRoomProbe = new Scene3DReflectionProbeInfo(
            "LocalRoomProbe",
            WorldPositionRH: new Vec3(-5f, 0f, 0f), // Unity LH X = +5
            BoxSize: new Vec3(10f, 10f, 10f),
            BoxOffsetRH: Vec3.Zero,
            Intensity: 1.5f,
            BlendDistance: 2f,
            BoxProjection: true,
            Importance: 1,
            IsHdr: true,
            Mode: 0,
            IsEnabled: true,
            BakedTexture: new Scene3DAssetRef("CAB-p", 11L, "CAB-p#11"),
            CustomBakedTexture: Scene3DAssetRef.Empty)
        {
            IsHdrpProbe = true,
            LightLayerMask = 1u,
            ProbeWeight = 0.8f
        };

        var sphereProbe = new Scene3DReflectionProbeInfo(
            "SphereProbe",
            WorldPositionRH: new Vec3(-5f, 0f, 0f), // Unity LH X = +5
            BoxSize: new Vec3(8f, 8f, 8f),
            BoxOffsetRH: Vec3.Zero,
            Intensity: 1f,
            BlendDistance: 2f,
            BoxProjection: false,
            Importance: 2,
            IsHdr: true,
            Mode: 2,
            IsEnabled: true,
            BakedTexture: Scene3DAssetRef.Empty,
            CustomBakedTexture: new Scene3DAssetRef("CAB-p", 12L, "CAB-p#12"))
        {
            IsHdrpProbe = true,
            IsSphereInfluence = true,
            SphereRadius = 4f,
            LightLayerMask = 2u,
            ProbeWeight = 1f
        };

        var probes = new[] { globalProbe, localRoomProbe, sphereProbe };

        // Query at Unity (6, 0, 0) on light layer 1: LocalRoomProbe (smaller volume) beats GlobalProbe
        Span<HdrpWeightedReflectionProbe> top = new HdrpWeightedReflectionProbe[4];
        int count = HdrpVolumeSettings.SelectBestReflectionProbes(probes, new Vec3(6f, 0f, 0f), top, lightLayerMask: 1u);
        Assert.Equal(2, count);
        Assert.Equal("LocalRoomProbe", top[0].Probe.Name);
        Assert.Equal(0.8f, top[0].Weight, precision: 4);
        Assert.Equal("GlobalProbe", top[1].Probe.Name);

        // Query at Unity (8, 0, 0) on light layer 2: inside sphere (radius 4, dist=3, blend=2 -> weight 0.5)
        Assert.True(HdrpVolumeSettings.TrySelectBestReflectionProbe(probes, new Vec3(8f, 0f, 0f), out var bestSphere, lightLayerMask: 2u));
        Assert.Equal("SphereProbe", bestSphere.Probe.Name);
        Assert.Equal(0.5f, bestSphere.Weight, precision: 4);
    }

    [Fact]
    public void SqliteScene3DLayoutCacheV29_RoundTripsHdrpVolumesDiffusionLightsProbesAndMultiVersion()
    {
        Assert.True(SQLiteProjectIndexCache.Scene3DLayoutCacheFormatVersion >= 29);

        // Ensure zero AssetStudio.Object retention across all HDRP model types
        foreach (var modelType in new[]
        {
            typeof(Scene3DHdrpCameraData),
            typeof(Scene3DHdrpSkyBaseOverride),
            typeof(Scene3DHdrpVisualEnvironmentOverride),
            typeof(Scene3DHdrpHdriSkyOverride),
            typeof(Scene3DHdrpPhysicallyBasedSkyOverride),
            typeof(Scene3DHdrpGradientSkyOverride),
            typeof(Scene3DHdrpIndirectLightingOverride),
            typeof(Scene3DHdrpExposureOverride),
            typeof(Scene3DHdrpTonemappingOverride),
            typeof(Scene3DHdrpColorAdjustmentsOverride),
            typeof(Scene3DHdrpShadowSettingsOverride),
            typeof(Scene3DHdrpFogOverride),
            typeof(Scene3DHdrpBloomOverride),
            typeof(Scene3DHdrpVignetteOverride),
            typeof(Scene3DHdrpAoOverride),
            typeof(Scene3DHdrpContactShadowsOverride),
            typeof(Scene3DHdrpDiffusionProfile),
            typeof(Scene3DHdrpVolume),
            typeof(Scene3DHdrpVolumeStack),
            typeof(Scene3DHdrpLight),
            typeof(Scene3DHdrpFrameSettings),
            typeof(Scene3DHdrpDecalProjectorInfo)
        })
        {
            var members = modelType.GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.DoesNotContain(members, m =>
                (m is FieldInfo f && typeof(AssetStudio.Object).IsAssignableFrom(f.FieldType))
                || (m is PropertyInfo p && typeof(AssetStudio.Object).IsAssignableFrom(p.PropertyType)));
        }

        var defaultProfile = new Scene3DHdrpVolume(
            IsGlobal: true, Priority: float.NegativeInfinity, Weight: 1f, BlendDistance: 0f, Layer: 0,
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Aces),
            ShadowSettings: new Scene3DHdrpShadowSettingsOverride(
                InterCascadeBorders: true, MaxShadowDistance: 35f, CascadeShadowSplitCount: 2,
                CascadeShadowBorder0: 0.05f, CascadeShadowBorder1: 0.1f));

        var localCollider = new Scene3DVolumeCollider(new Vec3(1f, 2f, 3f), Quat.Identity, new Vec3(4f, 5f, 6f), 0f);
        var fullVolume = new Scene3DHdrpVolume(
            IsGlobal: false, Priority: 2.5f, Weight: 0.75f, BlendDistance: 3.5f, Layer: 4,
            Colliders: [localCollider],
            VisualEnvironment: new Scene3DHdrpVisualEnvironmentOverride(Scene3DHdrpSkyType.PhysicallyBased, Scene3DHdrpSkyAmbientMode.Dynamic),
            HdriSky: new Scene3DHdrpHdriSkyOverride(
                new Scene3DHdrpSkyBaseOverride(45f, Scene3DHdrpSkyIntensityMode.Lux, 1.5f, 2f, 2.8f, 0.3f),
                new Scene3DAssetRef("CAB-hdri", 999L, "CAB-hdri#hash#999")),
            PhysicallyBasedSky: new Scene3DHdrpPhysicallyBasedSkyOverride(
                new Scene3DHdrpSkyBaseOverride(Exposure: 0.25f),
                Scene3DHdrpPhysicallyBasedSkyModel.EarthAdvanced,
                0.1f, 0.2f, 0.3f, new Vec3(0.4f, 0.5f, 0.6f),
                0.64f, new Vec3(0.7f, 0.8f, 0.9f), 0.75f,
                new Vec3(0.12f, 0.13f, 0.14f),
                new Vec3(0.86f, 0.92f, 1f),
                new Vec3(0.05f, 0.1f, 0.2f),
                0.15f, 0.95f, 1.1f, 0.8f),
            GradientSky: new Scene3DHdrpGradientSkyOverride(
                new Scene3DHdrpSkyBaseOverride(Multiplier: 1.25f),
                new Vec3(0.8f, 0.85f, 1f),
                new Vec3(0.2f, 0.3f, 0.5f),
                new Vec3(1f, 0.1f, 0f),
                0.4f),
            IndirectLighting: new Scene3DHdrpIndirectLightingOverride(3f, 173u, 2.5f, 255u, 1.2f),
            Exposure: new Scene3DHdrpExposureOverride(
                Scene3DHdrpExposureMode.AutomaticHistogram, 14.5f, -0.2f, -2.2f, -1.0f,
                MeteringMode: 2, AdaptationMode: 1, AdaptationSpeedDarkToLight: 3.5f, AdaptationSpeedLightToDark: 1.25f,
                HistogramLowPercent: 35f, HistogramHighPercent: 88f, TargetMidGray: 1,
                ProceduralCenter: new Vec2(0.45f, 0.55f), ProceduralRadii: new Vec2(0.25f, 0.35f), ProceduralSoftness: 0.6f),
            Tonemapping: new Scene3DHdrpTonemappingOverride(Scene3DHdrpTonemappingMode.Neutral),
            ColorAdjustments: new Scene3DHdrpColorAdjustmentsOverride(0.1f, 5f, new Vec3(0.95f, 0.98f, 1f), -4f, 8f),
            ShadowSettings: new Scene3DHdrpShadowSettingsOverride(
                InterCascadeBorders: false,
                MaxShadowDistance: 80f,
                DirectionalTransmissionMultiplier: 0.9f,
                CascadeShadowSplitCount: 3,
                CascadeShadowSplit0: 0.125f,
                CascadeShadowSplit1: 0.375f,
                CascadeShadowSplit2: 0.8f,
                CascadeShadowBorder0: 0.125f,
                CascadeShadowBorder1: 0.55f,
                CascadeShadowBorder2: 1f,
                CascadeShadowBorder3: 1f),
            Fog: new Scene3DHdrpFogOverride(
                Enabled: true, ColorMode: 0, ColorLinear: new Vec3(0.1f, 0.2f, 0.3f), TintLinear: new Vec3(0.8f, 0.9f, 1f),
                MaxFogDistance: 1200f, MipFogMaxMip: 0.4f, MipFogNear: 5f, MipFogFar: 800f,
                BaseHeight: -10f, MaximumHeight: 65f, MeanFreePath: 180f, EnableVolumetricFog: true),
            Bloom: new Scene3DHdrpBloomOverride(1.1f, 0.35f, 0.65f, new Vec3(0.9f, 0.8f, 0.7f), 0.25f),
            Vignette: new Scene3DHdrpVignetteOverride(0, new Vec3(0.05f, 0.02f, 0.01f), new Vec2(0.48f, 0.52f), 0.45f, 0.6f, 0.75f, true, 0.9f),
            AmbientOcclusion: new Scene3DHdrpAoOverride(0.8f, 0.2f, 1.75f, 0.6f, 12, 64),
            ContactShadows: new Scene3DHdrpContactShadowsOverride(true, 0.18f, 0.85f, 0.4f, 45f, 0.5f, 6f, 1f, 0.25f, 0.2f, 12));

        var diffProfile = new Scene3DHdrpDiffusionProfile(
            Hash: 0x406425F8u,
            ScatteringDistance: new Vec3(0.75f, 0.69f, 0.24f),
            ScatteringDistanceMultiplier: 1.05f,
            TransmissionTintLinear: new Vec3(1f, 0.95f, 0.85f),
            ThicknessRemap: new Vec2(0f, 0.3f),
            WorldScale: 1f,
            Ior: 1.4f,
            TransmissionMode: 1u,
            TexturingMode: 0u);

        var hdCam = new Scene3DCameraInfo(
            new Scene3DAssetRef("CAB-scene", 7L, "CAB-scene#7"), "MainCamera",
            new Vec3(1f, 2f, 3f), Vec3.UnitZ, Vec3.UnitY, 0.1f, 500f, 60f, null, uint.MaxValue,
            true, true, false, null, null)
        {
            Hdrp = new Scene3DHdrpCameraData(
                Scene3DHdrpClearColorMode.Color,
                new Vec4(0.1f, 0.2f, 0.3f, 1f),
                VolumeLayerMask: 0x11u,
                VolumeAnchorOverrideUnity: new Vec3(10f, 20f, 30f),
                ProbeLayerMask: 0xFFu)
        };

        var hdProbe = new Scene3DReflectionProbeInfo(
            "HdrpProbe", new Vec3(-4f, 2f, 8f), new Vec3(12f, 8f, 14f), Vec3.Zero,
            1.4f, 1.5f, true, 2, true, 0, true,
            new Scene3DAssetRef("CAB-probe", 555L, "CAB-probe#h#555"),
            Scene3DAssetRef.Empty)
        {
            WorldToProbeRotationUnity = Quat.CreateFromAxisAngle(Vec3.UnitY, 0.5f),
            LightLayerMask = 175u,
            ProbeWeight = 0.85f,
            IsSphereInfluence = true,
            SphereRadius = 6.5f,
            IsHdrpProbe = true,
            SourceFileName = "CAB-scene",
            GameObjectPathId = 12345L,
            ProbeType = 0,
            BlendDistancePositive = new Vec3(1f, 2f, 3f),
            BlendDistanceNegative = new Vec3(0.5f, 1.5f, 2.5f),
            SphereBlendDistance = 1.75f,
            UseInfluenceVolumeAsProxyVolume = false,
            ProxyShape = 0,
            ProxyBoxSize = new Vec3(16f, 10f, 18f),
            ProxySphereRadius = 8f,
            CapturePositionProxySpace = new Vec3(0.25f, -0.5f, 0.75f),
            MinProjectionDistance = 0f
        };

        var hdLight = new Scene3DLightInfo(
            "AreaRect", LightType.Area, new Vec3(0f, 3f, 0f), Vec3.One, 120f, 12f, true,
            ShadowType: 1, OcclusionMaskChannel: 0)
        {
            Hdrp = new Scene3DHdrpLight(
                Radius: 0.025f, FadeDistance: 10000f, ApplyRangeAttenuation: true,
                AffectDiffuse: true, AffectSpecular: true, SpotShape: 0,
                CastsShadows: true, ShadowDimmer: 0.95f, ShadowTintLinear: new Vec3(0.05f, 0.1f, 0.2f),
                PenumbraTint: true, NormalBias: 0.75f, SlopeBias: 0.5f, ShadowNearPlane: 0.1f,
                ShadowFadeDistance: 100f, ShadowResolution: 1024, ShadowMaskChannel: 0,
                UseCustomSpotShadowCone: true, CustomSpotShadowCone: 72f,
                GpuLightType: 6, RightLH: Vec3.UnitX, UpLH: Vec3.UnitY,
                ShapeWidth: 2.5f, ShapeHeight: 1.5f, AspectRatio: 1.5f,
                BarnDoorAngle: 60f, BarnDoorLength: 0.2f, SpotIesCutoffPercent: 95f,
                CookieTextureRef: new Scene3DAssetRef("CAB-cookie", 321L, "CAB-cookie#321"),
                CookieMode: 1, AngularDiameter: 1.25f)
        };

        HdrpVolumeSettings.ComputeDecalProjectorTransform(
            new Vec3(4f, 5f, 6f), Quat.CreateFromAxisAngle(Vec3.UnitY, 0.3f), Vec3.One, 0,
            new Vec3(3f, 2f, 1f), new Vec3(0f, 0f, 0.5f),
            out var decalD2w, out var decalRot, out var decalMin, out var decalMax, out var decalCenter, out float decalRadius);

        var decalProjector = new Scene3DHdrpDecalProjectorInfo(
            Name: "WallStain",
            GameObjectPathId: 9001L,
            Layer: 3,
            MaterialName: "M_Decal_Stain",
            MaterialSourceFileName: "CAB-decalmat",
            MaterialOriginalPath: "bundles/decal.bundle",
            MaterialPathId: 4444L,
            DecalToWorldLH: decalD2w,
            ResolvedRotationLH: decalRot,
            WorldBoundsMinLH: decalMin,
            WorldBoundsMaxLH: decalMax,
            BoundingCenterLH: decalCenter,
            BoundingRadius: decalRadius,
            DrawDistance: 120f,
            FadeScale: 0.85f,
            StartAngleFade: 10f,
            EndAngleFade: 95f,
            UVScale: new Vec2(1.5f, 2f),
            UVBias: new Vec2(0.1f, 0.2f),
            FadeFactor: 0.75f,
            DecalLayerMask: 0x4u,
            AffectsTransparency: true,
            ScaleMode: 1,
            Size: new Vec3(3f, 2f, 1f),
            Offset: new Vec3(0f, 0f, 0.5f),
            SourceFileName: "CAB-scene");

        var expectedSettings = new Scene3DHdrpFrameSettings(
            LightLayers: true, Decals: true, DecalBufferCount: 4,
            DecalSurfaceGradient: false, HighPrecisionDecalNormal: false,
            DecalLayers: true, DecalDrawDistance: 750f,
            DirectionalShadowResolution0: 256, DirectionalShadowResolution1: 512,
            DirectionalShadowResolution2: 1024, DirectionalShadowResolution3: 2048,
            PunctualShadowResolution0: 128, PunctualShadowResolution1: 256,
            PunctualShadowResolution2: 512, PunctualShadowResolution3: 1024,
            HdrpGeneration: 17);

        var snapshot = new Scene3DPreviewSnapshot
        {
            SceneTitle = "HdrpRoundtrip",
            SceneLights = [hdLight],
            Environment = new Scene3DEnvironmentInfo
            {
                ActiveRenderPipeline = "HDRP",
                HdrpSettings = expectedSettings,
                Cameras = [hdCam],
                HdrpVolumes = new Scene3DHdrpVolumeStack(defaultProfile, [fullVolume], LensAttenuationMode: 1, DefaultVolumeLayerMask: 0x11u, DiffusionProfiles: [diffProfile]),
                HdrpDecalProjectors = [decalProjector]
            },
            ReflectionProbes = [hdProbe]
        };

        byte[] blob = SQLiteProjectIndexCache.SerializeScene3DLayoutBlob(snapshot, out _);
        var layout = SQLiteProjectIndexCache.DeserializeScene3DLayoutBlob(blob, "hdrp:test");
        Assert.NotNull(layout);

        var rehydrated = Scene3DSceneBuilder.BuildMetadataSnapshotFromCachedLayout(layout!);
        var env = rehydrated.Environment;
        Assert.NotNull(env);
        Assert.False(env!.UsesUniversalPipeline);
        Assert.Null(env.CameraVolumes);
        Assert.Equal(expectedSettings, env.HdrpSettings);
        Assert.Equal(17, env.HdrpSettings!.Value.HdrpGeneration);
        Assert.NotNull(env.HdrpVolumes);
        Assert.Equal(1, env.HdrpVolumes!.LensAttenuationMode);
        Assert.Equal(0x11u, env.HdrpVolumes.DefaultVolumeLayerMask);
        Assert.NotNull(env.HdrpVolumes.DefaultProfile);
        Assert.Equal(Scene3DHdrpTonemappingMode.Aces, env.HdrpVolumes.DefaultProfile!.Tonemapping!.Mode);
        Assert.Equal(defaultProfile.ShadowSettings, env.HdrpVolumes.DefaultProfile.ShadowSettings);
        Assert.Equal(diffProfile, Assert.Single(env.HdrpVolumes.DiffusionProfiles!));

        var vol = Assert.Single(env.HdrpVolumes.Volumes);
        Assert.False(vol.IsGlobal);
        Assert.Equal(2.5f, vol.Priority);
        Assert.Equal(0.75f, vol.Weight);
        Assert.Equal(3.5f, vol.BlendDistance);
        Assert.Equal(4, vol.Layer);
        Assert.Equal(localCollider, Assert.Single(vol.Colliders!));
        Assert.Equal(fullVolume.VisualEnvironment, vol.VisualEnvironment);
        Assert.Equal(fullVolume.HdriSky, vol.HdriSky);
        Assert.Equal(fullVolume.PhysicallyBasedSky, vol.PhysicallyBasedSky);
        Assert.Equal(fullVolume.GradientSky, vol.GradientSky);
        Assert.Equal(fullVolume.IndirectLighting, vol.IndirectLighting);
        Assert.Equal(fullVolume.Exposure, vol.Exposure);
        Assert.Equal(fullVolume.Tonemapping, vol.Tonemapping);
        Assert.Equal(fullVolume.ColorAdjustments, vol.ColorAdjustments);
        Assert.Equal(fullVolume.ShadowSettings, vol.ShadowSettings);
        Assert.Equal(fullVolume.Fog, vol.Fog);
        Assert.Equal(fullVolume.Bloom, vol.Bloom);
        Assert.Equal(fullVolume.Vignette, vol.Vignette);
        Assert.Equal(fullVolume.AmbientOcclusion, vol.AmbientOcclusion);
        Assert.Equal(fullVolume.ContactShadows, vol.ContactShadows);

        var rehydratedLight = Assert.Single(rehydrated.SceneLights);
        Assert.True(rehydratedLight.IsRealtimeContributor);
        Assert.Equal(hdLight.Hdrp, rehydratedLight.Hdrp);

        var rehydratedDecal = Assert.Single(env.HdrpDecalProjectors);
        Assert.Equal(decalProjector, rehydratedDecal);

        var cam = Assert.Single(env.Cameras);
        Assert.Equal(hdCam.Hdrp, cam.Hdrp);

        var rp = Assert.Single(rehydrated.ReflectionProbes);
        Assert.Equal(175u, rp.LightLayerMask);
        Assert.Equal(0.85f, rp.ProbeWeight);
        Assert.True(rp.IsSphereInfluence);
        Assert.Equal(6.5f, rp.SphereRadius);
        Assert.True(rp.IsHdrpProbe);
        Assert.Equal("CAB-scene", rp.SourceFileName);
        Assert.Equal(12345L, rp.GameObjectPathId);
        Assert.Equal(new Scene3DAssetRef("CAB-probe", 555L, "CAB-probe#h#555"), rp.BakedTexture);
        Assert.Equal(0, rp.ProbeType);
        Assert.Equal(new Vec3(1f, 2f, 3f), rp.BlendDistancePositive);
        Assert.Equal(new Vec3(0.5f, 1.5f, 2.5f), rp.BlendDistanceNegative);
        Assert.Equal(1.75f, rp.SphereBlendDistance);
        Assert.False(rp.UseInfluenceVolumeAsProxyVolume);
        Assert.Equal(0, rp.ProxyShape);
        Assert.Equal(new Vec3(16f, 10f, 18f), rp.ProxyBoxSize);
        Assert.Equal(8f, rp.ProxySphereRadius);
        Assert.Equal(new Vec3(0.25f, -0.5f, 0.75f), rp.CapturePositionProxySpace);
        Assert.Equal(0f, rp.MinProjectionDistance);
    }

    [Fact]
    public void SceneCameraReader_ReadsStrippedHdrpVolumesCamerasAndProbesWithoutTypeTrees()
    {
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level0");
        file.originalPath = Path.Combine(Path.GetTempPath(), "hdrp-stripped-test", "level0");

        // Register MonoScripts for HDRP 14
        AddMonoScript(file, 10, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 11, "HDRenderPipelineGlobalSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 12, "Volume", "UnityEngine.Rendering");
        AddMonoScript(file, 13, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, 14, "HDAdditionalCameraData", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 15, "HDAdditionalReflectionData", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 16, "VisualEnvironment", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 17, "HDRISky", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 18, "Exposure", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 19, "Tonemapping", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 20, "IndirectLightingController", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 21, "ColorAdjustments", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 22, "HDShadowSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 23, "DecalProjector", "UnityEngine.Rendering.HighDefinition");

        // Build binary backing stream for all stripped MonoBehaviours & settings
        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing);

        // GraphicsSettings (stripped hash 3B625F7E2F02835439539045922904A4) -> pipeline #100, global settings #101
        AddBinaryObject(file, bw, 50, ClassIDType.GraphicsSettings, "3B625F7E2F02835439539045922904A4", w =>
        {
            w.Write(new byte[7 * 16 + 4]); // 7 builtin shaders + video mode
            w.Write(0); // alwaysIncluded
            w.Write(0); // preloaded
            w.Write(0); // preloading time limit
            WritePPtr(w, 0, 0); // default sprite mat
            WritePPtr(w, 0, 100); // custom render pipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sorting + tier settings
            w.Write(0); // platforms count
            w.Write(new byte[12]); // lighting flags, layer mask, shader logging
            w.Write(1); // m_SRPDefaultSettings count
            string key = "UnityEngine.Rendering.HighDefinition.HDRenderPipeline";
            byte[] keyBytes = System.Text.Encoding.UTF8.GetBytes(key);
            w.Write(keyBytes.Length);
            w.Write(keyBytes);
            Align4(w);
            WritePPtr(w, 0, 101);
        });

        // HDRenderPipelineAsset #100 (hash E04B3D7EFB7B6B41B6C1FF110D89E84C)
        AddMonoBehaviour(file, bw, 100, 0, 1, 10, "HDRPAsset", "E04B3D7EFB7B6B41B6C1FF110D89E84C", w =>
        {
            w.Write(new byte[6 * 4]); // 6 flags
            WriteEmptyScalableSetting(w); // sssSampleBudget
            w.Write(new byte[2 * 4]); // volumetrics, clouds
            WriteAlignedBool(w, true); // supportLightLayers
            w.Write(new byte[11 * 4]); // water..litShaderMode
            WriteEmptyScalableSetting(w); // planar
            WriteEmptyScalableSetting(w); // cube
            WriteAlignedBool(w, true); // supportDecals
            WriteAlignedBool(w, true); // supportDecalLayers
            WriteAlignedBool(w, false); // supportSurfaceGradient
            WriteAlignedBool(w, false); // decalNormalBufferHP
            w.Write(new byte[13 * 4]); // through supportedRayTracingMode
            w.Write(new byte[26 * 4]); // GlobalLightLoopSettings
            w.Write(new byte[13 * 4]); // shadow requests, quality and atlas settings
            WriteIntScalableSetting(w, 256, 512, 1024, 2048); // directional shadow resolutions
            WriteIntScalableSetting(w, 128, 256, 512, 1024);  // punctual shadow resolutions
            WriteEmptyScalableSetting(w); // area shadow resolutions
            w.Write(new byte[6 * 4]); // shadow limits
            w.Write(750); // decalSettings.drawDistance
            w.Write(2048); // decalSettings.atlasWidth
            w.Write(2048); // decalSettings.atlasHeight
            WriteAlignedBool(w, true); // decalSettings.perChannelMask -> DECALS_4RT
        });

        // HDRenderPipelineGlobalSettings #101 (hash 4AA3BCED95EE2A788E37E2BCD7D188F9) -> default profile #200
        AddMonoBehaviour(file, bw, 101, 0, 1, 11, "HDRPGlobalSettings", "4AA3BCED95EE2A788E37E2BCD7D188F9", w =>
        {
            WritePPtr(w, 0, 200); // m_DefaultVolumeProfile
            w.Write((1UL << 30) | (1UL << 12)); // camera FrameSettings.bitDatas.data1 (LightLayers | Decals)
            w.Write(1UL << (96 - 64));          // camera FrameSettings.bitDatas.data2 (DecalLayers bit 96)
        });

        // Default VolumeProfile #200 containing an INACTIVE Tonemapping (#201) + ACTIVE HDShadowSettings (#202)
        AddMonoBehaviour(file, bw, 200, 0, 1, 13, "DefaultProfile", "415316B9BBC4E339C901A46503E2790B", w =>
        {
            w.Write(2);
            WritePPtr(w, 0, 201);
            WritePPtr(w, 0, 202);
        });
        AddMonoBehaviour(file, bw, 201, 0, 1, 19, "DefaultTonemap", "576439E4EC96257377C83E3FB18A7D38", w =>
        {
            WriteAlignedBool(w, false); // active = 0 -> skipped!
            WriteAlignedBool(w, true);
            w.Write((int)Scene3DHdrpTonemappingMode.Aces);
        });
        AddMonoBehaviour(file, bw, 202, 0, 1, 22, "DefaultShadows", "A5B008DCF3E82B568C0B84066AEF8FC9", w =>
        {
            WriteAlignedBool(w, true);  // active
            WriteAlignedBool(w, true);  // interCascadeBorders
            WriteFloatParam(w, true, 35f);   // maxShadowDistance
            WriteFloatParam(w, false, 1f);   // directionalTransmissionMultiplier
            WriteIntParam(w, true, 2);       // cascadeShadowSplitCount
            WriteFloatParam(w, false, 0.05f);
            WriteFloatParam(w, false, 0.15f);
            WriteFloatParam(w, false, 0.3f);
            WriteFloatParam(w, true, 0.05f);
            WriteFloatParam(w, true, 0.1f);
            WriteFloatParam(w, false, 0f);
            WriteFloatParam(w, false, 0f);
        });

        // Scene Global Volume GO #300 + Transform #301 + Volume #302 -> Profile #310
        AddGameObjectAndTransform(file, 300, 301, "GlobalVol", isActive: true, layer: 0, components: [301, 302]);
        AddMonoBehaviour(file, bw, 302, 300, 1, 12, "", "1362033CD491D66AD3CC206AF29CC0DE", w =>
        {
            WriteAlignedBool(w, true); // m_IsGlobal
            w.Write(1.0f);             // priority
            w.Write(0.0f);             // blendDistance
            w.Write(1.0f);             // weight
            WritePPtr(w, 0, 310);      // sharedProfile
        });

        // Inactive Volume GO #350 -> must be ignored!
        AddGameObjectAndTransform(file, 350, 351, "PS5_Inactive", isActive: false, layer: 0, components: [351, 352]);
        AddMonoBehaviour(file, bw, 352, 350, 1, 12, "", "1362033CD491D66AD3CC206AF29CC0DE", w =>
        {
            WriteAlignedBool(w, true);
            w.Write(99.0f);
            w.Write(0.0f);
            w.Write(1.0f);
            WritePPtr(w, 0, 360);
        });
        AddMonoBehaviour(file, bw, 360, 0, 1, 13, "InactiveProfile", "415316B9BBC4E339C901A46503E2790B", w =>
        {
            w.Write(1);
            WritePPtr(w, 0, 361);
        });
        AddMonoBehaviour(file, bw, 361, 0, 1, 19, "InactiveTonemap", "576439E4EC96257377C83E3FB18A7D38", w =>
        {
            WriteAlignedBool(w, true);
            WriteAlignedBool(w, true);
            w.Write((int)Scene3DHdrpTonemappingMode.Aces);
        });

        // Active Profile #310 with VisualEnvironment (#311), HDRISky (#312), Exposure (#313), Tonemapping (#314), Indirect (#315), ColorAdj (#316), HDShadowSettings (#317)
        AddMonoBehaviour(file, bw, 310, 0, 1, 13, "SceneProfile", "415316B9BBC4E339C901A46503E2790B", w =>
        {
            w.Write(7);
            WritePPtr(w, 0, 311);
            WritePPtr(w, 0, 312);
            WritePPtr(w, 0, 313);
            WritePPtr(w, 0, 314);
            WritePPtr(w, 0, 315);
            WritePPtr(w, 0, 316);
            WritePPtr(w, 0, 317);
        });
        AddMonoBehaviour(file, bw, 311, 0, 1, 16, "VisualEnvironment", "5C17C888EBEA145BA89EB39B3D43B5DB", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpSkyType.Hdri);
            WriteIntParam(w, false, 0);
            WriteIntParam(w, true, (int)Scene3DHdrpSkyAmbientMode.Dynamic);
        });
        AddMonoBehaviour(file, bw, 312, 0, 1, 17, "HDRISky", "30CB5DC664965CA07732D087562B6B27", w =>
        {
            WriteAlignedBool(w, true);
            WriteFloatParam(w, true, 30f); // rotation
            WriteIntParam(w, true, (int)Scene3DHdrpSkyIntensityMode.Lux);
            WriteFloatParam(w, false, 0f); // exposure
            WriteFloatParam(w, false, 1f); // multiplier
            WriteFloatParam(w, true, 2.5f); // upperHemisphereLuxValue
            WriteAlignedBool(w, false); w.Write(0f); w.Write(0f); w.Write(0f); // upperHemisphereLuxColor
            WriteFloatParam(w, true, 0.5f); // desiredLuxValue -> scale 0.2
            WriteIntParam(w, false, 0); // updateMode
            WriteFloatParam(w, false, 0f); // updatePeriod
            WriteAlignedBool(w, false); WriteAlignedBool(w, false); // includeSunInBaking
            WriteAlignedBool(w, true); WritePPtr(w, 0, 777); // hdriSky cubemap PPtr
        });
        AddMonoBehaviour(file, bw, 313, 0, 1, 18, "Exposure", "0363343DDEBC3A5B7B76284D9E6A39EA", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpExposureMode.AutomaticHistogram);
            WriteIntParam(w, false, 0); // meteringMode
            WriteIntParam(w, false, 0); // luminanceSource
            WriteFloatParam(w, true, 14.5f); // stale fixedExposure trap!
            WriteFloatParam(w, true, 0f);    // compensation
            WriteFloatParam(w, true, -2.2f); // limitMin
            WriteFloatParam(w, true, -1.8f); // limitMax
        });
        AddMonoBehaviour(file, bw, 314, 0, 1, 19, "Tonemapping", "576439E4EC96257377C83E3FB18A7D38", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpTonemappingMode.Neutral);
        });
        AddMonoBehaviour(file, bw, 315, 0, 1, 20, "Indirect", "569B008D5E16AC2B150193FB0F8BDBDC", w =>
        {
            WriteAlignedBool(w, true);
            WriteFloatParam(w, true, 2.5f);
            WriteIntParam(w, true, 255);
            WriteFloatParam(w, true, 1.5f);
            WriteIntParam(w, true, 255);
            WriteFloatParam(w, true, 3.0f);
        });
        AddMonoBehaviour(file, bw, 316, 0, 1, 21, "ColorAdj", "84331C03802A1740266F8FFF107F8429", w =>
        {
            WriteAlignedBool(w, true);
            WriteFloatParam(w, true, 0.1f);
            WriteFloatParam(w, true, 5f);
            WriteColorParam(w, true, 1f, 0.9f, 0.8f, 1f);
            WriteFloatParam(w, false, 0f);
            WriteFloatParam(w, true, 8f);
        });
        AddMonoBehaviour(file, bw, 317, 0, 1, 22, "SceneShadows", "A5B008DCF3E82B568C0B84066AEF8FC9", w =>
        {
            WriteAlignedBool(w, true); // active
            WriteAlignedBool(w, true); // interCascadeBorders
            WriteFloatParam(w, true, 80f); // maxShadowDistance
            WriteFloatParam(w, true, 1f);
            WriteIntParam(w, true, 3); // cascadeShadowSplitCount
            WriteFloatParam(w, true, 0.125f);
            WriteFloatParam(w, true, 0.375f);
            WriteFloatParam(w, true, 0.8f);
            WriteFloatParam(w, true, 0.125f);
            WriteFloatParam(w, true, 0.55f);
            WriteFloatParam(w, true, 1f);
            WriteFloatParam(w, true, 1f);
        });

        // Active DecalProjector GO #500 + Transform #501 + DecalProjector #502 (88B stripped binary layout)
        AddGameObjectAndTransform(file, 500, 501, "DecalActive", isActive: true, layer: 2, components: [501, 502]);
        AddMonoBehaviour(file, bw, 502, 500, 1, 23, "", "F54EDFE04581A382A1C52F26B9FB69E1", w =>
        {
            WritePPtr(w, 0, 999); // m_Material
            w.Write(150f);        // m_DrawDistance
            w.Write(0.9f);        // m_FadeScale
            w.Write(15f);         // m_StartAngleFade
            w.Write(95f);         // m_EndAngleFade
            w.Write(2f); w.Write(3f);     // m_UVScale
            w.Write(0.1f); w.Write(0.2f); // m_UVBias
            WriteAlignedBool(w, false);   // m_AffectsTransparency
            w.Write(0x4);         // m_DecalLayerMask
            w.Write(0);           // m_ScaleMode (ScaleInvariant)
            w.Write(0f); w.Write(0f); w.Write(0.5f); // m_Offset
            w.Write(4f); w.Write(2f); w.Write(1f);   // m_Size
            w.Write(0.75f);       // m_FadeFactor
            w.Write(2);           // m_Version
        });

        // Null-material DecalProjector #512 (must be skipped!)
        AddGameObjectAndTransform(file, 510, 511, "DecalNullMat", isActive: true, layer: 0, components: [511, 512]);
        AddMonoBehaviour(file, bw, 512, 510, 1, 23, "", "F54EDFE04581A382A1C52F26B9FB69E1", w =>
        {
            WritePPtr(w, 0, 0);   // null material
            w.Write(100f); w.Write(0.9f); w.Write(180f); w.Write(180f);
            w.Write(1f); w.Write(1f); w.Write(0f); w.Write(0f);
            WriteAlignedBool(w, false);
            w.Write(1); w.Write(0);
            w.Write(0f); w.Write(0f); w.Write(0f);
            w.Write(1f); w.Write(1f); w.Write(1f);
            w.Write(1f); w.Write(2);
        });

        // Inactive DecalProjector #522 (must be skipped!)
        AddGameObjectAndTransform(file, 520, 521, "DecalInactive", isActive: false, layer: 0, components: [521, 522]);
        AddMonoBehaviour(file, bw, 522, 520, 1, 23, "", "F54EDFE04581A382A1C52F26B9FB69E1", w =>
        {
            WritePPtr(w, 0, 999);
            w.Write(100f); w.Write(0.9f); w.Write(180f); w.Write(180f);
            w.Write(1f); w.Write(1f); w.Write(0f); w.Write(0f);
            WriteAlignedBool(w, false);
            w.Write(1); w.Write(0);
            w.Write(0f); w.Write(0f); w.Write(0f);
            w.Write(1f); w.Write(1f); w.Write(1f);
            w.Write(1f); w.Write(2);
        });

        // Probe GO #400 + Transform #401 + HDAdditionalReflectionData #402 (stripped binary layout)
        AddGameObjectAndTransform(file, 400, 401, "BakedHdrpProbe", isActive: true, layer: 0, components: [401, 402]);
        AddMonoBehaviour(file, bw, 402, 400, 1, 15, "", "4B06BEB017A114E2C104F5C6EFC307CD", w =>
        {
            byte[] body = new byte[848];
            using var bodyMs = new MemoryStream(body);
            using var bw2 = new BinaryWriter(bodyMs);
            bw2.Seek(16, SeekOrigin.Begin);
            bw2.Write(0); // type = ReflectionProbe
            bw2.Write(0); // mode = Baked
            bw2.Seek(32, SeekOrigin.Begin);
            bw2.Write(1.75f); // multiplier
            bw2.Write(0.9f);  // weight
            bw2.Write(173);   // lightLayer
            bw2.Seek(52, SeekOrigin.Begin);
            bw2.Write(0);     // shape = Box
            bw2.Write(20f); bw2.Write(10f); bw2.Write(30f); // boxSize
            bw2.Write(2f); bw2.Write(2f); bw2.Write(2f);    // blendPos
            bw2.Write(2f); bw2.Write(2f); bw2.Write(2f);    // blendNeg
            bw2.Seek(264, SeekOrigin.Begin);
            bw2.Write(0); // proxy shape = Box
            bw2.Seek(296, SeekOrigin.Begin);
            bw2.Write((byte)1); // useInfluenceVolumeAsProxyVolume
            bw2.Seek(824, SeekOrigin.Begin);
            WritePPtr(bw2, 0, 888); // m_BakedTexture
            WritePPtr(bw2, 0, 0);   // m_CustomTexture
            w.Write(body);
        });

        // Attach reader and also make globalgamemanagers resolve to this same synthetic file
        var bytes = backing.ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        var managers = CreateSyntheticSerializedFile(manager, "globalgamemanagers");
        managers.originalPath = file.originalPath;
        managers.m_Types = file.m_Types;
        managers.m_Objects = file.m_Objects;
        managers.Objects = file.Objects;
        managers.ObjectsDic = file.ObjectsDic;
        managers.ObjectInfoDic = file.ObjectInfoDic;
        managers.reader = file.reader.Clone();

        var probes = new List<Scene3DReflectionProbeInfo>();
        var data = SceneCameraReader.Read([file], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None, probes);

        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, data.ActiveRenderPipeline);
        Assert.Null(data.Volumes);
        Assert.NotNull(data.HdrpSettings);
        Assert.True(data.HdrpSettings!.Value.Decals);
        Assert.True(data.HdrpSettings.Value.DecalLayers);
        Assert.Equal(4, data.HdrpSettings.Value.DecalBufferCount);
        Assert.Equal(750f, data.HdrpSettings.Value.DecalDrawDistance);
        Assert.Equal(1024, data.HdrpSettings.Value.ResolveDirectionalShadowResolution(2));
        Assert.Equal(256, data.HdrpSettings.Value.ResolvePunctualShadowResolution(1));

        Assert.NotNull(data.HdrpVolumes);
        Assert.NotNull(data.HdrpVolumes!.DefaultProfile);
        Assert.Null(data.HdrpVolumes.DefaultProfile!.Tonemapping); // active=0 component was skipped!
        Assert.NotNull(data.HdrpVolumes.DefaultProfile.ShadowSettings);
        Assert.Equal(35f, data.HdrpVolumes.DefaultProfile.ShadowSettings!.MaxShadowDistance);
        Assert.Equal(2, data.HdrpVolumes.DefaultProfile.ShadowSettings.CascadeShadowSplitCount);

        var evaluated = HdrpVolumeSettings.Evaluate(data.HdrpVolumes, Vec3.Zero);
        Assert.Equal(Scene3DHdrpSkyType.Hdri, evaluated.SkyType);
        Assert.Equal(0.2f, evaluated.SkyIntensityMultiplier, precision: 5);
        Assert.Equal(777L, evaluated.HdriSky.Cubemap.PathId);
        Assert.Equal(Scene3DHdrpExposureMode.AutomaticHistogram, evaluated.Exposure.Mode);
        Assert.Equal(-2.0f, evaluated.Exposure.EffectiveEv100, precision: 5);
        Assert.Equal(Scene3DHdrpTonemappingMode.Neutral, evaluated.TonemappingMode);
        Assert.Equal(2.5f, evaluated.IndirectLighting.IndirectDiffuseMultiplier, precision: 4);
        Assert.Equal(1.5f, evaluated.IndirectLighting.ReflectionLightingMultiplier, precision: 4);
        Assert.Equal(3.0f, evaluated.IndirectLighting.ReflectionProbeIntensityMultiplier, precision: 4);
        Assert.Equal(0.1f, evaluated.ColorAdjustments.PostExposure, precision: 4);
        Assert.Equal(5f, evaluated.ColorAdjustments.Contrast, precision: 4);
        Assert.Equal(8f, evaluated.ColorAdjustments.Saturation, precision: 4);
        Assert.Equal(new Vec3(1f, 0.9f, 0.8f), evaluated.ColorAdjustments.ColorFilter);
        Assert.Equal(80f, evaluated.Shadows.MaxShadowDistance, precision: 4);
        Assert.Equal(3, evaluated.Shadows.CascadeShadowSplitCount);
        Assert.Equal(0.125f, evaluated.Shadows.CascadeShadowSplit0, precision: 5);
        Assert.Equal(0.375f, evaluated.Shadows.CascadeShadowSplit1, precision: 5);
        Assert.Equal(0.8f, evaluated.Shadows.CascadeShadowSplit2, precision: 5);
        Assert.Equal(0.55f, evaluated.Shadows.CascadeShadowBorder1, precision: 5);

        Assert.NotNull(data.HdrpDecalProjectors);
        var decal = Assert.Single(data.HdrpDecalProjectors!);
        Assert.Equal("DecalActive", decal.Name);
        Assert.Equal(500L, decal.GameObjectPathId);
        Assert.Equal(2, decal.Layer);
        Assert.Equal(999L, decal.MaterialPathId);
        Assert.Equal(150f, decal.DrawDistance);
        Assert.Equal(0.9f, decal.FadeScale);
        Assert.Equal(15f, decal.StartAngleFade);
        Assert.Equal(95f, decal.EndAngleFade);
        Assert.Equal(new Vec2(2f, 3f), decal.UVScale);
        Assert.Equal(new Vec2(0.1f, 0.2f), decal.UVBias);
        Assert.Equal(0.75f, decal.FadeFactor);
        Assert.Equal(0x4u, decal.DecalLayerMask);
        Assert.False(decal.AffectsTransparency);
        Assert.Equal(0, decal.ScaleMode);
        Assert.Equal(new Vec3(4f, 2f, 1f), decal.Size);
        Assert.Equal(new Vec3(0f, 0f, 0.5f), decal.Offset);
        AssertVec3Equal(new Vec3(0f, 0f, 0.5f), decal.BoundingCenterLH);

        var probe = Assert.Single(probes);
        Assert.True(probe.IsHdrpProbe);
        Assert.True(probe.IsEnabled);
        Assert.Equal(1.75f, probe.Intensity, precision: 4);
        Assert.Equal(0.9f, probe.ProbeWeight, precision: 4);
        Assert.Equal(173u, probe.LightLayerMask);
        Assert.Equal(new Vec3(20f, 10f, 30f), probe.BoxSize);
        Assert.Equal(2f, probe.BlendDistance, precision: 4);
        Assert.Equal(888L, probe.BakedTexture.PathId);
    }

    [Fact]
    public void Evaluate_FogBloomVignetteAoContactShadowsAndExtendedExposure_BlendsAndClampsProperly()
    {
        var globalVol = new Scene3DHdrpVolume(
            IsGlobal: true, Priority: 0f, Weight: 1f, BlendDistance: 0f, Layer: 0,
            Exposure: new Scene3DHdrpExposureOverride(
                Mode: Scene3DHdrpExposureMode.AutomaticHistogram,
                LimitMin: -2.5f, LimitMax: -1.0f,
                MeteringMode: 2, AdaptationMode: 1,
                AdaptationSpeedDarkToLight: 4f, AdaptationSpeedLightToDark: 2f,
                HistogramLowPercent: 40f, HistogramHighPercent: 90f,
                TargetMidGray: 2,
                ProceduralCenter: new Vec2(0.5f, 0.5f),
                ProceduralRadii: new Vec2(0.3f, 0.3f),
                ProceduralSoftness: 0.4f),
            Fog: new Scene3DHdrpFogOverride(
                Enabled: true, ColorMode: 1, TintLinear: new Vec3(0.6f, 0.7f, 0.8f),
                MaxFogDistance: 1000f, MipFogMaxMip: 0.4f, MipFogNear: 10f, MipFogFar: 600f,
                BaseHeight: -10f, MaximumHeight: 90f, MeanFreePath: 200f, EnableVolumetricFog: true),
            Bloom: new Scene3DHdrpBloomOverride(1.0f, 0.2f, 0.6f, new Vec3(1f, 0.8f, 0.6f), 0.1f),
            Vignette: new Scene3DHdrpVignetteOverride(0, new Vec3(0.1f, 0f, 0f), new Vec2(0.5f, 0.5f), 0.4f, 0.5f, 0.6f, true, 0.8f),
            AmbientOcclusion: new Scene3DHdrpAoOverride(0.6f, 0.2f, 1.5f, 0.4f, 8, 48),
            ContactShadows: new Scene3DHdrpContactShadowsOverride(true, 0.2f, 0.8f, 0.5f, 40f, 0f, 4f, 0f, 0.2f, 0.15f, 8));

        var localCollider = new Scene3DVolumeCollider(new Vec3(10f, 0f, 0f), Quat.Identity, new Vec3(2f, 2f, 2f), 0f);
        var localVol = new Scene3DHdrpVolume(
            IsGlobal: false, Priority: 5f, Weight: 1f, BlendDistance: 4f, Layer: 0,
            Colliders: [localCollider],
            Fog: new Scene3DHdrpFogOverride(MeanFreePath: 100f),
            Bloom: new Scene3DHdrpBloomOverride(Intensity: 0.6f),
            Vignette: new Scene3DHdrpVignetteOverride(Intensity: 0.8f),
            AmbientOcclusion: new Scene3DHdrpAoOverride(Intensity: 1.0f, StepCount: 16),
            ContactShadows: new Scene3DHdrpContactShadowsOverride(Opacity: 0.4f, SampleCount: 16));

        var stack = new Scene3DHdrpVolumeStack(null, [globalVol, localVol]);

        // Halfway in blend range (box face at x=8, eye at x=6 -> dist=2, blend=4 -> w=0.75)
        var half = HdrpVolumeSettings.Evaluate(stack, new Vec3(6f, 0f, 0f), volumeLayerMask: 1u);
        Assert.Equal(2, half.Exposure.TargetMidGray);
        Assert.Equal(18.0f, HdrpVolumeSettings.ComputeExposureCalibrationK(half.Exposure.TargetMidGray));
        Assert.Equal(4f, half.Exposure.AdaptationSpeedDarkToLight, precision: 4);
        Assert.Equal(40f, half.Exposure.HistogramLowPercent, precision: 4);
        Assert.Equal(90f, half.Exposure.HistogramHighPercent, precision: 4);
        Assert.True(half.Fog.Enabled);
        Assert.Equal(125f, half.Fog.MeanFreePath, precision: 4);
        Assert.Equal(0.5f, half.Bloom.Intensity, precision: 4);
        Assert.Equal(0.7f, half.Vignette.Intensity, precision: 4);
        Assert.Equal(0.9f, half.AmbientOcclusion.Intensity, precision: 4);
        Assert.Equal(14, half.AmbientOcclusion.StepCount);
        Assert.True(half.ContactShadows.Enable);
        Assert.Equal(0.5f, half.ContactShadows.Opacity, precision: 4);
        Assert.Equal(14, half.ContactShadows.SampleCount);
    }

    [Fact]
    public void ReadHdrpLight_ClassifiesHdrp12_14And17AreaProjectorAndCookieLights()
    {
        var baseFields = new System.Collections.Hashtable
        {
            ["m_LinkShadowLayers"] = true,
            ["m_LightlayersMask"] = 1,
            ["m_InnerSpotPercent"] = 20f,
            ["m_LightDimmer"] = 1f,
            ["m_ShapeRadius"] = 0.025f,
            ["m_FadeDistance"] = 10000f,
            ["m_ApplyRangeAttenuation"] = true,
            ["m_AffectDiffuse"] = true,
            ["m_AffectSpecular"] = true,
            ["m_SpotLightShape"] = 0,
            ["m_PointlightHDType"] = 0,
            ["m_AreaLightShape"] = 0,
            ["m_ShapeWidth"] = 2.5f,
            ["m_ShapeHeight"] = 1.5f,
            ["m_AspectRatio"] = 1.6f,
            ["m_BarnDoorAngle"] = 75f,
            ["m_BarnDoorLength"] = 0.15f,
            ["m_SpotIESCutoffPercent"] = 85f
        };

        // 1. HDRP 12/14 realtime Area Rect stored on Light.m_Type == Point + m_PointlightHDType == 1
        var hdrp14RectFields = new System.Collections.Hashtable(baseFields)
        {
            ["m_PointlightHDType"] = 1,
            ["m_AreaLightShape"] = 0
        };
        var rectFromPoint = SceneCameraReader.ReadHdrpLight(
            new Scene3DLightInfo("Rect14", LightType.Point, Vec3.Zero, Vec3.One, 120f, 12f, true),
            hdrp14RectFields);
        Assert.True(rectFromPoint.IsRealtimeContributor);
        Assert.Equal(6, rectFromPoint.Hdrp!.Value.GpuLightType);
        Assert.Equal(2.5f, rectFromPoint.Hdrp.Value.ShapeWidth, precision: 4);
        Assert.Equal(1.5f, rectFromPoint.Hdrp.Value.ShapeHeight, precision: 4);
        Assert.Equal(75f, rectFromPoint.Hdrp.Value.BarnDoorAngle, precision: 4);
        Assert.Equal(0.15f, rectFromPoint.Hdrp.Value.BarnDoorLength, precision: 4);

        // 2. HDRP 14 realtime Area Tube stored on Light.m_Type == Point + m_PointlightHDType == 1, m_AreaLightShape == 1
        var hdrp14TubeFields = new System.Collections.Hashtable(baseFields)
        {
            ["m_PointlightHDType"] = 1,
            ["m_AreaLightShape"] = 1
        };
        var tubeFromPoint = SceneCameraReader.ReadHdrpLight(
            new Scene3DLightInfo("Tube14", LightType.Point, Vec3.Zero, Vec3.One, 0.11f, 8f, true),
            hdrp14TubeFields);
        Assert.True(tubeFromPoint.IsRealtimeContributor);
        Assert.Equal(5, tubeFromPoint.Hdrp!.Value.GpuLightType);

        // 3. HDRP 12/14 Spot Pyramid with cookie
        var pyramidFields = new System.Collections.Hashtable(baseFields)
        {
            ["m_SpotLightShape"] = 1
        };
        var cookieRef = new Scene3DAssetRef("sharedassets0.assets", 42L, "sharedassets0.assets#42");
        var pyramid14 = SceneCameraReader.ReadHdrpLight(
            new Scene3DLightInfo("Pyr14", LightType.Spot, Vec3.Zero, Vec3.One, 160f, 15f, true),
            pyramidFields,
            lightCookieRef: cookieRef);
        Assert.Equal(3, pyramid14.Hdrp!.Value.GpuLightType);
        Assert.Equal(1.6f, pyramid14.Hdrp.Value.AspectRatio, precision: 4);
        Assert.Equal(cookieRef, pyramid14.Hdrp.Value.CookieTextureRef);
        Assert.Equal(1, pyramid14.Hdrp.Value.CookieMode);

        // 4. Unity 6 (HDRP 17) native Light.m_Type: 3=Rectangle, 5=Pyramid, 6=Box, 7=Tube
        var frame17 = new Scene3DHdrpFrameSettings(true, true, 4, HdrpGeneration: 17);
        var u6Rect = SceneCameraReader.ReadHdrpLight(
            new Scene3DLightInfo("Rect17", LightType.Area, Vec3.Zero, Vec3.One, 120f, 12f, true),
            baseFields, frame17);
        Assert.True(u6Rect.IsRealtimeContributor);
        Assert.Equal(6, u6Rect.Hdrp!.Value.GpuLightType);

        var u6Pyr = SceneCameraReader.ReadHdrpLight(
            new Scene3DLightInfo("Pyr17", (LightType)5, Vec3.Zero, Vec3.One, 160f, 15f, true),
            baseFields, frame17, lightCookieRef: cookieRef);
        Assert.True(u6Pyr.IsRealtimeContributor);
        Assert.Equal(3, u6Pyr.Hdrp!.Value.GpuLightType);
        Assert.Equal(1, u6Pyr.Hdrp.Value.SpotShape);

        var u6Box = SceneCameraReader.ReadHdrpLight(
            new Scene3DLightInfo("Box17", (LightType)6, Vec3.Zero, Vec3.One, 80f, 10f, true),
            baseFields, frame17);
        Assert.True(u6Box.IsRealtimeContributor);
        Assert.Equal(4, u6Box.Hdrp!.Value.GpuLightType);
        Assert.Equal(2, u6Box.Hdrp.Value.SpotShape);

        var u6Tube = SceneCameraReader.ReadHdrpLight(
            new Scene3DLightInfo("Tube17", (LightType)7, Vec3.Zero, Vec3.One, 40f, 10f, true),
            baseFields, frame17);
        Assert.True(u6Tube.IsRealtimeContributor);
        Assert.Equal(5, u6Tube.Hdrp!.Value.GpuLightType);

        // 5. Non-HDRP Built-in/URP Area light (Hdrp == null) must NOT become a realtime contributor
        var legacyArea = new Scene3DLightInfo("LegacyArea", LightType.Area, Vec3.Zero, Vec3.One, 10f, 10f, true);
        Assert.False(legacyArea.IsRealtimeContributor);
    }

    [Fact]
    public void SelectBestReflectionProbes_HandlesAsymmetricBlendAndFiltersPlanarProbes()
    {
        var asymProbe = new Scene3DReflectionProbeInfo(
            "AsymBox", Vec3.Zero, new Vec3(10f, 10f, 10f), Vec3.Zero,
            1f, 0f, true, 1, true, 0, true,
            new Scene3DAssetRef("CAB-p", 10L, "CAB-p#10"), Scene3DAssetRef.Empty)
        {
            IsHdrpProbe = true,
            ProbeType = 0,
            BlendDistancePositive = new Vec3(4f, 0f, 0f),
            BlendDistanceNegative = new Vec3(1f, 0f, 0f),
            LightLayerMask = 0xFFu,
            ProbeWeight = 1f
        };

        var planarProbe = new Scene3DReflectionProbeInfo(
            "PlanarMirror", Vec3.Zero, new Vec3(20f, 20f, 20f), Vec3.Zero,
            1f, 0f, false, 100, true, 0, true,
            new Scene3DAssetRef("CAB-p", 11L, "CAB-p#11"), Scene3DAssetRef.Empty)
        {
            IsHdrpProbe = true,
            ProbeType = 1, // PlanarProbe must be excluded from cubemap selection!
            LightLayerMask = 0xFFu,
            ProbeWeight = 1f
        };

        // At +X=3 (marginPos.X = 5 - 3 = 2, blendPos.X = 4 -> weight 0.5)
        Span<HdrpWeightedReflectionProbe> slots = new HdrpWeightedReflectionProbe[2];
        int countPos = HdrpVolumeSettings.SelectBestReflectionProbes([planarProbe, asymProbe], new Vec3(3f, 0f, 0f), slots);
        Assert.Equal(1, countPos);
        Assert.Equal("AsymBox", slots[0].Probe.Name);
        Assert.Equal(0.5f, slots[0].Weight, precision: 4);

        // At -X=-4.5 (marginNeg.X = 5 + (-4.5) = 0.5, blendNeg.X = 1 -> weight 0.5)
        int countNeg = HdrpVolumeSettings.SelectBestReflectionProbes([planarProbe, asymProbe], new Vec3(-4.5f, 0f, 0f), slots);
        Assert.Equal(1, countNeg);
        Assert.Equal(0.5f, slots[0].Weight, precision: 4);
    }

    [Fact]
    public void SceneCameraReader_ReadsStrippedHdrp12And17GlobalSettingsAndExtendedVolumeComponents()
    {
        // Verify HDRP 17 GraphicsSettings (B256A381CA4E71209D4957BC77A56694) + ManagedReferencesRegistry global settings
        // + HDRP 14 Fog/Bloom/Vignette/SSAO/ContactShadows/Exposure(with 3 variable-length curves)/DiffusionProfileSettings
        using var manager = new AssetsManager();
        var file = CreateSyntheticSerializedFile(manager, "level0");
        file.version = [6000, 0, 85, 2];
        file.originalPath = Path.Combine(Path.GetTempPath(), "hdrp17-stripped-test", "level0");
        EnsureType(file, ClassIDType.GameObject);

        AddMonoScript(file, 10, "HDRenderPipelineAsset", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 11, "HDRenderPipelineGlobalSettings", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 12, "Volume", "UnityEngine.Rendering");
        AddMonoScript(file, 13, "VolumeProfile", "UnityEngine.Rendering");
        AddMonoScript(file, 14, "Fog", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 15, "Bloom", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 16, "Vignette", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 17, "AmbientOcclusion", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 18, "ContactShadows", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 19, "Exposure", "UnityEngine.Rendering.HighDefinition");
        AddMonoScript(file, 20, "DiffusionProfileSettings", "UnityEngine.Rendering.HighDefinition");

        using var backing = new MemoryStream();
        using var bw = new BinaryWriter(backing);

        // Unity 6 GraphicsSettings (B256A381CA4E71209D4957BC77A56694): direct 12B PPtr after 8B flags!
        AddBinaryObject(file, bw, 50, ClassIDType.GraphicsSettings, "B256A381CA4E71209D4957BC77A56694", w =>
        {
            w.Write(new byte[7 * 16 + 4]); // 7 builtin shaders + video mode
            w.Write(0); // alwaysIncluded
            w.Write(0); // preloaded
            w.Write(0); // preloading time limit
            WritePPtr(w, 0, 0); // default sprite mat
            WritePPtr(w, 0, 100); // custom render pipeline
            w.Write(new byte[16 + 3 * 16]); // transparency sorting + tier settings
            w.Write(0); // platforms count
            w.Write(new byte[8]); // 8B aligned flags in Unity 6!
            WritePPtr(w, 0, 101); // m_CurrentRenderPipelineGlobalSettings
            w.Write(1); // m_DefaultRenderingLayerMask
            w.Write((short)0); // trailing bools
        });

        // HDRP 17 HDRenderPipelineAsset (E98D183460D7C861AD1006792A079F16)
        AddMonoBehaviour(file, bw, 100, 0, 1, 10, "HDRP17Asset", "E98D183460D7C861AD1006792A079F16", w =>
        {
            w.Write(25); // m_Version
            w.Write(new byte[3 * 172]); // 3x ObsoleteFrameSettings
            w.Write(new byte[2 * 12]);  // 2x obsolete profile PPtrs
            w.Write(new byte[3 * 64]);  // 3x obsolete FrameSettings (64B each in HDRP 17)
            for (int i = 0; i < 4; i++) w.Write(0); // 4 empty string lists
            w.Write(0); w.Write(0); // obsolete log level + lens attenuation
            w.Write(0); // obsolete diffusion profile list
            w.Write(new byte[6 * 4]); // 6 flags
            WriteEmptyScalableSetting(w); // sssSampleBudget
            WriteEmptyScalableSetting(w); // sssDownsampleSteps
            w.Write(new byte[2 * 4]); // volumetrics, clouds
            WriteAlignedBool(w, true); // supportLightLayers
            WriteAlignedBool(w, false); // renderingLayerMaskBuffer
            w.Write(new byte[19 * 4]); // water..litShaderMode
            WriteEmptyScalableSetting(w); // planar
            WriteEmptyScalableSetting(w); // cube
            WriteAlignedBool(w, true); // supportDecals
            WriteAlignedBool(w, true); // supportDecalLayers
            WriteAlignedBool(w, true); // supportSurfaceGradient
            WriteAlignedBool(w, false); // decalNormalBufferHP
            w.Write(new byte[21 * 4]); // highQualityLineRendering..supportedRayTracingMode
            w.Write(new byte[26 * 4]); // lightLoopSettings
            w.Write(new byte[14 * 4]); // hdShadowInitParams
            WriteIntScalableSetting(w, 256, 512, 1024, 2048);
            WriteIntScalableSetting(w, 256, 512, 1024, 2048);
            WriteEmptyScalableSetting(w);
            w.Write(new byte[6 * 4]); // shadow limits
            w.Write(900); w.Write(2048); w.Write(2048);
            WriteEmptyScalableSetting(w); // transparentTextureResolution
            WriteAlignedBool(w, true); // perChannelMask -> 4RT
        });

        // HDRP 17 HDRenderPipelineGlobalSettings (51E738DF7DAED2400FC32DD96CFD2D8E) with ManagedReferencesRegistry v2 entries
        AddMonoBehaviour(file, bw, 101, 0, 1, 11, "HDRP17Globals", "51E738DF7DAED2400FC32DD96CFD2D8E", w =>
        {
            WriteManagedRefHeader(w, "LensSettings");
            w.Write(0); // m_Version
            w.Write(1); // m_LensAttenuationMode = Perfect
            WriteManagedRefHeader(w, "RenderingPathFrameSettings");
            w.Write(0); // m_Version
            w.Write((1UL << 30) | (1UL << 12)); // data1: LightLayers | Decals
            w.Write(1UL << (96 - 64));          // data2: DecalLayers
            WriteManagedRefHeader(w, "HDRPDefaultVolumeProfileSettings");
            w.Write(0); // m_Version
            WritePPtr(w, 0, 200); // m_VolumeProfile
            WriteManagedRefHeader(w, "HDRenderPipelineRuntimeAssets");
            w.Write(0); // m_Version
            WritePPtr(w, 0, 210); // m_DefaultDiffusionProfile
        });

        // Default VolumeProfile #200 with Fog(#201), Bloom(#202), Vignette(#203), AmbientOcclusion(#204), ContactShadows(#205), Exposure(#206)
        AddMonoBehaviour(file, bw, 200, 0, 1, 13, "DefaultProfile17", "415316B9BBC4E339C901A46503E2790B", w =>
        {
            w.Write(6);
            WritePPtr(w, 0, 201);
            WritePPtr(w, 0, 202);
            WritePPtr(w, 0, 203);
            WritePPtr(w, 0, 204);
            WritePPtr(w, 0, 205);
            WritePPtr(w, 0, 206);
        });
        AddMonoBehaviour(file, bw, 201, 0, 1, 14, "Fog", "858BB6FAD6CC40C4869A8439D250F62F", w =>
        {
            WriteAlignedBool(w, true); // active
            WriteIntParam(w, false, 1); // quality
            WriteBoolParam(w, true, true); // enabled
            WriteIntParam(w, true, 0); // ConstantColor
            WriteColorParam(w, true, 0.2f, 0.3f, 0.4f, 1f); // color
            WriteColorParam(w, true, 0.8f, 0.9f, 1f, 1f); // tint
            WriteFloatParam(w, true, 800f); // maxFogDistance
            WriteFloatParam(w, true, 0.3f); // mipFogMaxMip
            WriteFloatParam(w, true, 5f); // mipFogNear
            WriteFloatParam(w, true, 400f); // mipFogFar
            WriteFloatParam(w, true, -10f); // baseHeight
            WriteFloatParam(w, true, 60f); // maximumHeight
            WriteFloatParam(w, true, 125f); // meanFreePath
            WriteBoolParam(w, true, true); // enableVolumetricFog
            w.Write(new byte[240 - 132]); // remainder
        });
        AddMonoBehaviour(file, bw, 202, 0, 1, 15, "Bloom", "D9F8AC82B6A20281CD7EFEA199C0D1FE", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, false, 1); // quality
            WriteFloatParam(w, true, 1.2f); // threshold
            WriteFloatParam(w, true, 0.3f); // intensity
            WriteFloatParam(w, true, 0.65f); // scatter
            WriteColorParam(w, true, 1f, 0.5f, 0f, 1f); // tint (sRGB -> Linear!)
            WriteAlignedBool(w, false); WritePPtr(w, 0, 0); // dirtTexture
            WriteFloatParam(w, true, 0.4f); // dirtIntensity
            w.Write(new byte[112 - 80]);
        });
        AddMonoBehaviour(file, bw, 203, 0, 1, 16, "Vignette", "B807216D90FEDB10E3AB12AE40F5E883", w =>
        {
            WriteAlignedBool(w, true); // NO quality!
            WriteIntParam(w, true, 0); // Procedural
            WriteColorParam(w, true, 0.5f, 0f, 0f, 1f); // sRGB -> Linear!
            WriteAlignedBool(w, true); w.Write(0.45f); w.Write(0.55f); // center
            WriteFloatParam(w, true, 0.4f); // intensity
            WriteFloatParam(w, true, 0.6f); // smoothness
            WriteFloatParam(w, true, 0.7f); // roundness
            WriteBoolParam(w, true, true); // rounded
            WriteAlignedBool(w, false); WritePPtr(w, 0, 0); // mask
            WriteFloatParam(w, true, 0.9f); // opacity
        });
        AddMonoBehaviour(file, bw, 204, 0, 1, 17, "AmbientOcclusion", "8924622D07BC30C18619FE755A532FCB", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, false, 1); // quality
            WriteBoolParam(w, false, false); // rayTracing
            WriteFloatParam(w, true, 0.75f); // intensity
            WriteFloatParam(w, true, 0.25f); // directLightingStrength
            WriteFloatParam(w, true, 1.5f); // radius
            w.Write(new byte[5 * 8]); // 5 skipped params
            WriteFloatParam(w, true, 0.6f); // specularOcclusion
            w.Write(new byte[2 * 8]); // 2 skipped params
            WriteIntParam(w, true, 12); // m_StepCount
            WriteBoolParam(w, false, false); // m_FullResolution
            WriteIntParam(w, true, 64); // m_MaximumRadiusInPixels
        });
        AddMonoBehaviour(file, bw, 205, 0, 1, 18, "ContactShadows", "4EE522268A4A674C67AE84FED33C642A", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, false, 1); // quality
            WriteBoolParam(w, true, true); // enable
            WriteFloatParam(w, true, 0.12f); // length
            WriteFloatParam(w, true, 0.85f); // opacity
            WriteFloatParam(w, true, 0.5f); // distanceScaleFactor
            WriteFloatParam(w, true, 45f); // maxDistance
            WriteFloatParam(w, true, 0.25f); // minDistance
            WriteFloatParam(w, true, 6f); // fadeDistance
            WriteFloatParam(w, true, 0.5f); // fadeInDistance
            WriteFloatParam(w, true, 0.3f); // rayBias
            WriteFloatParam(w, true, 0.2f); // thicknessScale
            WriteIntParam(w, true, 14); // m_SampleCount
        });
        AddMonoBehaviour(file, bw, 206, 0, 1, 19, "Exposure", "0363343DDEBC3A5B7B76284D9E6A39EA", w =>
        {
            WriteAlignedBool(w, true);
            WriteIntParam(w, true, (int)Scene3DHdrpExposureMode.AutomaticHistogram);
            WriteIntParam(w, true, 2); // CenterWeighted
            WriteIntParam(w, false, 1); // luminanceSource
            WriteFloatParam(w, false, 0f);
            WriteFloatParam(w, true, 0.25f); // compensation
            WriteFloatParam(w, true, -2.5f); // limitMin
            WriteFloatParam(w, true, -0.5f); // limitMax
            WriteAnimationCurveParam(w, keyCount: 3); // variable-length 3-key curve!
            WriteAnimationCurveParam(w, keyCount: 2);
            WriteAnimationCurveParam(w, keyCount: 0); // 0-key curve!
            WriteIntParam(w, true, 1); // Progressive
            WriteFloatParam(w, true, 4.5f); // speedD2L
            WriteFloatParam(w, true, 1.5f); // speedL2D
            WriteAlignedBool(w, false); WritePPtr(w, 0, 0); // weightTextureMask
            WriteAlignedBool(w, true); w.Write(35f); w.Write(85f); // histogramPercentages
            WriteBoolParam(w, false, false); // histogramUseCurveRemapping
            WriteIntParam(w, true, 1); // Grey14 (K=14.0)
            WriteBoolParam(w, false, false); // centerAroundExposureTarget
            WriteAlignedBool(w, true); w.Write(0.4f); w.Write(0.6f); // proceduralCenter
            WriteAlignedBool(w, true); w.Write(0.25f); w.Write(0.35f); // proceduralRadii
            WriteFloatParam(w, false, -30f);
            WriteFloatParam(w, false, 30f);
            WriteFloatParam(w, true, 0.65f); // proceduralSoftness
        });
        // DiffusionProfileSettings #210 (HDRP 14 68B layout)
        AddMonoBehaviour(file, bw, 210, 0, 1, 20, "SkinProfile", "5E89DEE8842B55780D1A95E840F0DEAF", w =>
        {
            w.Write(0.75f); w.Write(0.25f); w.Write(0.15f); w.Write(1f); // scatteringDistance
            w.Write(2.0f); // scatteringDistanceMultiplier
            w.Write(1f); w.Write(0.8f); w.Write(0.6f); w.Write(1f); // transmissionTint
            w.Write(0u); // texturingMode
            w.Write(1u); // transmissionMode
            w.Write(0f); w.Write(0.5f); // thicknessRemap
            w.Write(1f); // worldScale
            w.Write(1.4f); // ior
            w.Write(0x406425F8u); // hash
            w.Write(2); // m_Version
        });

        var bytes = backing.ToArray();
        file.reader = new FileReader(file.originalPath, new MemoryStream(bytes, writable: false)) { Endian = EndianType.LittleEndian };
        var managers = CreateSyntheticSerializedFile(manager, "globalgamemanagers");
        managers.version = file.version;
        managers.originalPath = file.originalPath;
        managers.m_Types = file.m_Types;
        managers.m_Objects = file.m_Objects;
        managers.Objects = file.Objects;
        managers.ObjectsDic = file.ObjectsDic;
        managers.ObjectInfoDic = file.ObjectInfoDic;
        managers.reader = file.reader.Clone();

        var data = SceneCameraReader.Read([file], resolveDiskPath: null, manager.TypeTreeStore, [], CancellationToken.None);
        Assert.Null(data.ShaderError);
        Assert.Equal(PlayerRenderPipelineSettings.HighDefinition, data.ActiveRenderPipeline);
        Assert.NotNull(data.HdrpSettings);
        Assert.Equal(17, data.HdrpSettings!.Value.HdrpGeneration);
        Assert.True(data.HdrpSettings.Value.Decals);
        Assert.True(data.HdrpSettings.Value.DecalLayers);
        Assert.True(data.HdrpSettings.Value.DecalSurfaceGradient);
        Assert.Equal(4, data.HdrpSettings.Value.DecalBufferCount);
        Assert.Equal(900f, data.HdrpSettings.Value.DecalDrawDistance);

        Assert.NotNull(data.HdrpVolumes);
        Assert.Equal(1, data.HdrpVolumes!.LensAttenuationMode);
        var dp = Assert.Single(data.HdrpVolumes.DiffusionProfiles!);
        Assert.Equal(0x406425F8u, dp.Hash);
        Assert.Equal(2.0f, dp.ScatteringDistanceMultiplier, precision: 4);
        Assert.Equal(1.4f, dp.Ior, precision: 4);

        var evaluated = HdrpVolumeSettings.Evaluate(data.HdrpVolumes, Vec3.Zero);
        Assert.True(evaluated.Fog.Enabled);
        Assert.Equal(0, evaluated.Fog.ColorMode);
        Assert.Equal(125f, evaluated.Fog.MeanFreePath, precision: 4);
        Assert.Equal(1.2f, evaluated.Bloom.Threshold, precision: 4);
        Assert.Equal(0.3f, evaluated.Bloom.Intensity, precision: 4);
        Assert.Equal(MathF.Pow((0.5f + 0.055f) / 1.055f, 2.4f), evaluated.Bloom.TintLinear.Y, precision: 4);
        Assert.Equal(0.4f, evaluated.Vignette.Intensity, precision: 4);
        Assert.Equal(new Vec2(0.45f, 0.55f), evaluated.Vignette.Center);
        Assert.Equal(0.75f, evaluated.AmbientOcclusion.Intensity, precision: 4);
        Assert.Equal(12, evaluated.AmbientOcclusion.StepCount);
        Assert.Equal(64, evaluated.AmbientOcclusion.MaximumRadiusInPixels);
        Assert.True(evaluated.ContactShadows.Enable);
        Assert.Equal(14, evaluated.ContactShadows.SampleCount);
        Assert.Equal(2, evaluated.Exposure.MeteringMode);
        Assert.Equal(4.5f, evaluated.Exposure.AdaptationSpeedDarkToLight, precision: 4);
        Assert.Equal(35f, evaluated.Exposure.HistogramLowPercent, precision: 4);
        Assert.Equal(85f, evaluated.Exposure.HistogramHighPercent, precision: 4);
        Assert.Equal(1, evaluated.Exposure.TargetMidGray);
        Assert.Equal(new Vec2(0.4f, 0.6f), evaluated.Exposure.ProceduralCenter);
        Assert.Equal(0.65f, evaluated.Exposure.ProceduralSoftness, precision: 4);
    }

    private static SerializedFile CreateSyntheticSerializedFile(AssetsManager manager, string fileName)
    {
        var sf = (SerializedFile)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(SerializedFile));
        sf.assetsManager = manager;
        sf.fileName = fileName;
        sf.fullName = fileName;
        sf.originalPath = string.Empty;
        sf.Objects = new List<AssetStudio.Object>();
        sf.ObjectsDic = new Dictionary<long, AssetStudio.Object>();
        sf.m_Externals = new List<FileIdentifier>();
        sf.m_Objects = new List<ObjectInfo>();
        sf.ObjectInfoDic = new Dictionary<long, ObjectInfo>();
        sf.m_Types = new List<SerializedType>();
        sf.version = [2022, 3, 39, 1];
        sf.buildType = new BuildType("f");
        sf.m_TargetPlatform = BuildTarget.StandaloneWindows64;
        sf.header = new SerializedFileHeader { m_Version = SerializedFileFormatVersion.LargeFilesSupport };
        typeof(SerializedFile)
            .GetField("objectCollectionLock", BindingFlags.Instance | BindingFlags.NonPublic)
            ?.SetValue(sf, new object());
        manager.assetsFileList.Add(sf);
        manager.assetsFileIndexCache[fileName] = manager.assetsFileList.Count - 1;
        return sf;
    }

    private static void AddMonoScript(SerializedFile file, long pathId, string className, string ns)
    {
        var ms = (MonoScript)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(MonoScript));
        ms.assetsFile = file;
        ms.m_PathID = pathId;
        ms.type = ClassIDType.MonoScript;
        ms.m_ClassName = className;
        ms.m_Namespace = ns;
        ms.m_AssemblyName = "Unity.RenderPipelines.HighDefinition.Runtime.dll";
        file.Objects.Add(ms);
        file.ObjectsDic[pathId] = ms;
    }

    private static void AddGameObjectAndTransform(SerializedFile file, long goId, long trId, string name, bool isActive, int layer, long[] components)
    {
        EnsureType(file, ClassIDType.GameObject);
        EnsureType(file, ClassIDType.Transform);
        var go = (GameObject)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(GameObject));
        go.assetsFile = file;
        go.m_PathID = goId;
        go.type = ClassIDType.GameObject;
        go.m_Name = name;
        go.m_IsActive = isActive;
        go.m_Layer = layer;
        go.m_Components = new PPtr<Component>[components.Length];
        for (int i = 0; i < components.Length; i++)
            go.m_Components[i] = new PPtr<Component>(0, components[i], file);

        var tr = (Transform)System.Runtime.CompilerServices.RuntimeHelpers.GetUninitializedObject(typeof(Transform));
        tr.assetsFile = file;
        tr.m_PathID = trId;
        tr.type = ClassIDType.Transform;
        tr.m_GameObject = new PPtr<GameObject>(0, goId, file);
        tr.m_LocalPosition = Vector3.Zero;
        tr.m_LocalRotation = new Quaternion(0f, 0f, 0f, 1f);
        tr.m_LocalScale = Vector3.One;
        tr.m_Father = new PPtr<Transform>(0, 0, file);
        tr.m_Children = [];
        go.m_Transform = tr;

        file.Objects.Add(go);
        file.ObjectsDic[goId] = go;
        file.Objects.Add(tr);
        file.ObjectsDic[trId] = tr;
    }

    private static void AddBinaryObject(SerializedFile file, BinaryWriter bw, long pathId, ClassIDType classId, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        writeBody(bw);
        long size = bw.BaseStream.Position - start;
        var st = new SerializedType { classID = (int)classId, m_OldTypeHash = Convert.FromHexString(hashHex) };
        file.m_Types.Add(st);
        var info = new ObjectInfo { m_PathID = pathId, byteStart = start, byteSize = (uint)size, classID = (int)classId, serializedType = st };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void AddMonoBehaviour(SerializedFile file, BinaryWriter bw, long pathId, long goPathId, byte enabled, long scriptPathId, string name, string hashHex, Action<BinaryWriter> writeBody)
    {
        long start = bw.BaseStream.Position;
        WritePPtr(bw, 0, goPathId);
        bw.Write(enabled);
        Align4(bw);
        WritePPtr(bw, 0, scriptPathId);
        byte[] nameBytes = System.Text.Encoding.UTF8.GetBytes(name);
        bw.Write(nameBytes.Length);
        bw.Write(nameBytes);
        Align4(bw);
        writeBody(bw);
        long size = bw.BaseStream.Position - start;

        var st = new SerializedType
        {
            classID = (int)ClassIDType.MonoBehaviour,
            m_ScriptTypeIndex = (short)file.m_Types.Count,
            m_OldTypeHash = Convert.FromHexString(hashHex)
        };
        file.m_Types.Add(st);
        var info = new ObjectInfo
        {
            m_PathID = pathId,
            byteStart = start,
            byteSize = (uint)size,
            classID = (int)ClassIDType.MonoBehaviour,
            serializedType = st
        };
        file.m_Objects.Add(info);
        file.ObjectInfoDic[pathId] = info;
    }

    private static void EnsureType(SerializedFile file, ClassIDType id)
    {
        if (!file.m_Types.Exists(t => t.classID == (int)id))
            file.m_Types.Add(new SerializedType { classID = (int)id });
    }

    private static void WritePPtr(BinaryWriter bw, int fileId, long pathId)
    {
        bw.Write(fileId);
        bw.Write(pathId);
    }

    private static void WriteAlignedBool(BinaryWriter bw, bool value)
    {
        bw.Write((byte)(value ? 1 : 0));
        Align4(bw);
    }

    private static void WriteBoolParam(BinaryWriter bw, bool ov, bool value)
    {
        WriteAlignedBool(bw, ov);
        WriteAlignedBool(bw, value);
    }

    private static void WriteIntParam(BinaryWriter bw, bool ov, int value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteFloatParam(BinaryWriter bw, bool ov, float value)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(value);
    }

    private static void WriteColorParam(BinaryWriter bw, bool ov, float r, float g, float b, float a)
    {
        WriteAlignedBool(bw, ov);
        bw.Write(r); bw.Write(g); bw.Write(b); bw.Write(a);
    }

    private static void WriteAnimationCurveParam(BinaryWriter bw, int keyCount)
    {
        WriteAlignedBool(bw, false); // m_OverrideState
        bw.Write(keyCount);
        bw.Write(new byte[keyCount * 28]); // keyframes
        bw.Write(2); // m_PreInfinity
        bw.Write(2); // m_PostInfinity
        bw.Write(4); // m_RotationOrder
    }

    private static void WriteManagedRefHeader(BinaryWriter bw, string className)
    {
        bw.Write(1L); // rid
        WriteAlignedString(bw, className);
        WriteAlignedString(bw, "UnityEngine.Rendering.HighDefinition");
        WriteAlignedString(bw, "Unity.RenderPipelines.HighDefinition.Runtime");
    }

    private static void WriteAlignedString(BinaryWriter bw, string value)
    {
        byte[] bytes = System.Text.Encoding.UTF8.GetBytes(value);
        bw.Write(bytes.Length);
        bw.Write(bytes);
        Align4(bw);
    }

    private static void WriteEmptyScalableSetting(BinaryWriter bw)
    {
        bw.Write(0); // values array length
        bw.Write(0); // schema id string length
    }

    private static void WriteIntScalableSetting(BinaryWriter bw, params int[] values)
    {
        bw.Write(values.Length);
        for (int i = 0; i < values.Length; i++)
            bw.Write(values[i]);
        bw.Write(0); // schema id string length
    }

    private static void Align4(BinaryWriter bw)
    {
        long mod = bw.BaseStream.Position % 4;
        if (mod != 0)
            for (long i = 0; i < 4 - mod; i++) bw.Write((byte)0);
    }

    private static void AssertVec3Equal(Vec3 expected, Vec3 actual, float tolerance = 1e-5f)
    {
        Assert.True(
            MathF.Abs(expected.X - actual.X) <= tolerance
            && MathF.Abs(expected.Y - actual.Y) <= tolerance
            && MathF.Abs(expected.Z - actual.Z) <= tolerance,
            $"Expected {expected}, got {actual} (tol={tolerance}).");
    }
}
