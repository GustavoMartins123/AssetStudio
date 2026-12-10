using System;
using System.Collections;
using System.IO;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal readonly record struct HdrpFrameSettings(Scene3DHdrpFrameSettings Capabilities, ulong Defaults, ulong Defaults2 = 0)
{
    private const int LightLayerBit = 30, DecalBit = 12, DecalLayerBitInData2 = 96 - 64;
    internal const string PipelineType = "UnityEngine.Rendering.HighDefinition.HDRenderPipeline";

    internal static HdrpFrameSettings Read(MonoBehaviour pipeline, MonoScript script, MonoBehaviour globals, MonoScript globalScript,
        PlayerBehaviourFields fields)
    {
        var capabilities = TryReadFields(pipeline, script, fields, out var pipelineFields) && pipelineFields != null
            ? FromPipelineFields(EffectPreviewAssets.Fields(pipelineFields, "m_RenderPipelineSettings"))
            : HasLayout(pipeline, "E04B3D7EFB7B6B41B6C1FF110D89E84C")
                ? ReadBody(pipeline, ReadCapabilities)
                : FromPipelineFields(EffectPreviewAssets.Fields(fields.Read(pipeline, script), "m_RenderPipelineSettings"));

        var (defaults1, defaults2) = TryReadFields(globals, globalScript, fields, out var globalFields) && globalFields != null
            ? FrameBitsPair(globalFields, "m_RenderingPathDefaultCameraFrameSettings", "bitDatas")
            : HasLayout(globals, "4AA3BCED95EE2A788E37E2BCD7D188F9")
                ? ReadBody(globals, static reader =>
                {
                    Skip(reader, 12); // default volume profile PPtr
                    Require(reader, sizeof(ulong));
                    ulong d1 = reader.ReadUInt64(); // camera FrameSettings.bitDatas.data1
                    ulong d2 = reader.byteStart + reader.byteSize - reader.Position >= sizeof(ulong)
                        ? reader.ReadUInt64() // camera FrameSettings.bitDatas.data2
                        : 0UL;
                    return (d1, d2);
                })
                : FrameBitsPair(fields.Read(globals, globalScript), "m_RenderingPathDefaultCameraFrameSettings", "bitDatas");

        return new(capabilities, defaults1, defaults2);
    }

    internal Scene3DHdrpFrameSettings ForCamera(IDictionary? camera)
    {
        ulong defaults1 = Defaults;
        ulong defaults2 = Defaults2;
        if (camera?["defaultFrameSettings"] is int profile && profile != 0)
            throw new NotSupportedException("This HDRP camera uses reflection probe frame settings.");
        if (camera != null && Flag(camera, "customRenderingSettings"))
        {
            var (mask1, mask2) = FrameBitsPair(camera, "renderingPathCustomFrameSettingsOverrideMask", "mask");
            var (selected1, selected2) = FrameBitsPair(camera, "m_RenderingPathCustomFrameSettings", "bitDatas");
            defaults1 = (defaults1 & ~mask1) | (selected1 & mask1);
            defaults2 = (defaults2 & ~mask2) | (selected2 & mask2);
        }
        bool decals = Capabilities.Decals && (defaults1 & (1UL << DecalBit)) != 0;
        return Capabilities with
        {
            LightLayers = Capabilities.LightLayers && (defaults1 & (1UL << LightLayerBit)) != 0,
            Decals = decals,
            DecalLayers = decals && Capabilities.DecalLayers && (defaults2 & (1UL << DecalLayerBitInData2)) != 0
        };
    }

    private static bool TryReadFields(MonoBehaviour behaviour, MonoScript script, PlayerBehaviourFields fields, out IDictionary? result)
    {
        try
        {
            result = fields.Read(behaviour, script);
            return true;
        }
        catch (InvalidDataException)
        {
            result = null;
            return false;
        }
    }

    private static (ulong Data1, ulong Data2) FrameBitsPair(IDictionary fields, string frame, string bits)
    {
        var dict = EffectPreviewAssets.Fields(EffectPreviewAssets.Fields(fields, frame), bits);
        if (dict["data1"] is not ulong d1)
            throw new InvalidDataException($"Invalid HDRP frame settings '{frame}'.");
        ulong d2 = dict.Contains("data2") && dict["data2"] is ulong v2 ? v2 : 0UL;
        return (d1, d2);
    }

    private static Scene3DHdrpFrameSettings FromPipelineFields(IDictionary settings)
    {
        bool decals = Flag(settings, "supportDecals");
        bool decalLayers = decals && settings.Contains("supportDecalLayers") && Flag(settings, "supportDecalLayers");
        bool gradient = decals && Flag(settings, "supportSurfaceGradient");
        bool highPrecision = gradient && Flag(settings, "decalNormalBufferHP");
        int decalBufferCount = 0;
        float decalDrawDistance = 1000f;
        if (settings.Contains("decalSettings") && settings["decalSettings"] is IDictionary decalSettings)
        {
            if (decals)
                decalBufferCount = Flag(decalSettings, "perChannelMask") ? 4 : 3;
            if (decalSettings.Contains("drawDistance"))
            {
                float d = decalSettings["drawDistance"] switch
                {
                    int i => i,
                    float f => f,
                    _ => 1000f
                };
                if (float.IsFinite(d) && d > 0f)
                    decalDrawDistance = d;
            }
        }
        else if (decals)
        {
            decalBufferCount = Flag(EffectPreviewAssets.Fields(settings, "decalSettings"), "perChannelMask") ? 4 : 3;
        }

        var dirRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        var punctualRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        if (settings.Contains("hdShadowInitParams") && settings["hdShadowInitParams"] is IDictionary shadowInit)
        {
            dirRes = ReadScalableIntSettingFromFields(shadowInit, "shadowResolutionDirectional", dirRes);
            punctualRes = ReadScalableIntSettingFromFields(shadowInit, "shadowResolutionPunctual", punctualRes);
        }

        return new(
            Flag(settings, "supportLightLayers"),
            decals,
            decalBufferCount,
            gradient,
            highPrecision,
            decalLayers,
            decalDrawDistance,
            dirRes.R0, dirRes.R1, dirRes.R2, dirRes.R3,
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3);
    }

    private static (int R0, int R1, int R2, int R3) ReadScalableIntSettingFromFields(
        IDictionary shadowInit,
        string key,
        (int R0, int R1, int R2, int R3) fallback)
    {
        if (!shadowInit.Contains(key) || shadowInit[key] is not IDictionary scalable)
            return fallback;
        if (!scalable.Contains("m_Values") || scalable["m_Values"] is not IList values)
            return fallback;
        int r0 = fallback.R0, r1 = fallback.R1, r2 = fallback.R2, r3 = fallback.R3;
        for (int i = 0; i < values.Count && i < 4; i++)
        {
            if (values[i] is not int v || v <= 0) continue;
            switch (i)
            {
                case 0: r0 = v; break;
                case 1: r1 = v; break;
                case 2: r2 = v; break;
                case 3: r3 = v; break;
            }
        }
        return (r0, r1, r2, r3);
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
        bool decals = ReadFlag(reader);
        if (reader.Position >= reader.byteStart + reader.byteSize)
            return new(layers, decals, 0);
        bool rawDecalLayers = ReadFlag(reader);
        bool rawGradient = ReadFlag(reader);
        bool rawHighPrecision = ReadFlag(reader);
        Skip(reader, 13 * sizeof(int)); // through supportedRayTracingMode
        Skip(reader, 26 * sizeof(int)); // GlobalLightLoopSettings
        Skip(reader, 13 * sizeof(int)); // shadow requests, quality and atlas settings
        var dirRes = ReadScalableIntSetting(reader); // directional resolution
        var punctualRes = ReadScalableIntSetting(reader); // punctual resolution
        SkipScalableSetting(reader); // area resolution
        Skip(reader, 6 * sizeof(int)); // shadow limits
        Require(reader, 3 * sizeof(int));
        int rawDrawDistance = reader.ReadInt32(); // decalSettings.drawDistance
        float decalDrawDistance = rawDrawDistance > 0 ? rawDrawDistance : 1000f;
        Skip(reader, 2 * sizeof(int)); // decalSettings.atlasWidth, atlasHeight
        bool perChannelMask = ReadFlag(reader);
        bool gradient = decals && rawGradient;
        bool highPrecision = gradient && rawHighPrecision;
        bool decalLayers = decals && rawDecalLayers;
        return new(
            layers,
            decals,
            decals ? (perChannelMask ? 4 : 3) : 0,
            gradient,
            highPrecision,
            decalLayers,
            decalDrawDistance,
            dirRes.R0, dirRes.R1, dirRes.R2, dirRes.R3,
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3);
    }

    private static (int R0, int R1, int R2, int R3) ReadScalableIntSetting(ObjectReader reader)
    {
        Require(reader, sizeof(int));
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("Invalid HDRP scalable setting count.");
        Require(reader, (long)count * sizeof(int));
        int r0 = 256, r1 = 512, r2 = 1024, r3 = 2048;
        for (int i = 0; i < count; i++)
        {
            int val = reader.ReadInt32();
            if (val <= 0) continue;
            switch (i)
            {
                case 0: r0 = val; break;
                case 1: r1 = val; break;
                case 2: r2 = val; break;
                case 3: r3 = val; break;
            }
        }
        Require(reader, sizeof(int));
        Skip(reader, reader.ReadInt32()); // ScalableSettingSchemaId.m_Id
        reader.AlignStream();
        return (r0, r1, r2, r3);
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
