using System;
using System.Collections;
using System.IO;
using System.Text;
using Mono.Cecil;

namespace AssetStudio.Avalonia.Services.Pipelines;

internal readonly record struct HdrpSubsurfaceLevels(int Low, int Medium, int High);

internal readonly record struct HdrpSubsurfaceSelection(int Mode, int Level, int CustomSamples)
{
    private const ulong ModeMask = 1UL << 47, LevelMask = 1UL << 48, CustomMask = 1UL << 49;
    internal const ulong OverrideMask = ModeMask | LevelMask | CustomMask;

    internal static HdrpSubsurfaceSelection Read(IDictionary fields) => default(HdrpSubsurfaceSelection).Override(fields, OverrideMask);

    internal HdrpSubsurfaceSelection Override(IDictionary fields, ulong mask)
    {
        int ReadInt(string name) => fields[name] is int value
            ? value : throw new InvalidDataException($"Missing HDRP camera setting '{name}'.");
        return new((mask & ModeMask) != 0 ? ReadInt("sssQualityMode") : Mode,
            (mask & LevelMask) != 0 ? ReadInt("sssQualityLevel") : Level,
            (mask & CustomMask) != 0 ? ReadInt("sssCustomSampleBudget") : CustomSamples);
    }

    internal int Resolve(HdrpSubsurfaceLevels levels)
    {
        int samples = (Mode, Level) switch
        {
            (0, 0) => levels.Low,
            (0, 1) => levels.Medium,
            (0, 2) => levels.High,
            (1, _) => CustomSamples,
            _ => throw new InvalidDataException("Invalid HDRP subsurface quality selection.")
        };
        return samples > 0 ? samples : throw new InvalidDataException("Invalid HDRP subsurface sample budget.");
    }
}

