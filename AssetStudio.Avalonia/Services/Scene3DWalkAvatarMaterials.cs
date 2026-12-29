#nullable enable
using System;
using System.IO;
using SkiaSharp;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct Scene3DWalkAvatarLocalLight(
    Vec3 PositionLH,
    float Range,
    Vec3 Color,
    LightType Kind = LightType.Point,
    Vec3 DirectionToLightLH = default,
    float CosOuter = -1f,
    float InvCosRange = 0f);

internal sealed record Scene3DWalkAvatarMaterialData(
    Vec4 BaseColorFactor,
    float MetallicFactor,
    float RoughnessFactor,
    WalkCharacterMaterialRegion Region,
    int AlphaMode,
    float AlphaCutoff,
    bool DoubleSided,
    ShaderPreviewTexture? BaseColorMap,
    ShaderPreviewTexture? MetallicRoughnessMap,
    ShaderPreviewTexture? NormalMap);

internal sealed record Scene3DWalkAvatarGpuBatch(
    int MaterialIndex,
    uint[] Indices,
    Vec3 LocalCentroid = default);

internal sealed record Scene3DWalkContactShadowPayload(
    System.Numerics.Matrix4x4 WorldUnity,
    Vec3 WorldCenterUnity,
    Vec3 WorldBoundsExtentUnity,
    float ViewDepth,
    float Opacity,
    System.Numerics.Vector2 LeftFootLocalXZ,
    System.Numerics.Vector2 RightFootLocalXZ,
    float LeftFootStrength,
    float RightFootStrength);

internal sealed record Scene3DWalkAvatarGpuPayload(
    int GeometryVersion,
    WalkAvatarVertex[] Vertices,
    Scene3DWalkAvatarGpuBatch[] Batches,
    Scene3DWalkAvatarMaterialData[] Materials,
    System.Numerics.Matrix4x4 WorldUnity,
    Vec3 WorldCenterUnity,
    Vec3 WorldBoundsExtentUnity,
    float ViewDepth,
    System.Numerics.Matrix4x4[]? SkinMatrices,
    WalkCharacterShadingMode ShadingMode = WalkCharacterShadingMode.Toon,
    float OutlineWidthMeters = 0f,
    int SkinPoseHash = 0,
    Scene3DWalkContactShadowPayload? ContactShadow = null,
    bool HasExplicitLighting = false,
    Vec3 LightDirUnity = default,
    Vec3 LightColor = default,
    Vec3 AmbientSky = default,
    Vec3 AmbientGround = default,
    Scene3DWalkAvatarLocalLight[]? LocalLights = null,
    int LocalLightCount = 0,
    Vec3 AmbientEquator = default,
    bool HasAmbientEquator = false,
    int MorphStateHash = 0);

internal static class Scene3DWalkAvatarMaterials
{
    internal static Scene3DWalkAvatarMaterialData[] Prepare(
        WalkCharacterMaterial[] materials,
        byte[][] images)
    {
        ArgumentNullException.ThrowIfNull(materials);
        ArgumentNullException.ThrowIfNull(images);

        var decoded = new ShaderPreviewTexture?[images.Length];
        var result = new Scene3DWalkAvatarMaterialData[materials.Length];
        for (int i = 0; i < materials.Length; i++)
        {
            ref readonly var material = ref materials[i];
            float metallic = material.MetallicFactor;
            float roughness = material.RoughnessFactor;
            if (!(metallic >= 0f && metallic <= 1f && roughness >= 0f && roughness <= 1f))
                throw new InvalidDataException($"Invalid metallic or roughness factor on Walk material '{material.Name}'.");

            var baseMap = GetImage(material.BaseColorImageIndex);
            var mrMap = GetImage(material.MetallicRoughnessImageIndex);
            var normalMap = GetImage(material.NormalImageIndex);

            result[i] = new Scene3DWalkAvatarMaterialData(
                BaseColorFactor: material.BaseColorFactor,
                MetallicFactor: metallic,
                RoughnessFactor: roughness,
                Region: material.Region,
                AlphaMode: material.AlphaMode,
                AlphaCutoff: material.AlphaCutoff,
                DoubleSided: material.DoubleSided,
                BaseColorMap: baseMap == null ? null : baseMap with { Srgb = true },
                MetallicRoughnessMap: mrMap == null ? null : mrMap with { Srgb = false },
                NormalMap: normalMap == null ? null : normalMap with { Srgb = false });
        }
        return result;

        ShaderPreviewTexture? GetImage(int index)
        {
            if (index == -1) return null;
            if ((uint)index >= (uint)images.Length || images[index] is not { Length: > 0 } bytes)
                throw new InvalidDataException($"Walk material references missing image {index}.");
            return decoded[index] ??= Decode(index, bytes);
        }
    }

    private static ShaderPreviewTexture Decode(int index, byte[] bytes)
    {
        using var stream = new ReadOnlyMemoryStream(bytes);
        using var codec = SKCodec.Create(stream)
            ?? throw new InvalidDataException($"Walk image {index} could not be decoded.");
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        byte[] pixels = new byte[checked(info.Width * info.Height * 4)];
        var status = codec.GetPixels(info, pixels);
        if (status != SKCodecResult.Success)
            throw new InvalidDataException($"Walk image {index} could not be decoded ({status}).");
        return new ShaderPreviewTexture(info.Width, info.Height, 1, PreviewTextureFormat.Rgba8Unorm, 4,
            false, pixels, Filter: 2, Wrap: 0, Anisotropy: 8, MipBias: 0f);
    }
}
