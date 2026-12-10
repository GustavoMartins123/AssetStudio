using System;
using System.Collections;
using System.IO;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal readonly record struct HdrpFrameSettings(Scene3DHdrpFrameSettings Capabilities, ulong Defaults)
{
    private const int LightLayerBit = 30, DecalBit = 12;
    internal const string PipelineType = "UnityEngine.Rendering.HighDefinition.HDRenderPipeline";

    internal static HdrpFrameSettings Read(MonoBehaviour pipeline, MonoScript script, MonoBehaviour globals, MonoScript globalScript,
        PlayerBehaviourFields fields)
    {
        var capabilities = HasLayout(pipeline, "E04B3D7EFB7B6B41B6C1FF110D89E84C")
            ? ReadBody(pipeline, ReadCapabilities)
            : FromPipelineFields(EffectPreviewAssets.Fields(fields.Read(pipeline, script), "m_RenderPipelineSettings"));
        ulong defaults = HasLayout(globals, "4AA3BCED95EE2A788E37E2BCD7D188F9")
            ? ReadBody(globals, reader =>
            {
                Skip(reader, 12); // default volume profile PPtr
                Require(reader, sizeof(ulong));
                return reader.ReadUInt64(); // camera FrameSettings.bitDatas.data1
            })
            : FrameBits(fields.Read(globals, globalScript), "m_RenderingPathDefaultCameraFrameSettings", "bitDatas");
        return new(capabilities, defaults);
    }

    internal Scene3DHdrpFrameSettings ForCamera(IDictionary? camera)
    {
        ulong defaults = Defaults;
        if (camera?["defaultFrameSettings"] is int profile && profile != 0)
            throw new NotSupportedException("This HDRP camera uses reflection probe frame settings.");
        if (camera != null && Flag(camera, "customRenderingSettings"))
        {
            ulong mask = FrameBits(camera, "renderingPathCustomFrameSettingsOverrideMask", "mask");
            ulong selected = FrameBits(camera, "m_RenderingPathCustomFrameSettings", "bitDatas");
            defaults = (defaults & ~mask) | (selected & mask);
        }
        return Capabilities with
        {
            LightLayers = Capabilities.LightLayers && (defaults & (1UL << LightLayerBit)) != 0,
            Decals = Capabilities.Decals && (defaults & (1UL << DecalBit)) != 0
        };
    }

    private static ulong FrameBits(IDictionary fields, string frame, string bits) =>
        EffectPreviewAssets.Fields(EffectPreviewAssets.Fields(fields, frame), bits)["data1"] is ulong value
            ? value : throw new InvalidDataException($"Invalid HDRP frame settings '{frame}'.");

    private static Scene3DHdrpFrameSettings FromPipelineFields(IDictionary settings)
    {
        bool decals = Flag(settings, "supportDecals");
        bool gradient = decals && Flag(settings, "supportSurfaceGradient");
        return new(Flag(settings, "supportLightLayers"), decals,
            decals ? (Flag(EffectPreviewAssets.Fields(settings, "decalSettings"), "perChannelMask") ? 4 : 3) : 0,
            gradient, gradient && Flag(settings, "decalNormalBufferHP"));
    }

    private static bool Flag(IDictionary fields, string key) => fields[key] switch
    {
        bool flag => flag,
        byte b when b <= 1 => b != 0,
        _ => throw new InvalidDataException($"Invalid HDRP field '{key}'.")
    };

    private static bool HasLayout(MonoBehaviour asset, string hash) =>
        asset.serializedType?.m_OldTypeHash is { } bytes && Convert.ToHexString(bytes) == hash;

    private static T ReadBody<T>(MonoBehaviour asset, Func<ObjectReader, T> read)
    {
        var file = asset.assetsFile;
        using var stream = file.reader.Clone();
        var reader = new ObjectReader(stream, file, file.ObjectInfoDic[asset.m_PathID]);
        _ = new MonoBehaviour(reader);
        return read(reader);
    }

    private static Scene3DHdrpFrameSettings ReadCapabilities(ObjectReader reader)
    {
        Skip(reader, 6 * sizeof(int)); // aligned flags through supportSubsurfaceScattering
        SkipScalableSetting(reader); // sssSampleBudget
        Skip(reader, 2 * sizeof(int)); // volumetrics and clouds
        bool layers = ReadFlag(reader);
        Skip(reader, 11 * sizeof(int)); // supportWater through supportedLitShaderMode
        SkipScalableSetting(reader); // planarReflectionResolution
        SkipScalableSetting(reader); // cubeReflectionResolution
        if (!ReadFlag(reader)) return new(layers, false, 0);
        Skip(reader, sizeof(int)); // supportDecalLayers
        bool gradient = ReadFlag(reader);
        bool highPrecision = ReadFlag(reader);
        Skip(reader, 13 * sizeof(int)); // through supportedRayTracingMode
        Skip(reader, 26 * sizeof(int)); // GlobalLightLoopSettings
        Skip(reader, 13 * sizeof(int)); // shadow requests, quality and atlas settings
        SkipScalableSetting(reader); // directional resolution
        SkipScalableSetting(reader); // punctual resolution
        SkipScalableSetting(reader); // area resolution
        Skip(reader, (6 + 3) * sizeof(int)); // shadow limits, decal draw distance and atlas dimensions
        return new(layers, true, ReadFlag(reader) ? 4 : 3, gradient, gradient && highPrecision);
    }

    private static bool ReadFlag(ObjectReader reader)
    {
        Require(reader, sizeof(int)); // Unity serializes each boolean with four-byte alignment
        byte flag = reader.ReadByte();
        reader.AlignStream();
        return flag <= 1 ? flag != 0 : throw new InvalidDataException("Invalid HDRP pipeline capability.");
    }

    private static void SkipScalableSetting(ObjectReader reader)
    {
        Require(reader, sizeof(int));
        Skip(reader, (long)reader.ReadInt32() * sizeof(int));
        Require(reader, sizeof(int));
        Skip(reader, reader.ReadInt32()); // ScalableSettingSchemaId.m_Id
        reader.AlignStream();
    }

    private static void Skip(ObjectReader reader, long count)
    {
        Require(reader, count);
        reader.Position += count;
    }

    private static void Require(ObjectReader reader, long count)
    {
        if (count < 0 || count > reader.byteStart + reader.byteSize - reader.Position)
            throw new InvalidDataException("Invalid HDRP settings layout.");
    }
}