internal readonly record struct HdrpFrameSettings(Scene3DHdrpFrameSettings Capabilities, ulong Defaults, ulong Defaults2 = 0,
    HdrpSubsurfaceLevels? SubsurfaceLevels = null, HdrpSubsurfaceSelection? SubsurfaceSelection = null)
{
    private const int LightLayerBit = 30, DecalBit = 12, DecalLayerBitInData2 = 96 - 64;
    internal static readonly HdrpSubsurfaceLevels DefaultSubsurfaceLevels = new(7, 14, 21);
    internal static readonly HdrpSubsurfaceSelection DefaultSubsurfaceSelection = new(0, 1, 14);
    internal const string PipelineType = "UnityEngine.Rendering.HighDefinition.HDRenderPipeline";
    internal const string LegacyPipelineType = "UnityEngine.Experimental.Rendering.HDPipeline.HDRenderPipeline";
    internal const string Hdrp12PipelineHash = "C79ACEF3BF6214F505489EC57E3B64CA";
    internal const string Hdrp13PipelineHash = "0ABB9CB736C08B77CA97FA55C3407CE0";
    internal const string Hdrp14PipelineHash = "E04B3D7EFB7B6B41B6C1FF110D89E84C";
    internal const string Hdrp17PipelineHash = "E98D183460D7C861AD1006792A079F16";
    internal const string Hdrp17Point3PipelineHash = "382FA3B7EA833DC0D91DA310E16AB7D5";
    internal const string Hdrp17Point5PipelineHash = "7609AB7EA20BD1779ED3683351E665A2";
    internal const string Hdrp12GlobalSettingsHash = "4688B12B380183ADDA1E70340CFE961C";
    internal const string Hdrp13GlobalSettingsHash = "101477DFC89C408ABAE6B04F0823E0ED";
    internal const string Hdrp14GlobalSettingsHash = "4AA3BCED95EE2A788E37E2BCD7D188F9";
    internal const string Hdrp17GlobalSettingsHash = "51E738DF7DAED2400FC32DD96CFD2D8E";

    internal static HdrpFrameSettings Read(MonoBehaviour pipeline, MonoScript script, MonoBehaviour globals, MonoScript globalScript,
        PlayerBehaviourFields fields)
    {
        bool hasPipelineFields = TryReadFields(pipeline, script, fields, out var pipelineFields) && pipelineFields != null;
        bool hasGlobalFields = TryReadFields(globals, globalScript, fields, out var globalFields) && globalFields != null;
        var (generation, minorGeneration) = DetectDetailedGeneration(pipeline, globals, globalFields);

        HdrpSubsurfaceLevels? levels = null;
        HdrpSubsurfaceSelection? selection = null;
        var capabilities = hasPipelineFields
            ? FromPipelineFields(EffectPreviewAssets.Fields(pipelineFields!, "m_RenderPipelineSettings"), generation, out levels)
            : HasLayout(pipeline, Hdrp14PipelineHash)
                ? ReadBody(pipeline, reader => ReadCapabilitiesHdrp14(reader, generation == 15 ? 15 : 14, out levels))
                : HasLayout(pipeline, Hdrp13PipelineHash)
                    ? ReadBody(pipeline, reader => ReadCapabilitiesHdrp13(reader, 13, out levels))
                    : HasLayout(pipeline, Hdrp12PipelineHash)
                        ? ReadBody(pipeline, reader => ReadCapabilitiesHdrp12(reader, 12, out levels))
                        : HasLayout(pipeline, Hdrp17Point5PipelineHash)
                            ? ReadBody(pipeline, reader => ReadCapabilitiesHdrp17(reader, generation >= 18 ? generation : 17, 5, out levels))
                            : HasLayout(pipeline, Hdrp17Point3PipelineHash)
                                ? ReadBody(pipeline, reader => ReadCapabilitiesHdrp17(reader, generation >= 18 ? generation : 17, 3, out levels))
                                : HasLayout(pipeline, Hdrp17PipelineHash)
                                    ? ReadBody(pipeline, reader => ReadCapabilitiesHdrp17(reader, generation >= 18 ? generation : 17, 0, out levels))
                                    : generation >= 17 && TryReadCapabilitiesHdrp17WithProbe(pipeline, generation, minorGeneration, out var probedCaps, out levels)
                                        ? probedCaps
                                        : TryReadLegacyOrExtendedCapabilities(pipeline, generation, out var decodedCaps, out levels)
                                            ? decodedCaps
                                            : FromPipelineFields(EffectPreviewAssets.Fields(fields.Read(pipeline, script), "m_RenderPipelineSettings"), generation, out levels);

        var (defaults1, defaults2) = hasGlobalFields
            ? ReadGlobalFrameBits(globalFields!, out selection)
            : HasLayout(globals, Hdrp14GlobalSettingsHash) || HasLayout(globals, Hdrp13GlobalSettingsHash) || HasLayout(globals, Hdrp12GlobalSettingsHash)
                ? ReadBody(globals, reader =>
                {
                    Skip(reader, 12); // default volume profile PPtr
                    Require(reader, sizeof(ulong));
                    ulong d1 = reader.ReadUInt64(); // camera FrameSettings.bitDatas.data1
                    ulong d2 = reader.byteStart + reader.byteSize - reader.Position >= sizeof(ulong)
                        ? reader.ReadUInt64() // camera FrameSettings.bitDatas.data2
                        : 0UL;
                    if (levels.HasValue)
                        selection = TryReadSubsurfaceSelection(reader, out var parsedSelection)
                            ? parsedSelection
                            : new HdrpSubsurfaceSelection(0, 1, levels.Value.Medium);
                    return (d1, d2);
                })
                : HasLayout(globals, Hdrp17GlobalSettingsHash)
                    ? ReadBody(globals, reader => ReadStrippedHdrp17CameraFrameBits(reader, levels.HasValue, out selection))
                    : TryReadLegacyOrExtendedFrameBits(globals, pipeline, out var decodedBits)
                        ? decodedBits
                        : ReadGlobalFrameBits(fields.Read(globals, globalScript), out selection);

        if (levels.HasValue && !selection.HasValue)
            selection = new HdrpSubsurfaceSelection(0, 1, levels.Value.Medium);

        return new(capabilities, defaults1, defaults2, levels, selection);
    }

    private static bool TryReadLegacyOrExtendedCapabilities(MonoBehaviour pipeline, int detectedGeneration,
        out Scene3DHdrpFrameSettings capabilities, out HdrpSubsurfaceLevels? levels)
    {
        capabilities = default;
        levels = null;
        byte[] body = ReadBodyBytes(pipeline);
        if (!LegacySrpStrippedDecoders.TryDecodeHdrpPipelineAsset(body, pipeline.assetsFile.version, out var decoded, out _))
        {
            return false;
        }
        capabilities = decoded.ToFrameSettings();
        if (detectedGeneration >= 18 && capabilities.HdrpGeneration == 17)
            capabilities = capabilities with { HdrpGeneration = detectedGeneration };
        else if (detectedGeneration == 15 && capabilities.HdrpGeneration == 14)
            capabilities = capabilities with { HdrpGeneration = 15 };
        if (decoded.SupportSubsurfaceScattering)
            levels = DefaultSubsurfaceLevels;
        return true;
    }

    private static bool TryReadLegacyOrExtendedFrameBits(MonoBehaviour globals, MonoBehaviour pipeline, out (ulong Data1, ulong Data2) bits)
    {
        bits = default;
        byte[] globalBody = ReadBodyBytes(globals);
        if (LegacySrpStrippedDecoders.TryDecodeHdrp17GlobalFrameSettings(globalBody, out ulong d1, out ulong d2))
        {
            bits = (d1, d2);
            return true;
        }
        byte[] pipeBody = ReadBodyBytes(pipeline);
        if (LegacySrpStrippedDecoders.TryDecodeHdrpPipelineAsset(pipeBody, pipeline.assetsFile.version, out _, out var fs) && fs.HasValue)
        {
            bits = (fs.Value.Data1, fs.Value.Data2);
            return true;
        }
        return false;
    }

    private static byte[] ReadBodyBytes(MonoBehaviour asset) => ReadBody(asset, static reader =>
    {
        int remaining = checked((int)(reader.byteStart + reader.byteSize - reader.Position));
        return remaining > 0 ? reader.ReadBytes(remaining) : Array.Empty<byte>();
    });

    internal static IDictionary? FindManagedReferenceData(IDictionary globalFields, string className)
    {
        if (!globalFields.Contains("references") || globalFields["references"] is not IDictionary refs)
            return null;
        if (!refs.Contains("RefIds") || refs["RefIds"] is not IList refIds)
            return null;
        for (int i = 0; i < refIds.Count; i++)
        {
            if (refIds[i] is not IDictionary entry) continue;
            if (!entry.Contains("type") || entry["type"] is not IDictionary typeDict) continue;
            if (Equals(typeDict["class"], className) && entry.Contains("data") && entry["data"] is IDictionary data)
                return data;
        }
        return null;
    }

    internal static bool TrySeekManagedReferenceData(ObjectReader reader, long end, string className)
    {
        // ManagedReferencesRegistry v2 entry header:
        // [int32 classLen][UTF8 className][align4][int32 nsLen]["UnityEngine.Rendering.HighDefinition"][align4][int32 asmLen][asm][align4]
        const string hdrpNs = "UnityEngine.Rendering.HighDefinition";
        long startPos = reader.Position;
        int remaining = checked((int)(end - startPos));
        if (remaining <= 0)
            return false;

        byte[] buffer = reader.ReadBytes(remaining);
        byte[] pattern = BuildManagedRefHeaderPrefix(className, hdrpNs);
        int matchIndex = buffer.AsSpan().IndexOf(pattern);
        if (matchIndex < 0)
        {
            reader.Position = startPos;
            return false;
        }

        int afterNs = matchIndex + pattern.Length;
        if (afterNs + sizeof(int) > buffer.Length)
        {
            reader.Position = startPos;
            return false;
        }

        int asmLen = BitConverter.ToInt32(buffer, afterNs);
        if (asmLen < 0)
        {
            reader.Position = startPos;
            return false;
        }

        long dataOffsetLong = (long)afterNs + sizeof(int) + Align4Long(asmLen);
        if (dataOffsetLong > buffer.Length)
        {
            reader.Position = startPos;
            return false;
        }

        int dataOffset = (int)dataOffsetLong;
        reader.Position = startPos + dataOffset;
        return true;
    }

    private static long Align4Long(long length) => (length + 3L) & ~3L;

    private static byte[] BuildManagedRefHeaderPrefix(string className, string ns)
    {
        byte[] clsBytes = Encoding.UTF8.GetBytes(className);
        byte[] nsBytes = Encoding.UTF8.GetBytes(ns);
        int clsAligned = Align4(clsBytes.Length);
        int nsAligned = Align4(nsBytes.Length);
        var buf = new byte[sizeof(int) + clsAligned + sizeof(int) + nsAligned];
        BitConverter.TryWriteBytes(buf.AsSpan(0, 4), clsBytes.Length);
        clsBytes.CopyTo(buf, 4);
        int nsOffset = 4 + clsAligned;
        BitConverter.TryWriteBytes(buf.AsSpan(nsOffset, 4), nsBytes.Length);
        nsBytes.CopyTo(buf, nsOffset + 4);
        return buf;
    }

    private static int Align4(int length) => (length + 3) & ~3;

    private static (int Major, int Minor) DetectDetailedGeneration(MonoBehaviour pipeline, MonoBehaviour globals, IDictionary? globalFields)
    {
        if (HasLayout(pipeline, Hdrp17Point5PipelineHash)) return (17, 5);
        if (HasLayout(pipeline, Hdrp17Point3PipelineHash)) return (17, 3);
        if (HasLayout(pipeline, Hdrp17PipelineHash)) return (17, 0);
        if (HasLayout(pipeline, Hdrp14PipelineHash) || HasLayout(globals, Hdrp14GlobalSettingsHash)) return (14, 0);
        if (HasLayout(pipeline, Hdrp13PipelineHash) || HasLayout(globals, Hdrp13GlobalSettingsHash)) return (13, 0);
        if (HasLayout(pipeline, Hdrp12PipelineHash) || HasLayout(globals, Hdrp12GlobalSettingsHash)) return (12, 0);

        int major = pipeline.assetsFile.version is { Length: > 0 } pv && pv[0] > 0
            ? pv[0]
            : (globals.assetsFile.version is { Length: > 0 } gv ? gv[0] : 0);
        int minor = pipeline.assetsFile.version is { Length: > 1 } pv2 && pv2[0] > 0
            ? pv2[1]
            : (globals.assetsFile.version is { Length: > 1 } gv2 ? gv2[1] : 0);

        if (major >= 7000) return (18, 0);
        if (major >= 6000)
        {
            if (minor >= 7) return (17, 7);
            if (minor >= 5) return (17, 5);
            if (minor >= 3) return (17, 3);
            if (minor >= 2) return (17, 2);
            if (minor >= 1) return (17, 1);
            return (17, 0);
        }
        if (major >= 2023) return (15, 0);
        if (major == 2022) return minor < 2 ? (13, 0) : (14, 0);
        if (major == 2021) return minor >= 3 ? (12, 1) : (12, 0);
        if (major == 2020) return minor < 2 ? (8, 0) : (10, 0);
        if (major > 0 && major < 2020) return (7, 0);
        if (HasLayout(globals, Hdrp17GlobalSettingsHash)
            || (globalFields != null && (globalFields.Contains("references") || globalFields.Contains("m_Settings"))))
        {
            return (17, 0);
        }
        return (14, 0);
    }

    internal static (ulong Data1, ulong Data2) ReadGlobalFrameBits(IDictionary globalFields, out HdrpSubsurfaceSelection? selection)
    {
        IDictionary fields;
        string key;
        if (FindManagedReferenceData(globalFields, "RenderingPathFrameSettings") is { } refData)
            (fields, key) = (refData, "m_Camera");
        else if (globalFields.Contains("m_RenderingPathDefaultCameraFrameSettings"))
            (fields, key) = (globalFields, "m_RenderingPathDefaultCameraFrameSettings");
        else if (globalFields["m_ObsoleteRenderingPath"] is IDictionary obsPath)
            (fields, key) = (obsPath, "m_Camera");
        else if (globalFields.Contains("m_ObsoleteRenderingPathDefaultCameraFrameSettings"))
            (fields, key) = (globalFields, "m_ObsoleteRenderingPathDefaultCameraFrameSettings");
        else
        {
            Logger.Warning("HDRP global camera frame settings layout was unrecognized; falling back to default frame bits.");
            selection = null;
            return (0UL, 0UL);
        }
        var camera = EffectPreviewAssets.Fields(fields, key);
        selection = camera.Contains("sssQualityMode") ? HdrpSubsurfaceSelection.Read(camera) : null;
        return FrameBitsPair(fields, key, "bitDatas");
    }

    internal static (ulong Data1, ulong Data2) ReadStrippedHdrp17CameraFrameBits(ObjectReader reader, bool readQuality,
        out HdrpSubsurfaceSelection? selection)
    {
        long end = reader.byteStart + reader.byteSize;
        if (!TrySeekManagedReferenceData(reader, end, "RenderingPathFrameSettings"))
            throw new InvalidDataException("Missing RenderingPathFrameSettings in stripped HDRP 17 global settings.");
        Skip(reader, sizeof(int)); // m_Version
        Require(reader, 2 * sizeof(ulong));
        ulong d1 = reader.ReadUInt64();
        ulong d2 = reader.ReadUInt64();
        selection = readQuality
            ? (TryReadSubsurfaceSelection(reader, out var parsed) ? parsed : DefaultSubsurfaceSelection)
            : null;
        return (d1, d2);
    }

    internal Scene3DHdrpFrameSettings ForCamera(IDictionary? camera)
    {
        ulong defaults1 = Defaults;
        ulong defaults2 = Defaults2;
        var quality = SubsurfaceSelection;
        if (camera?["defaultFrameSettings"] is int profile && profile != 0)
            throw new NotSupportedException("This HDRP camera uses reflection probe frame settings.");
        if (camera != null && camera.Contains("customRenderingSettings") && Flag(camera, "customRenderingSettings"))
        {
            var (mask1, mask2) = FrameBitsPair(camera, "renderingPathCustomFrameSettingsOverrideMask", "mask");
            var (selected1, selected2) = FrameBitsPair(camera, "m_RenderingPathCustomFrameSettings", "bitDatas");
            defaults1 = (defaults1 & ~mask1) | (selected1 & mask1);
            defaults2 = (defaults2 & ~mask2) | (selected2 & mask2);
            if (quality.HasValue && (mask1 & HdrpSubsurfaceSelection.OverrideMask) != 0)
                quality = quality.Value.Override(EffectPreviewAssets.Fields(camera, "m_RenderingPathCustomFrameSettings"), mask1);
        }
        bool decals = Capabilities.Decals && (defaults1 & (1UL << DecalBit)) != 0;
        return Capabilities with
        {
            SubsurfaceSampleBudget = SubsurfaceLevels is { } levels && (defaults1 & (1UL << 46)) != 0
                ? (quality ?? throw new InvalidDataException("Missing HDRP camera subsurface settings.")).Resolve(levels)
                : 0,
            LightLayers = Capabilities.LightLayers && (defaults1 & (1UL << LightLayerBit)) != 0,
            Decals = decals,
            DecalLayers = decals && Capabilities.DecalLayers && (defaults2 & (1UL << DecalLayerBitInData2)) != 0
        };
    }

    internal static HdrpSubsurfaceLevels? ReadSubsurfaceLevels(IDictionary pipeline)
    {
        if (!pipeline.Contains("supportSubsurfaceScattering") || !Flag(pipeline, "supportSubsurfaceScattering"))
            return null;
        var setting = EffectPreviewAssets.Fields(pipeline, "sssSampleBudget");
        if (setting["m_Values"] is not IList { Count: 3 } levels ||
            levels[0] is not int low || levels[1] is not int medium || levels[2] is not int high)
            throw new InvalidDataException("Invalid HDRP subsurface quality levels.");
        return new(low, medium, high);
    }

    internal static HdrpSubsurfaceLevels? ReadSubsurfaceLevels(ObjectReader reader, bool hasAttenuation)
    {
        Skip(reader, 5 * sizeof(int)); // supportShadowMask through supportSSGI
        bool enabled = ReadFlag(reader);
        if (hasAttenuation)
            Skip(reader, sizeof(int));
        if (!enabled)
        {
            SkipScalableSetting(reader);
            return null;
        }
        Require(reader, 5 * sizeof(int));
        if (reader.ReadInt32() != 3)
            throw new InvalidDataException("Invalid HDRP subsurface quality levels.");
        var levels = new HdrpSubsurfaceLevels(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
        Skip(reader, reader.ReadInt32()); // ScalableSettingSchemaId.m_Id
        reader.AlignStream();
        return levels;
    }

    internal static HdrpSubsurfaceSelection ReadSubsurfaceSelection(ObjectReader reader)
    {
        Skip(reader, 6 * sizeof(int)); // LOD bias and maximum LOD level
        Require(reader, 3 * sizeof(int));
        return new(reader.ReadInt32(), reader.ReadInt32(), reader.ReadInt32());
    }

    internal static bool TryReadSubsurfaceSelection(ObjectReader reader, out HdrpSubsurfaceSelection selection)
    {
        selection = default;
        long saved = reader.Position;
        if (reader.byteStart + reader.byteSize - saved < 9 * sizeof(int))
            return false;
        Skip(reader, 6 * sizeof(int));
        int mode = reader.ReadInt32();
        int level = reader.ReadInt32();
        int custom = reader.ReadInt32();
        if (mode is not (0 or 1) || level is < 0 or > 2 || (mode == 1 && custom <= 0))
        {
            reader.Position = saved;
            return false;
        }
        selection = new(mode, level, custom);
        return true;
    }

    private static bool TryReadFields(MonoBehaviour behaviour, MonoScript script, PlayerBehaviourFields fields, out IDictionary? result)
    {
        try
        {
            result = fields.Read(behaviour, script);
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or AssemblyResolutionException)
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

    private static Scene3DHdrpFrameSettings FromPipelineFields(IDictionary settings, int generation, out HdrpSubsurfaceLevels? levels)
    {
        bool sssEnabled = settings.Contains("supportSubsurfaceScattering") && Flag(settings, "supportSubsurfaceScattering");
        if (sssEnabled)
        {
            levels = settings.Contains("sssSampleBudget")
                ? ReadSubsurfaceLevels(settings)
                : DefaultSubsurfaceLevels;
        }
        else
        {
            levels = null;
        }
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

        int supportedLitShaderMode = 2;
        SettingProvenance provenance = SettingProvenance.Inferred;
        if (settings.Contains("supportedLitShaderMode") && settings["supportedLitShaderMode"] is int lsm && lsm is >= 0 and <= 2)
        {
            supportedLitShaderMode = lsm;
            provenance = SettingProvenance.SerializedProven;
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
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3,
            generation,
            SupportedLitShaderMode: supportedLitShaderMode,
            Provenance: provenance);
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

    private static Scene3DHdrpFrameSettings ReadCapabilitiesHdrp14(ObjectReader reader, int generation, out HdrpSubsurfaceLevels? levels)
    {
        levels = ReadSubsurfaceLevels(reader, hasAttenuation: false);
        Skip(reader, 2 * sizeof(int)); // volumetrics and clouds
        bool layers = ReadFlag(reader);
        Skip(reader, 10 * sizeof(int)); // supportWater through supportCustomPass
        int rawLitShaderMode = reader.ReadInt32();
        bool hasLitShaderMode = rawLitShaderMode is >= 0 and <= 2;
        SkipScalableSetting(reader); // planarReflectionResolution
        SkipScalableSetting(reader); // cubeReflectionResolution
        bool decals = ReadFlag(reader);
        if (reader.Position >= reader.byteStart + reader.byteSize)
            return new(layers, decals, 0, HdrpGeneration: generation,
                SupportedLitShaderMode: hasLitShaderMode ? rawLitShaderMode : 2,
                Provenance: hasLitShaderMode ? SettingProvenance.SerializedProven : SettingProvenance.Inferred);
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
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3,
            generation,
            SupportedLitShaderMode: hasLitShaderMode ? rawLitShaderMode : 2,
            Provenance: hasLitShaderMode ? SettingProvenance.SerializedProven : SettingProvenance.Inferred);
    }

    private static Scene3DHdrpFrameSettings ReadCapabilitiesHdrp12(ObjectReader reader, int generation, out HdrpSubsurfaceLevels? levels) =>
        ReadCapabilitiesHdrp12Or13(reader, generation, out levels, shadowInitIntsBeforeDirectional: 11);

    private static Scene3DHdrpFrameSettings ReadCapabilitiesHdrp13(ObjectReader reader, int generation, out HdrpSubsurfaceLevels? levels) =>
        ReadCapabilitiesHdrp12Or13(reader, generation, out levels, shadowInitIntsBeforeDirectional: 13);

    private static Scene3DHdrpFrameSettings ReadCapabilitiesHdrp12Or13(
        ObjectReader reader,
        int generation,
        out HdrpSubsurfaceLevels? levels,
        int shadowInitIntsBeforeDirectional)
    {
        levels = ReadSubsurfaceLevels(reader, hasAttenuation: false);
        Skip(reader, 2 * sizeof(int)); // volumetrics and clouds
        bool layers = ReadFlag(reader);
        Skip(reader, 7 * sizeof(int)); // supportDistortion through supportCustomPass (no water in HDRP 12/13)
        int rawLitShaderMode = reader.ReadInt32();
        bool hasLitShaderMode = rawLitShaderMode is >= 0 and <= 2;
        SkipScalableSetting(reader); // planarReflectionResolution (no cubeReflectionResolution in HDRP 12/13)
        bool decals = ReadFlag(reader);
        if (reader.Position >= reader.byteStart + reader.byteSize)
            return new(layers, decals, 0, HdrpGeneration: generation,
                SupportedLitShaderMode: hasLitShaderMode ? rawLitShaderMode : 2,
                Provenance: hasLitShaderMode ? SettingProvenance.SerializedProven : SettingProvenance.Inferred);
        bool rawDecalLayers = ReadFlag(reader);
        bool rawGradient = ReadFlag(reader);
        bool rawHighPrecision = ReadFlag(reader);
        Skip(reader, 10 * sizeof(int)); // msaaSampleCount through supportedRayTracingMode
        Skip(reader, 21 * sizeof(int)); // GlobalLightLoopSettings (HDRP 12/13)
        Skip(reader, shadowInitIntsBeforeDirectional * sizeof(int)); // hdShadowInitParams before shadowResolutionDirectional
        var dirRes = ReadScalableIntSetting(reader);
        var punctualRes = ReadScalableIntSetting(reader);
        SkipScalableSetting(reader); // area resolution
        Skip(reader, 6 * sizeof(int)); // shadow limits
        Require(reader, 3 * sizeof(int));
        int rawDrawDistance = reader.ReadInt32();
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
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3,
            generation,
            SupportedLitShaderMode: hasLitShaderMode ? rawLitShaderMode : 2,
            Provenance: hasLitShaderMode ? SettingProvenance.SerializedProven : SettingProvenance.Inferred);
    }

    private static Scene3DHdrpFrameSettings ReadCapabilitiesHdrp17(
        ObjectReader reader,
        int generation,
        int minorGeneration,
        out HdrpSubsurfaceLevels? levels)
    {
        long startPos = reader.Position;
        (int Minor, int ShadowLimitInts)[] candidates = (generation >= 18 || minorGeneration >= 5)
            ? [(5, 7), (5, 6), (3, 6), (0, 6)]
            : minorGeneration >= 3
                ? [(3, 6), (5, 7), (0, 6)]
                : [(0, 6), (3, 6), (5, 7)];

        for (int i = 0; i < candidates.Length; i++)
        {
            reader.Position = startPos;
            if (TryReadCapabilitiesHdrp17Variant(reader, generation, candidates[i].Minor, candidates[i].ShadowLimitInts, out var caps, out levels))
            {
                return caps;
            }
        }

        reader.Position = startPos;
        return ReadCapabilitiesHdrp17Variant(reader, generation, minorGeneration, minorGeneration >= 5 ? 7 : 6, out levels);
    }

    private static bool TryReadCapabilitiesHdrp17WithProbe(
        MonoBehaviour pipeline,
        int generation,
        int minorGeneration,
        out Scene3DHdrpFrameSettings capabilities,
        out HdrpSubsurfaceLevels? levels)
    {
        try
        {
            var result = ReadBody(pipeline, reader =>
            {
                long startPos = reader.Position;
                (int Minor, int ShadowLimitInts)[] candidates = (generation >= 18 || minorGeneration >= 5)
                    ? [(5, 7), (5, 6), (3, 6), (0, 6)]
                    : minorGeneration >= 3
                        ? [(3, 6), (5, 7), (0, 6)]
                        : [(0, 6), (3, 6), (5, 7)];

                for (int i = 0; i < candidates.Length; i++)
                {
                    reader.Position = startPos;
                    if (TryReadCapabilitiesHdrp17Variant(reader, generation, candidates[i].Minor, candidates[i].ShadowLimitInts, out var caps, out var parsedLevels))
                    {
                        return (Ok: true, Caps: caps, Levels: parsedLevels);
                    }
                }
                return (Ok: false, Caps: default(Scene3DHdrpFrameSettings), Levels: (HdrpSubsurfaceLevels?)null);
            });
            capabilities = result.Caps;
            levels = result.Levels;
            return result.Ok;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
        {
            capabilities = default;
            levels = null;
            return false;
        }
    }

    private static bool TryReadCapabilitiesHdrp17Variant(
        ObjectReader reader,
        int generation,
        int minorGeneration,
        int shadowLimitInts,
        out Scene3DHdrpFrameSettings capabilities,
        out HdrpSubsurfaceLevels? levels)
    {
        capabilities = default;
        levels = null;
        try
        {
            capabilities = ReadCapabilitiesHdrp17Variant(reader, generation, minorGeneration, shadowLimitInts, out levels);
            return true;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or OverflowException)
        {
            levels = null;
            return false;
        }
    }

    private static Scene3DHdrpFrameSettings ReadCapabilitiesHdrp17Variant(
        ObjectReader reader,
        int generation,
        int minorGeneration,
        int shadowLimitInts,
        out HdrpSubsurfaceLevels? levels)
    {
        // HDRP 17+ serializes migration fields (m_Version, 3x ObsoleteFrameSettings, 2x PPtrs, 3x FrameSettings,
        // 4x string lists, 2 ints, diffusion profile PPtr list) before m_RenderPipelineSettings.
        Skip(reader, sizeof(int)); // m_Version
        Skip(reader, 3 * 172); // 3x ObsoleteFrameSettings
        Skip(reader, 2 * 12); // m_ObsoleteDefaultVolumeProfile, m_ObsoleteDefaultLookDevProfile
        Skip(reader, 3 * 64); // 3x FrameSettings (bitDatas 16B + 12 * 4B = 64B each in HDRP 17)
        for (int i = 0; i < 4; i++)
            SkipStringList(reader); // 4x m_Obsolete*CustomPostProcesses
        Skip(reader, 2 * sizeof(int)); // m_ObsoleteShaderVariantLogLevel, m_ObsoleteLensAttenuation
        SkipPPtrList(reader); // m_ObsoleteDiffusionProfileSettingsList
        if (minorGeneration >= 3)
            Skip(reader, sizeof(int)); // m_ShouldUseConservativeEnclosingSphere (6000.3+)
        if (minorGeneration >= 5)
            Skip(reader, sizeof(int)); // m_NumIterationsEnclosingSphere (6000.5+)

        levels = ReadSubsurfaceLevels(reader, hasAttenuation: minorGeneration >= 3);
        SkipScalableSetting(reader); // sssDownsampleSteps
        Skip(reader, 2 * sizeof(int)); // volumetrics and clouds
        bool layers = ReadFlag(reader);
        Skip(reader, sizeof(int)); // renderingLayerMaskBuffer
        int waterToLitInts = minorGeneration >= 5 ? 22 : minorGeneration >= 3 ? 21 : 18;
        Skip(reader, waterToLitInts * sizeof(int)); // water/caustics..customPass
        int rawLitShaderMode = reader.ReadInt32();
        bool hasLitShaderMode = rawLitShaderMode is >= 0 and <= 2;
        if (!hasLitShaderMode)
            throw new InvalidDataException("Invalid HDRP supportedLitShaderMode.");
        SkipScalableSetting(reader); // planarReflectionResolution
        SkipScalableSetting(reader); // cubeReflectionResolution
        bool decals = ReadFlag(reader);
        if (reader.Position >= reader.byteStart + reader.byteSize)
            return new(layers, decals, 0, HdrpGeneration: generation,
                SupportedLitShaderMode: rawLitShaderMode,
                Provenance: SettingProvenance.SerializedProven);
        bool rawDecalLayers = ReadFlag(reader);
        bool rawGradient = ReadFlag(reader);
        bool rawHighPrecision = ReadFlag(reader);
        Skip(reader, 21 * sizeof(int)); // supportHighQualityLineRendering through supportedRayTracingMode
        Skip(reader, 26 * sizeof(int)); // GlobalLightLoopSettings (HDRP 17)
        Skip(reader, 14 * sizeof(int)); // hdShadowInitParams before shadowResolutionDirectional
        var dirRes = ReadScalableIntSetting(reader);
        var punctualRes = ReadScalableIntSetting(reader);
        SkipScalableSetting(reader); // area resolution
        Skip(reader, shadowLimitInts * sizeof(int)); // shadow limits (+ supportContactShadows on 6000.5+)
        Require(reader, 3 * sizeof(int));
        int rawDrawDistance = reader.ReadInt32();
        if (rawDrawDistance < 0)
            throw new InvalidDataException("Invalid HDRP decal draw distance.");
        float decalDrawDistance = rawDrawDistance > 0 ? rawDrawDistance : 1000f;
        int atlasWidth = reader.ReadInt32();
        int atlasHeight = reader.ReadInt32();
        if (atlasWidth <= 0 || atlasHeight <= 0)
            throw new InvalidDataException("Invalid HDRP decal atlas dimensions.");
        SkipScalableSetting(reader); // decalSettings.transparentTextureResolution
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
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3,
            generation,
            SupportedLitShaderMode: rawLitShaderMode,
            Provenance: SettingProvenance.SerializedProven);
    }

    private static void SkipStringList(ObjectReader reader)
    {
        Require(reader, sizeof(int));
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("Invalid HDRP string list count.");
        for (int i = 0; i < count; i++)
        {
            Require(reader, sizeof(int));
            int len = reader.ReadInt32();
            Skip(reader, len);
            reader.AlignStream();
        }
    }

    private static void SkipPPtrList(ObjectReader reader)
    {
        Require(reader, sizeof(int));
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("Invalid HDRP PPtr list count.");
        Skip(reader, (long)count * 12);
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
