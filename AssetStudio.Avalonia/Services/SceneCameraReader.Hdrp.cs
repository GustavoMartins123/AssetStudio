#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Pipelines;
using Matrix = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct ResolvedHdrpMaterialMetadata(
    string Name,
    string SourceFileName,
    string? OriginalPath,
    long PathId);

internal sealed partial class SceneCameraReader
{
    private const string HdrpNamespace = "UnityEngine.Rendering.HighDefinition";

    private const string HdrpGlobalSettingsHash = "4AA3BCED95EE2A788E37E2BCD7D188F9";
    private const string VolumeHash = "1362033CD491D66AD3CC206AF29CC0DE";
    private const string VolumeProfileHash = "415316B9BBC4E339C901A46503E2790B";
    private const string HdrpCameraDataHash = "689650811D52E92A175FC5017CD3780D";
    private const string HdrpReflectionDataHash = "4B06BEB017A114E2C104F5C6EFC307CD";
    private const string VisualEnvironmentHash = "5C17C888EBEA145BA89EB39B3D43B5DB";
    private const string HdriSkyHash = "30CB5DC664965CA07732D087562B6B27";
    private const string PhysicallyBasedSkyHash = "B0B03B9A5C665BC8F6F5C22D8DE26632";
    private const string GradientSkyHash = "DB6118E60E373F9C361A4EAC322C563C";
    private const string IndirectLightingHash = "569B008D5E16AC2B150193FB0F8BDBDC";
    private const string ExposureHash = "0363343DDEBC3A5B7B76284D9E6A39EA";
    private const string TonemappingHash = "576439E4EC96257377C83E3FB18A7D38";
    private const string ColorAdjustmentsHash = "84331C03802A1740266F8FFF107F8429";
    private const string ShadowSettingsHash = "A5B008DCF3E82B568C0B84066AEF8FC9";
    private const string DecalProjectorHash = "F54EDFE04581A382A1C52F26B9FB69E1";

    private readonly Dictionary<Transform, Quat> worldRotations = new();

    private readonly record struct ParsedDecalProjectorData(
        PPtr<Material> Material,
        float DrawDistance,
        float FadeScale,
        float StartAngleFade,
        float EndAngleFade,
        Vec2 UVScale,
        Vec2 UVBias,
        bool AffectsTransparency,
        uint DecalLayerMask,
        int ScaleMode,
        Vec3 Offset,
        Vec3 Size,
        float FadeFactor);

    private readonly record struct ParsedHdrpReflectionData(
        int Type,
        int Mode,
        float Multiplier,
        float Weight,
        uint LightLayerMask,
        bool IsSphere,
        Vec3 BoxSizeLocal,
        Vec3 BoxBlendPosLocal,
        Vec3 BoxBlendNegLocal,
        float SphereRadiusLocal,
        float SphereBlendLocal,
        bool UseInfluenceAsProxy,
        int ProxyShape,
        PPtr<Texture> BakedTexture,
        PPtr<Texture> CustomTexture);

    private SceneCameraData ReadHdrpScene(SerializedFile[] files, List<CameraSource> sources,
        Scene3DCameraInfo[] cameras, List<Scene3DLightInfo> lights, List<Scene3DReflectionProbeInfo>? reflectionProbes,
        SerializedFile player, MonoBehaviour pipeline, MonoScript pipelineScript)
    {
        var globalRef = PlayerRenderPipelineSettings.ReadGlobalSettings(player, typeTrees, HdrpFrameSettings.PipelineType);
        if (globalRef == null || globalRef.IsNull)
            throw new InvalidDataException("The player's HDRP global settings are unavailable.");
        var globals = Resolve(player, globalRef);
        var script = Script(globals);
        if (script is not { m_ClassName: "HDRenderPipelineGlobalSettings", m_Namespace: HdrpNamespace })
            throw new InvalidDataException("The player's HDRP global settings reference has the wrong type.");
        var defaults = HdrpFrameSettings.Read(pipeline, pipelineScript, globals, script, behaviourFields);
        Scene3DHdrpFrameSettings? active = null;
        uint? mainCameraVolumeMask = null;
        uint? firstActiveCameraVolumeMask = null;
        for (int i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var (cameraFields, cameraData) = ReadHdrpCameraData(source.Owner, source.Transform);
            if (cameraData.HasValue)
            {
                cameras[i] = source.Info with { Hdrp = cameraData.Value };
                if (source.Info.IsActive)
                {
                    firstActiveCameraVolumeMask ??= cameraData.Value.VolumeLayerMask;
                    if (source.Info.IsMain)
                        mainCameraVolumeMask ??= cameraData.Value.VolumeLayerMask;
                }
            }

            if (!source.Info.IsActive) continue;
            var settings = defaults.ForCamera(cameraFields);
            if (active.HasValue && active != settings)
                throw new NotSupportedException("The active HDRP cameras require different material variants in the same scene.");
            active = settings;
        }
        var frame = active ?? defaults.ForCamera(null);
        var vectors = new Dictionary<string, Vec4>(StringComparer.Ordinal)
        {
            ["_EnableLightLayers"] = new(frame.LightLayers ? 1 : 0, 0, 0, 0),
            ["_EnableDecals"] = new(frame.Decals ? 1 : 0, 0, 0, 0)
        };
        var lightIndices = new Dictionary<(string, long), int>();
        var fogComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var volumeComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var reflectionComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var decalProjectorComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        for (int i = 0; i < lights.Count; i++)
        {
            if (lights[i].IsRealtimeContributor)
            {
                lightIndices[(Scene3DSceneBuilder.NormalizeSceneFileName(lights[i].SourceFileName), lights[i].LightPathId)] = i;
            }
        }
        foreach (var file in files)
        {
            var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
            foreach (var info in file.m_Objects)
            {
                if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
                token.ThrowIfCancellationRequested();
                var componentScript = ComponentScript(file, info, scriptsByType, out var component);
                if (componentScript is { m_Namespace: HdrpNamespace, m_ClassName: "HDAdditionalLightData" })
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (!component.m_GameObject.IsNull)
                    {
                        var owner = Resolve(file, component.m_GameObject);
                        string normalizedOwnerFile = Scene3DSceneBuilder.NormalizeSceneFileName(owner.assetsFile.fileName);
                        foreach (var ptr in owner.m_Components)
                            if (ptr.m_FileID == 0 && lightIndices.TryGetValue((normalizedOwnerFile, ptr.m_PathID), out int index))
                                lights[index] = ReadHdrpLight(lights[index], Fields(component, componentScript), frame);
                    }
                    continue;
                }
                if (componentScript is { m_Namespace: Rendering, m_ClassName: "Volume" })
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (component.m_Enabled != 0 && !component.m_GameObject.IsNull && IsActive(Resolve(file, component.m_GameObject)))
                        volumeComponents.Add((component, componentScript));
                    continue;
                }
                if (componentScript is { m_Namespace: HdrpNamespace, m_ClassName: "HDAdditionalReflectionData" })
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (!component.m_GameObject.IsNull)
                        reflectionComponents.Add((component, componentScript));
                    continue;
                }
                if (componentScript is { m_Namespace: HdrpNamespace, m_ClassName: "DecalProjector" })
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (component.m_Enabled != 0 && !component.m_GameObject.IsNull && IsActive(Resolve(file, component.m_GameObject)))
                        decalProjectorComponents.Add((component, componentScript));
                    continue;
                }
                if (componentScript is not { m_Namespace: "AtmosphericHeightFog", m_ClassName: "HeightFogGlobal" or "HeightFogOverride" }) continue;
                component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                if (component.m_Enabled == 0 || component.m_GameObject.IsNull || !IsActive(Resolve(file, component.m_GameObject))) continue;
                fogComponents.Add((component, componentScript));
            }
        }

        var hdrpVolumes = ReadHdrpVolumeStack(globals, script, volumeComponents,
            mainCameraVolumeMask ?? firstActiveCameraVolumeMask ?? 1u);

        if (reflectionProbes != null && reflectionComponents.Count > 0)
        {
            ApplyHdrpReflectionProbes(reflectionProbes, reflectionComponents);
        }

        var decalProjectors = decalProjectorComponents.Count > 0
            ? ReadHdrpDecalProjectors(decalProjectorComponents)
            : Array.Empty<Scene3DHdrpDecalProjectorInfo>();

        Scene3DHeightFog? fog = null;
        try { fog = ReadHeightFog(fogComponents, vectors); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            Logger.Warning($"Atmospheric height fog could not be prepared: {ex.Message}");
        }
        return new(cameras, null, [], vectors, ActiveRenderPipeline: PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings: frame, HeightFog: fog, HdrpVolumes: hdrpVolumes, HdrpDecalProjectors: decalProjectors);
    }

    private Scene3DHdrpVolumeStack ReadHdrpVolumeStack(
        MonoBehaviour globals,
        MonoScript globalScript,
        List<(MonoBehaviour Component, MonoScript Script)> volumeComponents,
        uint defaultVolumeLayerMask)
    {
        Scene3DHdrpVolume? defaultProfile = null;
        int lensAttenuationMode = 0;
        try
        {
            var (defaultProfilePtr, lensMode) = ReadHdrpGlobalSettingsVolumeRef(globals, globalScript);
            lensAttenuationMode = lensMode;
            if (!defaultProfilePtr.IsNull)
            {
                var profileObj = Resolve(globals.assetsFile, defaultProfilePtr);
                defaultProfile = ReadHdrpVolumeProfile(profileObj, isGlobal: true, priority: float.NegativeInfinity,
                    weight: 1f, blendDistance: 0f, layer: 0, colliders: null);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            Logger.Warning($"HDRP default volume profile could not be read: {ex.Message}");
        }

        var parsedVolumes = new List<(float Priority, Scene3DHdrpVolume Volume)>(volumeComponents.Count);
        foreach (var (component, script) in volumeComponents)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var file = component.assetsFile;
                var owner = Resolve(file, component.m_GameObject);
                if (!TryReadHdrpVolumeHeader(component, script, out bool isGlobal, out float priority, out float blendDistance, out float weight, out var sharedProfile))
                    continue;
                weight = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
                if (weight <= 0f || sharedProfile.IsNull)
                    continue;

                Scene3DVolumeCollider[]? colliders = null;
                if (!isGlobal)
                {
                    try
                    {
                        colliders = ReadLocalColliders(owner);
                    }
                    catch (Exception ex) when (ex is InvalidDataException or NotSupportedException)
                    {
                        Logger.Warning($"Skipping local HDRP volume '{owner.m_Name}': {ex.Message}");
                        continue;
                    }
                    if (colliders.Length == 0)
                        continue;
                }

                var profile = Resolve(file, sharedProfile);
                int layer = Math.Clamp(owner.m_Layer, 0, 31);
                float safePriority = float.IsFinite(priority) ? priority : 0f;
                float safeBlend = float.IsFinite(blendDistance) ? MathF.Max(0f, blendDistance) : 0f;
                var parsed = ReadHdrpVolumeProfile(profile, isGlobal, safePriority, weight, safeBlend, layer, colliders);
                if (parsed is { HasAnyOverride: true })
                {
                    parsedVolumes.Add((safePriority, parsed));
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"HDRP volume '{component.assetsFile.fileName}#{component.m_PathID}' could not be read: {ex.Message}");
            }
        }

        // OrderBy is stable, matching Unity VolumeManager registration order for tied priorities.
        var sorted = parsedVolumes.OrderBy(static v => v.Priority).Select(static v => v.Volume).ToArray();
        return new Scene3DHdrpVolumeStack(defaultProfile, sorted, lensAttenuationMode, defaultVolumeLayerMask);
    }

    private (PPtr<MonoBehaviour> DefaultProfile, int LensAttenuationMode) ReadHdrpGlobalSettingsVolumeRef(
        MonoBehaviour globals,
        MonoScript globalScript)
    {
        if (TryReadFields(globals, globalScript, out var fields) && fields != null)
        {
            var ptr = fields.Contains("m_DefaultVolumeProfile")
                ? Pointer<MonoBehaviour>(fields["m_DefaultVolumeProfile"], globals.assetsFile)
                : new PPtr<MonoBehaviour>(0, 0, globals.assetsFile);
            int lensMode = 0;
            if (fields.Contains("lensAttenuationMode") && fields["lensAttenuationMode"] is int m1)
                lensMode = m1;
            else if (fields.Contains("m_LensAttenuation") && fields["m_LensAttenuation"] is int m2)
                lensMode = m2;
            return (ptr, lensMode);
        }

        if (HasLayout(globals, HdrpGlobalSettingsHash))
        {
            var ptr = ReadBinaryBody(globals, static (reader, end) =>
            {
                RequireBytes(reader, end, 12);
                return new PPtr<MonoBehaviour>(reader);
            });
            return (ptr, 0);
        }

        return (new PPtr<MonoBehaviour>(0, 0, globals.assetsFile), 0);
    }

    private bool TryReadHdrpVolumeHeader(
        MonoBehaviour volume,
        MonoScript script,
        out bool isGlobal,
        out float priority,
        out float blendDistance,
        out float weight,
        out PPtr<MonoBehaviour> sharedProfile)
    {
        isGlobal = false;
        priority = 0f;
        blendDistance = 0f;
        weight = 0f;
        sharedProfile = new PPtr<MonoBehaviour>(0, 0, volume.assetsFile);

        if (TryReadFields(volume, script, out var fields) && fields != null)
        {
            isGlobal = Flag(fields, fields.Contains("m_IsGlobal") ? "m_IsGlobal" : "isGlobal");
            priority = EffectPreviewAssets.Float(fields, "priority");
            blendDistance = EffectPreviewAssets.Float(fields, "blendDistance");
            weight = EffectPreviewAssets.Float(fields, "weight");
            sharedProfile = Pointer<MonoBehaviour>(fields["sharedProfile"], volume.assetsFile);
            return true;
        }

        if (!HasLayout(volume, VolumeHash))
            return false;

        (isGlobal, priority, blendDistance, weight, sharedProfile) = ReadBinaryBody(volume, static (reader, end) =>
        {
            RequireBytes(reader, end, 28);
            bool globalFlag = ReadAlignedBool(reader, end);
            float prio = reader.ReadSingle();
            float blend = reader.ReadSingle();
            float w = reader.ReadSingle();
            var profilePtr = new PPtr<MonoBehaviour>(reader);
            return (globalFlag, prio, blend, w, profilePtr);
        });
        return true;
    }

    private Scene3DHdrpVolume? ReadHdrpVolumeProfile(
        MonoBehaviour profile,
        bool isGlobal,
        float priority,
        float weight,
        float blendDistance,
        int layer,
        Scene3DVolumeCollider[]? colliders)
    {
        var profileScript = Script(profile);
        if (profileScript is not { m_Namespace: Rendering, m_ClassName: "VolumeProfile" })
            return null;

        PPtr<MonoBehaviour>[] componentPtrs;
        if (TryReadFields(profile, profileScript, out var profileFields) && profileFields != null)
        {
            if (profileFields["components"] is not IList list)
                return null;
            componentPtrs = new PPtr<MonoBehaviour>[list.Count];
            for (int i = 0; i < list.Count; i++)
                componentPtrs[i] = Pointer<MonoBehaviour>(list[i], profile.assetsFile);
        }
        else if (HasLayout(profile, VolumeProfileHash))
        {
            componentPtrs = ReadBinaryBody(profile, static (reader, end) =>
            {
                RequireBytes(reader, end, sizeof(int));
                int count = reader.ReadInt32();
                if (count < 0 || (long)count * 12 > end - reader.Position)
                    throw new InvalidDataException("Invalid HDRP VolumeProfile component count.");
                var ptrs = new PPtr<MonoBehaviour>[count];
                for (int i = 0; i < count; i++)
                    ptrs[i] = new PPtr<MonoBehaviour>(reader);
                return ptrs;
            });
        }
        else
        {
            return null;
        }

        Scene3DHdrpVisualEnvironmentOverride? visualEnv = null;
        Scene3DHdrpHdriSkyOverride? hdriSky = null;
        Scene3DHdrpPhysicallyBasedSkyOverride? pbsSky = null;
        Scene3DHdrpGradientSkyOverride? gradientSky = null;
        Scene3DHdrpIndirectLightingOverride? indirect = null;
        Scene3DHdrpExposureOverride? exposure = null;
        Scene3DHdrpTonemappingOverride? tonemapping = null;
        Scene3DHdrpColorAdjustmentsOverride? colorAdj = null;
        Scene3DHdrpShadowSettingsOverride? shadowSettings = null;

        foreach (var ptr in componentPtrs)
        {
            if (ptr.IsNull) continue;
            var comp = Resolve(profile.assetsFile, ptr);
            if (comp.m_Script.IsNull) continue;
            var compScript = Script(comp);
            if (compScript.m_Namespace != HdrpNamespace) continue;

            switch (compScript.m_ClassName)
            {
                case "VisualEnvironment":
                    if (ReadVisualEnvironment(comp, compScript) is { } ve) visualEnv = ve;
                    break;
                case "HDRISky":
                    if (ReadHdriSky(comp, compScript) is { } hs) hdriSky = hs;
                    break;
                case "PhysicallyBasedSky":
                    if (ReadPhysicallyBasedSky(comp, compScript) is { } ps) pbsSky = ps;
                    break;
                case "GradientSky":
                    if (ReadGradientSky(comp, compScript) is { } gs) gradientSky = gs;
                    break;
                case "IndirectLightingController":
                    if (ReadIndirectLighting(comp, compScript) is { } ind) indirect = ind;
                    break;
                case "Exposure":
                    if (ReadExposure(comp, compScript) is { } exp) exposure = exp;
                    break;
                case "Tonemapping":
                    if (ReadTonemapping(comp, compScript) is { } tm) tonemapping = tm;
                    break;
                case "ColorAdjustments":
                    if (ReadColorAdjustments(comp, compScript) is { } ca) colorAdj = ca;
                    break;
                case "HDShadowSettings":
                    if (ReadShadowSettings(comp, compScript) is { } sh) shadowSettings = sh;
                    break;
            }
        }

        var result = new Scene3DHdrpVolume(
            isGlobal,
            priority,
            weight,
            blendDistance,
            layer,
            colliders,
            visualEnv,
            hdriSky,
            pbsSky,
            gradientSky,
            indirect,
            exposure,
            tonemapping,
            colorAdj,
            shadowSettings);
        return result.HasAnyOverride ? result : null;
    }

    private Scene3DHdrpVisualEnvironmentOverride? ReadVisualEnvironment(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpVisualEnvironmentOverride(
                ReadEnumOverride<Scene3DHdrpSkyType>(fields, "skyType"),
                ReadEnumOverride<Scene3DHdrpSkyAmbientMode>(fields, "skyAmbientMode"));
            return ov.HasAnyOverride ? ov : null;
        }

        if (!HasLayout(comp, VisualEnvironmentHash)) return null;
        return ReadBinaryBody(comp, static (reader, end) =>
        {
            if (!ReadAlignedBool(reader, end)) return null;
            var skyType = ReadBinaryEnumParam<Scene3DHdrpSkyType>(reader, end);
            SkipBytes(reader, end, 8); // cloudType
            var ambientMode = ReadBinaryEnumParam<Scene3DHdrpSkyAmbientMode>(reader, end);
            var ov = new Scene3DHdrpVisualEnvironmentOverride(skyType, ambientMode);
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpHdriSkyOverride? ReadHdriSky(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var skyBase = ReadSkyBaseOverride(fields);
            Scene3DAssetRef? cubemap = null;
            if (fields.Contains("hdriSky") && fields["hdriSky"] is IDictionary texParam && Flag(texParam, "m_OverrideState"))
            {
                var texPtr = Pointer<Texture>(texParam["m_Value"], comp.assetsFile);
                cubemap = ResolveTextureRef(comp.assetsFile, texPtr);
            }
            var ov = new Scene3DHdrpHdriSkyOverride(skyBase, cubemap);
            return ov.HasAnyOverride ? ov : null;
        }

        if (!HasLayout(comp, HdriSkyHash)) return null;
        return ReadBinaryBody(comp, (reader, end) =>
        {
            if (!ReadAlignedBool(reader, end)) return null;
            var skyBase = ReadBinarySkyBase(reader, end);
            bool hasCube = ReadAlignedBool(reader, end);
            RequireBytes(reader, end, 12);
            var texPtr = new PPtr<Texture>(reader);
            Scene3DAssetRef? cubemap = hasCube ? ResolveTextureRef(comp.assetsFile, texPtr) : null;
            var ov = new Scene3DHdrpHdriSkyOverride(skyBase, cubemap);
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpPhysicallyBasedSkyOverride? ReadPhysicallyBasedSky(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpPhysicallyBasedSkyOverride(
                Sky: ReadSkyBaseOverride(fields),
                ModelType: ReadEnumOverride<Scene3DHdrpPhysicallyBasedSkyModel>(fields, "type"),
                AirDensityR: ReadOptionalFloatOverride(fields, "airDensityR"),
                AirDensityG: ReadOptionalFloatOverride(fields, "airDensityG"),
                AirDensityB: ReadOptionalFloatOverride(fields, "airDensityB"),
                AirTint: ReadColorRgbOverride(fields, "airTint"),
                AerosolDensity: ReadOptionalFloatOverride(fields, "aerosolDensity"),
                AerosolTint: ReadColorRgbOverride(fields, "aerosolTint"),
                AerosolAnisotropy: ReadOptionalFloatOverride(fields, "aerosolAnisotropy"),
                GroundTint: ReadColorRgbOverride(fields, "groundTint"),
                HorizonTint: ReadColorRgbOverride(fields, "horizonTint"),
                ZenithTint: ReadColorRgbOverride(fields, "zenithTint"),
                HorizonZenithShift: ReadOptionalFloatOverride(fields, "horizonZenithShift"),
                ColorSaturation: ReadOptionalFloatOverride(fields, "colorSaturation"),
                SpaceEmissionMultiplier: ReadOptionalFloatOverride(fields, "spaceEmissionMultiplier"),
                GroundEmissionMultiplier: ReadOptionalFloatOverride(fields, "groundEmissionMultiplier"));
            return ov.HasAnyOverride ? ov : null;
        }

        if (!HasLayout(comp, PhysicallyBasedSkyHash)) return null;
        return ReadBinaryBody(comp, static (reader, end) =>
        {
            if (!ReadAlignedBool(reader, end)) return null;
            var skyBase = ReadBinarySkyBase(reader, end);
            var modelType = ReadBinaryEnumParam<Scene3DHdrpPhysicallyBasedSkyModel>(reader, end);
            SkipBytes(reader, end, 8 + 8 + 8 + 16); // sphericalMode, seaLevel, planetaryRadius, planetCenterPosition
            float? airR = ReadBinaryFloatParam(reader, end);
            float? airG = ReadBinaryFloatParam(reader, end);
            float? airB = ReadBinaryFloatParam(reader, end);
            Vec3? airTint = ReadBinaryColorRgbParam(reader, end);
            SkipBytes(reader, end, 8); // airMaximumAltitude
            float? aeroDensity = ReadBinaryFloatParam(reader, end);
            Vec3? aeroTint = ReadBinaryColorRgbParam(reader, end);
            SkipBytes(reader, end, 8); // aerosolMaximumAltitude
            float? aeroAniso = ReadBinaryFloatParam(reader, end);
            Vec3? groundTint = ReadBinaryColorRgbParam(reader, end);
            SkipBytes(reader, end, 16 + 16); // groundColorTexture, groundEmissionTexture
            float? groundEmissionMul = ReadBinaryFloatParam(reader, end);
            SkipBytes(reader, end, 16 + 16); // planetRotation, spaceEmissionTexture
            float? spaceEmissionMul = ReadBinaryFloatParam(reader, end);
            SkipBytes(reader, end, 16); // spaceRotation
            float? colorSat = ReadBinaryFloatParam(reader, end);
            SkipBytes(reader, end, 8 + 8); // alphaSaturation, alphaMultiplier
            Vec3? horizonTint = ReadBinaryColorRgbParam(reader, end);
            Vec3? zenithTint = ReadBinaryColorRgbParam(reader, end);
            float? horizonZenithShift = ReadBinaryFloatParam(reader, end);
            var ov = new Scene3DHdrpPhysicallyBasedSkyOverride(
                Sky: skyBase,
                ModelType: modelType,
                AirDensityR: airR,
                AirDensityG: airG,
                AirDensityB: airB,
                AirTint: airTint,
                AerosolDensity: aeroDensity,
                AerosolTint: aeroTint,
                AerosolAnisotropy: aeroAniso,
                GroundTint: groundTint,
                HorizonTint: horizonTint,
                ZenithTint: zenithTint,
                HorizonZenithShift: horizonZenithShift,
                ColorSaturation: colorSat,
                SpaceEmissionMultiplier: spaceEmissionMul,
                GroundEmissionMultiplier: groundEmissionMul);
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpGradientSkyOverride? ReadGradientSky(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpGradientSkyOverride(
                Sky: ReadSkyBaseOverride(fields),
                Top: ReadColorRgbOverride(fields, "top"),
                Middle: ReadColorRgbOverride(fields, "middle"),
                Bottom: ReadColorRgbOverride(fields, "bottom"),
                GradientDiffusion: ReadOptionalFloatOverride(fields, "gradientDiffusion"));
            return ov.HasAnyOverride ? ov : null;
        }

        if (!HasLayout(comp, GradientSkyHash)) return null;
        return ReadBinaryBody(comp, static (reader, end) =>
        {
            if (!ReadAlignedBool(reader, end)) return null;
            var skyBase = ReadBinarySkyBase(reader, end);
            var top = ReadBinaryColorRgbParam(reader, end);
            var middle = ReadBinaryColorRgbParam(reader, end);
            var bottom = ReadBinaryColorRgbParam(reader, end);
            var diffusion = ReadBinaryFloatParam(reader, end);
            var ov = new Scene3DHdrpGradientSkyOverride(skyBase, top, middle, bottom, diffusion);
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpIndirectLightingOverride? ReadIndirectLighting(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpIndirectLightingOverride(
                IndirectDiffuseMultiplier: ReadOptionalFloatOverride(fields, "indirectDiffuseLightingMultiplier"),
                IndirectDiffuseLayers: ReadOptionalUIntFromIntOverride(fields, "indirectDiffuseLightingLayers"),
                ReflectionLightingMultiplier: ReadOptionalFloatOverride(fields, "reflectionLightingMultiplier"),
                ReflectionLayers: ReadOptionalUIntFromIntOverride(fields, "reflectionLightingLayers"),
                ReflectionProbeIntensityMultiplier: ReadOptionalFloatOverride(fields, "reflectionProbeIntensityMultiplier"));
            return ov.HasAnyOverride ? ov : null;
        }

        if (!HasLayout(comp, IndirectLightingHash)) return null;
        return ReadBinaryBody(comp, static (reader, end) =>
        {
            if (!ReadAlignedBool(reader, end)) return null;
            float? diffMul = ReadBinaryFloatParam(reader, end);
            uint? diffLayers = ReadBinaryUIntFromIntParam(reader, end);
            float? reflMul = ReadBinaryFloatParam(reader, end);
            uint? reflLayers = ReadBinaryUIntFromIntParam(reader, end);
            float? probeMul = ReadBinaryFloatParam(reader, end);
            var ov = new Scene3DHdrpIndirectLightingOverride(diffMul, diffLayers, reflMul, reflLayers, probeMul);
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpExposureOverride? ReadExposure(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpExposureOverride(
                Mode: ReadEnumOverride<Scene3DHdrpExposureMode>(fields, "mode"),
                FixedExposure: ReadOptionalFloatOverride(fields, "fixedExposure"),
                Compensation: ReadOptionalFloatOverride(fields, "compensation"),
                LimitMin: ReadOptionalFloatOverride(fields, "limitMin"),
                LimitMax: ReadOptionalFloatOverride(fields, "limitMax"));
            return ov.HasAnyOverride ? ov : null;
        }

        if (!HasLayout(comp, ExposureHash)) return null;
        return ReadBinaryBody(comp, static (reader, end) =>
        {
            if (!ReadAlignedBool(reader, end)) return null;
            var mode = ReadBinaryEnumParam<Scene3DHdrpExposureMode>(reader, end);
            SkipBytes(reader, end, 8 + 8); // meteringMode, luminanceSource
            float? fixedExp = ReadBinaryFloatParam(reader, end);
            float? compVal = ReadBinaryFloatParam(reader, end);
            float? limitMin = ReadBinaryFloatParam(reader, end);
            float? limitMax = ReadBinaryFloatParam(reader, end);
            var ov = new Scene3DHdrpExposureOverride(mode, fixedExp, compVal, limitMin, limitMax);
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpTonemappingOverride? ReadTonemapping(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpTonemappingOverride(ReadEnumOverride<Scene3DHdrpTonemappingMode>(fields, "mode"));
            return ov.HasAnyOverride ? ov : null;
        }

        if (!HasLayout(comp, TonemappingHash)) return null;
        return ReadBinaryBody(comp, static (reader, end) =>
        {
            if (!ReadAlignedBool(reader, end)) return null;
            var mode = ReadBinaryEnumParam<Scene3DHdrpTonemappingMode>(reader, end);
            var ov = new Scene3DHdrpTonemappingOverride(mode);
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpColorAdjustmentsOverride? ReadColorAdjustments(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpColorAdjustmentsOverride(
                PostExposure: ReadOptionalFloatOverride(fields, "postExposure"),
                Contrast: ReadOptionalFloatOverride(fields, "contrast"),
                ColorFilter: ReadColorRgbOverride(fields, "colorFilter"),
                HueShift: ReadOptionalFloatOverride(fields, "hueShift"),
                Saturation: ReadOptionalFloatOverride(fields, "saturation"));
            return ov.HasAnyOverride ? ov : null;
        }

        if (!HasLayout(comp, ColorAdjustmentsHash)) return null;
        return ReadBinaryBody(comp, static (reader, end) =>
        {
            if (!ReadAlignedBool(reader, end)) return null;
            float? postExp = ReadBinaryFloatParam(reader, end);
            float? contrast = ReadBinaryFloatParam(reader, end);
            Vec3? filter = ReadBinaryColorRgbParam(reader, end);
            float? hue = ReadBinaryFloatParam(reader, end);
            float? sat = ReadBinaryFloatParam(reader, end);
            var ov = new Scene3DHdrpColorAdjustmentsOverride(postExp, contrast, filter, hue, sat);
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpShadowSettingsOverride? ReadShadowSettings(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            bool? interBorders = fields.Contains("interCascadeBorders") ? Flag(fields, "interCascadeBorders") : null;
            float? maxDist = ReadOptionalFloatOverride(fields, "maxShadowDistance");
            float? transMul = ReadOptionalFloatOverride(fields, "directionalTransmissionMultiplier");
            int? splitCount = ReadOptionalIntOverride(fields, "cascadeShadowSplitCount");
            float? split0 = ReadOptionalFloatOverride(fields, "cascadeShadowSplit0");
            float? split1 = ReadOptionalFloatOverride(fields, "cascadeShadowSplit1");
            float? split2 = ReadOptionalFloatOverride(fields, "cascadeShadowSplit2");
            float? border0 = ReadOptionalFloatOverride(fields, "cascadeShadowBorder0");
            float? border1 = ReadOptionalFloatOverride(fields, "cascadeShadowBorder1");
            float? border2 = ReadOptionalFloatOverride(fields, "cascadeShadowBorder2");
            float? border3 = ReadOptionalFloatOverride(fields, "cascadeShadowBorder3");
            if (!maxDist.HasValue && !transMul.HasValue && !splitCount.HasValue
                && !split0.HasValue && !split1.HasValue && !split2.HasValue
                && !border0.HasValue && !border1.HasValue && !border2.HasValue && !border3.HasValue)
            {
                return null;
            }

            return new Scene3DHdrpShadowSettingsOverride(
                interBorders,
                maxDist,
                transMul,
                splitCount,
                split0,
                split1,
                split2,
                border0,
                border1,
                border2,
                border3);
        }

        if (!HasLayout(comp, ShadowSettingsHash)) return null;
        return ReadBinaryBody(comp, static (reader, end) =>
        {
            RequireBytes(reader, end, 88);
            if (!ReadAlignedBool(reader, end)) return null;
            bool interBorders = ReadAlignedBool(reader, end);
            float? maxDist = ReadBinaryFloatParam(reader, end);
            float? transMul = ReadBinaryFloatParam(reader, end);
            int? splitCount = ReadBinaryIntParam(reader, end);
            float? split0 = ReadBinaryFloatParam(reader, end);
            float? split1 = ReadBinaryFloatParam(reader, end);
            float? split2 = ReadBinaryFloatParam(reader, end);
            float? border0 = ReadBinaryFloatParam(reader, end);
            float? border1 = ReadBinaryFloatParam(reader, end);
            float? border2 = ReadBinaryFloatParam(reader, end);
            float? border3 = ReadBinaryFloatParam(reader, end);
            if (!maxDist.HasValue && !transMul.HasValue && !splitCount.HasValue
                && !split0.HasValue && !split1.HasValue && !split2.HasValue
                && !border0.HasValue && !border1.HasValue && !border2.HasValue && !border3.HasValue)
            {
                return null;
            }

            return new Scene3DHdrpShadowSettingsOverride(
                interBorders,
                maxDist,
                transMul,
                splitCount,
                split0,
                split1,
                split2,
                border0,
                border1,
                border2,
                border3);
        });
    }

    private Scene3DHdrpDecalProjectorInfo[] ReadHdrpDecalProjectors(
        List<(MonoBehaviour Component, MonoScript Script)> decalComponents)
    {
        var result = new List<Scene3DHdrpDecalProjectorInfo>(decalComponents.Count);
        foreach (var (component, script) in decalComponents)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var file = component.assetsFile;
                if (!TryReadDecalProjectorData(component, script, out var data))
                    continue;
                if (data.Material.IsNull)
                    continue;

                var matMeta = ResolveMaterialMetadata(file, data.Material);
                if (string.IsNullOrWhiteSpace(matMeta.SourceFileName) && matMeta.PathId == 0)
                    continue;

                var owner = Resolve(file, component.m_GameObject);
                var transform = TransformOf(owner);
                var world = World(transform);
                var wPos = world.Translation;
                var wRot = WorldRotation(transform);
                var rMat = Matrix.CreateFromQuaternion(wRot);
                var lossyScale = new Vec3(
                    Vec3.Dot(new Vec3(world.M11, world.M12, world.M13), new Vec3(rMat.M11, rMat.M12, rMat.M13)),
                    Vec3.Dot(new Vec3(world.M21, world.M22, world.M23), new Vec3(rMat.M21, rMat.M22, rMat.M23)),
                    Vec3.Dot(new Vec3(world.M31, world.M32, world.M33), new Vec3(rMat.M31, rMat.M32, rMat.M33)));

                HdrpVolumeSettings.ComputeDecalProjectorTransform(
                    wPos,
                    wRot,
                    lossyScale,
                    data.ScaleMode,
                    data.Size,
                    data.Offset,
                    out var decalToWorldLH,
                    out var resolvedRotLH,
                    out var boundsMinLH,
                    out var boundsMaxLH,
                    out var boundingCenterLH,
                    out float boundingRadius);

                float drawDistance = float.IsFinite(data.DrawDistance) ? MathF.Max(0f, data.DrawDistance) : 1000f;
                float fadeScale = float.IsFinite(data.FadeScale) ? Math.Clamp(data.FadeScale, 0f, 1f) : 0.9f;
                float startAngleFade = float.IsFinite(data.StartAngleFade) ? Math.Clamp(data.StartAngleFade, 0f, 180f) : 180f;
                float endAngleFade = float.IsFinite(data.EndAngleFade) ? Math.Clamp(data.EndAngleFade, 0f, 180f) : 180f;
                float fadeFactor = float.IsFinite(data.FadeFactor) ? Math.Clamp(data.FadeFactor, 0f, 1f) : 1f;
                var uvScale = new Vec2(
                    float.IsFinite(data.UVScale.X) ? data.UVScale.X : 1f,
                    float.IsFinite(data.UVScale.Y) ? data.UVScale.Y : 1f);
                var uvBias = new Vec2(
                    float.IsFinite(data.UVBias.X) ? data.UVBias.X : 0f,
                    float.IsFinite(data.UVBias.Y) ? data.UVBias.Y : 0f);
                string ownerName = !string.IsNullOrWhiteSpace(owner.m_Name) ? owner.m_Name : "Decal Projector";
                string normalizedSourceFile = Scene3DSceneBuilder.NormalizeSceneFileName(file.fileName);

                result.Add(new Scene3DHdrpDecalProjectorInfo(
                    Name: ownerName,
                    GameObjectPathId: owner.m_PathID,
                    Layer: Math.Clamp(owner.m_Layer, 0, 31),
                    MaterialName: matMeta.Name,
                    MaterialSourceFileName: matMeta.SourceFileName,
                    MaterialOriginalPath: matMeta.OriginalPath,
                    MaterialPathId: matMeta.PathId,
                    DecalToWorldLH: decalToWorldLH,
                    ResolvedRotationLH: resolvedRotLH,
                    WorldBoundsMinLH: boundsMinLH,
                    WorldBoundsMaxLH: boundsMaxLH,
                    BoundingCenterLH: boundingCenterLH,
                    BoundingRadius: boundingRadius,
                    DrawDistance: drawDistance,
                    FadeScale: fadeScale,
                    StartAngleFade: startAngleFade,
                    EndAngleFade: endAngleFade,
                    UVScale: uvScale,
                    UVBias: uvBias,
                    FadeFactor: fadeFactor,
                    DecalLayerMask: data.DecalLayerMask,
                    AffectsTransparency: data.AffectsTransparency,
                    ScaleMode: data.ScaleMode,
                    Size: data.Size,
                    Offset: data.Offset,
                    SourceFileName: normalizedSourceFile));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"HDRP DecalProjector '{component.assetsFile.fileName}#{component.m_PathID}' could not be read: {ex.Message}");
            }
        }

        return result.Count > 0 ? result.ToArray() : Array.Empty<Scene3DHdrpDecalProjectorInfo>();
    }

    private bool TryReadDecalProjectorData(MonoBehaviour component, MonoScript script, out ParsedDecalProjectorData parsed)
    {
        parsed = default;
        if (TryReadFields(component, script, out var fields) && fields != null)
        {
            var matPtr = fields.Contains("m_Material")
                ? Pointer<Material>(fields["m_Material"], component.assetsFile)
                : new PPtr<Material>(0, 0, component.assetsFile);
            uint decalLayerMask = fields.Contains("m_DecalLayerMask")
                ? fields["m_DecalLayerMask"] switch
                {
                    int signed => unchecked((uint)signed),
                    uint unsigned => unsigned,
                    _ => 1u
                }
                : 1u;
            int scaleMode = fields.Contains("m_ScaleMode") && fields["m_ScaleMode"] is int sm ? sm : 0;
            parsed = new ParsedDecalProjectorData(
                Material: matPtr,
                DrawDistance: ReadOptionalFloat(fields, "m_DrawDistance", 1000f),
                FadeScale: ReadOptionalFloat(fields, "m_FadeScale", 0.9f),
                StartAngleFade: ReadOptionalFloat(fields, "m_StartAngleFade", 180f),
                EndAngleFade: ReadOptionalFloat(fields, "m_EndAngleFade", 180f),
                UVScale: ReadVec2(fields, "m_UVScale", Vec2.One),
                UVBias: ReadVec2(fields, "m_UVBias", Vec2.Zero),
                AffectsTransparency: ReadOptionalFlag(fields, "m_AffectsTransparency", false),
                DecalLayerMask: decalLayerMask,
                ScaleMode: scaleMode,
                Offset: ReadVec3(fields, "m_Offset", Vec3.Zero),
                Size: ReadVec3(fields, "m_Size", Vec3.One),
                FadeFactor: ReadOptionalFloat(fields, "m_FadeFactor", 1f));
            return true;
        }

        if (!HasLayout(component, DecalProjectorHash))
            return false;

        parsed = ReadBinaryBody(component, static (reader, end) =>
        {
            RequireBytes(reader, end, 88);
            var matPtr = new PPtr<Material>(reader);
            float drawDistance = reader.ReadSingle();
            float fadeScale = reader.ReadSingle();
            float startAngleFade = reader.ReadSingle();
            float endAngleFade = reader.ReadSingle();
            var uvScale = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            var uvBias = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            bool affectsTransparency = ReadAlignedBool(reader, end);
            uint decalLayerMask = unchecked((uint)reader.ReadInt32());
            int scaleMode = reader.ReadInt32();
            var offset = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var size = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            float fadeFactor = reader.ReadSingle();
            _ = reader.ReadInt32(); // m_Version
            return new ParsedDecalProjectorData(
                matPtr,
                drawDistance,
                fadeScale,
                startAngleFade,
                endAngleFade,
                uvScale,
                uvBias,
                affectsTransparency,
                decalLayerMask,
                scaleMode,
                offset,
                size,
                fadeFactor);
        });
        return true;
    }

    private ResolvedHdrpMaterialMetadata ResolveMaterialMetadata(SerializedFile ownerFile, PPtr<Material> ptr)
    {
        if (ptr.IsNull)
            return default;

        if (resolveMaterialMeta != null)
        {
            var meta = resolveMaterialMeta(ownerFile, ptr.m_FileID, ptr.m_PathID);
            if (!string.IsNullOrWhiteSpace(meta.SourceFileName) || meta.PathId != 0)
            {
                string resolvedName = meta.Name;
                if (string.IsNullOrWhiteSpace(resolvedName) && ptr.TryGet(out var loaded) && !string.IsNullOrWhiteSpace(loaded?.m_Name))
                    resolvedName = loaded.m_Name;
                string? resolvedPath = !string.IsNullOrWhiteSpace(meta.OriginalPath)
                    ? meta.OriginalPath
                    : (!string.IsNullOrWhiteSpace(meta.SourceFileName) ? resolveDiskPath?.Invoke(meta.SourceFileName) : null);
                return new ResolvedHdrpMaterialMetadata(resolvedName, meta.SourceFileName, resolvedPath, meta.PathId);
            }
        }

        var assetRef = resolveAssetRef?.Invoke(ownerFile, ptr.m_FileID, ptr.m_PathID)
            ?? Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(ownerFile, ptr.m_FileID, ptr.m_PathID);
        string sourceFile = assetRef.SourceFileName;
        long pathId = assetRef.IsValid ? assetRef.PathId : ptr.m_PathID;
        string name = string.Empty;
        string? originalPath = null;

        if (ptr.m_FileID == 0)
        {
            originalPath = ownerFile.GetStandaloneSiblingPath(ownerFile.fileName)
                ?? (!string.IsNullOrWhiteSpace(ownerFile.originalPath) ? ownerFile.originalPath : null);
        }
        else if (ptr.m_FileID > 0 && ownerFile.m_Externals != null && ptr.m_FileID - 1 < ownerFile.m_Externals.Count)
        {
            var ext = ownerFile.m_Externals[ptr.m_FileID - 1];
            if (ext != null)
                originalPath = ownerFile.GetStandaloneExternalPath(ext);
        }

        if (ownerFile.assetsManager != null
            && !string.IsNullOrWhiteSpace(sourceFile)
            && ownerFile.assetsManager.TryFindIndexedAssetByFileNameAndPathId(sourceFile, pathId, out int arenaIndex, out _, out _, out var origin))
        {
            if (!string.IsNullOrWhiteSpace(origin.SerializedFileName))
                sourceFile = origin.SerializedFileName;
            if (!string.IsNullOrWhiteSpace(origin.OriginalPath))
                originalPath = origin.OriginalPath;
            string indexedName = ownerFile.assetsManager.ProjectIndex?.Arena?.GetName(arenaIndex) ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(indexedName))
                name = indexedName.Trim();
        }

        if (string.IsNullOrWhiteSpace(originalPath) && !string.IsNullOrWhiteSpace(sourceFile))
            originalPath = resolveDiskPath?.Invoke(sourceFile);

        if (string.IsNullOrWhiteSpace(name) && ptr.TryGet(out var loadedMat) && !string.IsNullOrWhiteSpace(loadedMat?.m_Name))
            name = loadedMat.m_Name;

        return new ResolvedHdrpMaterialMetadata(name, sourceFile, originalPath, pathId);
    }

    private Quat WorldRotation(Transform transform)
    {
        if (worldRotations.TryGetValue(transform, out var cached))
            return cached;

        var chain = new List<Transform>(8);
        var seen = new HashSet<(SerializedFile, long)>();
        var current = transform;
        Quat baseRot = Quat.Identity;
        while (true)
        {
            if (worldRotations.TryGetValue(current, out var parentCached))
            {
                baseRot = parentCached;
                break;
            }
            if (!seen.Add((current.assetsFile, current.m_PathID)))
                throw Missing(transform, "acyclic transform hierarchy");
            chain.Add(current);
            if (current.m_Father.IsNull)
                break;
            current = Resolve(current.assetsFile, current.m_Father);
        }

        var rot = baseRot;
        for (int i = chain.Count - 1; i >= 0; i--)
        {
            var node = chain[i];
            var q = node.m_LocalRotation;
            var localQ = new Quat(q.X, q.Y, q.Z, q.W);
            if (localQ.LengthSquared() < 1e-8f) localQ = Quat.Identity;
            rot = Quat.Normalize(Quat.Concatenate(localQ, rot));
            worldRotations[node] = rot;
        }
        return rot;
    }

    private (IDictionary? Fields, Scene3DHdrpCameraData? CameraData) ReadHdrpCameraData(GameObject camera, Transform transform)
    {
        foreach (var ptr in camera.m_Components)
        {
            if (ptr.m_FileID != 0 || !camera.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info)
                || info.classID != (int)ClassIDType.MonoBehaviour) continue;
            var component = ObjectAt<MonoBehaviour>(camera.assetsFile, ptr.m_PathID);
            if (component.m_Enabled == 0 || component.m_Script.IsNull || Script(component) is not
                { m_ClassName: "HDAdditionalCameraData", m_Namespace: HdrpNamespace } script)
                continue;

            if (TryReadFields(component, script, out var fields) && fields != null)
            {
                var clearMode = fields["clearColorMode"] is int cm && Enum.IsDefined((Scene3DHdrpClearColorMode)cm)
                    ? (Scene3DHdrpClearColorMode)cm
                    : Scene3DHdrpClearColorMode.Sky;
                var bgColor = ReadColorRgba(fields, "backgroundColorHDR", new Vec4(0.025f, 0.07f, 0.19f, 0f));
                uint volumeMask = ReadBitField(fields, "volumeLayerMask", 1u);
                uint probeMask = ReadBitField(fields, "probeLayerMask", uint.MaxValue);
                Vec3? anchorUnity = null;
                if (fields.Contains("volumeAnchorOverride"))
                {
                    var anchorPtr = Pointer<Transform>(fields["volumeAnchorOverride"], camera.assetsFile);
                    anchorUnity = ResolveVolumeAnchorUnity(camera.assetsFile, anchorPtr, transform);
                }
                return (fields, new Scene3DHdrpCameraData(clearMode, bgColor, volumeMask, anchorUnity, probeMask));
            }

            if (HasLayout(component, HdrpCameraDataHash))
            {
                var parsed = ReadBinaryBody(component, (reader, end) =>
                {
                    RequireBytes(reader, end, 40);
                    int cm = reader.ReadInt32();
                    var clearMode = Enum.IsDefined((Scene3DHdrpClearColorMode)cm)
                        ? (Scene3DHdrpClearColorMode)cm
                        : Scene3DHdrpClearColorMode.Sky;
                    var bgColor = new Vec4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    _ = ReadAlignedBool(reader, end); // clearDepth
                    uint volumeMask = reader.ReadUInt32();
                    var anchorPtr = new PPtr<Transform>(reader);
                    uint probeMask = uint.MaxValue;
                    if (end - reader.Position >= 112) // offset 40 -> 148 (+4 = 152)
                    {
                        SkipBytes(reader, end, 108);
                        probeMask = reader.ReadUInt32();
                    }
                    var anchorUnity = ResolveVolumeAnchorUnity(camera.assetsFile, anchorPtr, transform);
                    return new Scene3DHdrpCameraData(clearMode, bgColor, volumeMask, anchorUnity, probeMask);
                });
                return (null, parsed);
            }

            return (null, null);
        }
        return (null, null);
    }

    private Vec3? ResolveVolumeAnchorUnity(SerializedFile file, PPtr<Transform> anchorPtr, Transform cameraTransform)
    {
        if (anchorPtr.IsNull) return null;
        var anchor = Resolve(file, anchorPtr);
        if (anchor.assetsFile == cameraTransform.assetsFile && anchor.m_PathID == cameraTransform.m_PathID)
            return null;
        return World(anchor).Translation;
    }

    private void ApplyHdrpReflectionProbes(
        List<Scene3DReflectionProbeInfo> reflectionProbes,
        List<(MonoBehaviour Component, MonoScript Script)> reflectionComponents)
    {
        var probeIndices = new Dictionary<(string, long), int>(reflectionProbes.Count);
        for (int i = 0; i < reflectionProbes.Count; i++)
        {
            var probe = reflectionProbes[i];
            if (!string.IsNullOrEmpty(probe.SourceFileName) && probe.GameObjectPathId != 0)
            {
                probeIndices[(Scene3DSceneBuilder.NormalizeSceneFileName(probe.SourceFileName), probe.GameObjectPathId)] = i;
            }
        }

        foreach (var (component, script) in reflectionComponents)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var file = component.assetsFile;
                var owner = Resolve(file, component.m_GameObject);
                if (!TryReadHdrpReflectionData(component, script, out var hd))
                    continue;
                if (hd.Type != 0) // Only enrich ReflectionProbe (0), skip PlanarProbe (1)
                    continue;

                var transform = TransformOf(owner);
                var world = World(transform);
                float sx = new Vec3(world.M11, world.M12, world.M13).Length();
                float sy = new Vec3(world.M21, world.M22, world.M23).Length();
                float sz = new Vec3(world.M31, world.M32, world.M33).Length();
                if (!float.IsFinite(sx) || sx <= 1e-6f) sx = 1f;
                if (!float.IsFinite(sy) || sy <= 1e-6f) sy = 1f;
                if (!float.IsFinite(sz) || sz <= 1e-6f) sz = 1f;

                float maxScale = MathF.Max(sx, MathF.Max(sy, sz));
                float sphereRadius = float.IsFinite(hd.SphereRadiusLocal) ? MathF.Max(0f, hd.SphereRadiusLocal) * maxScale : 0f;
                var boxSize = hd.IsSphere
                    ? new Vec3(sphereRadius * 2f)
                    : new Vec3(
                        float.IsFinite(hd.BoxSizeLocal.X) ? MathF.Abs(hd.BoxSizeLocal.X) * sx : 10f,
                        float.IsFinite(hd.BoxSizeLocal.Y) ? MathF.Abs(hd.BoxSizeLocal.Y) * sy : 10f,
                        float.IsFinite(hd.BoxSizeLocal.Z) ? MathF.Abs(hd.BoxSizeLocal.Z) * sz : 10f);

                float blendDistance;
                if (hd.IsSphere)
                {
                    blendDistance = float.IsFinite(hd.SphereBlendLocal) ? MathF.Max(0f, hd.SphereBlendLocal) * maxScale : 0f;
                }
                else
                {
                    float sum =
                        SanitizeNonNegative(hd.BoxBlendPosLocal.X) * sx
                        + SanitizeNonNegative(hd.BoxBlendNegLocal.X) * sx
                        + SanitizeNonNegative(hd.BoxBlendPosLocal.Y) * sy
                        + SanitizeNonNegative(hd.BoxBlendNegLocal.Y) * sy
                        + SanitizeNonNegative(hd.BoxBlendPosLocal.Z) * sz
                        + SanitizeNonNegative(hd.BoxBlendNegLocal.Z) * sz;
                    blendDistance = sum / 6f;
                }

                bool boxProjection = hd.UseInfluenceAsProxy ? !hd.IsSphere : hd.ProxyShape == 0;
                float intensity = float.IsFinite(hd.Multiplier) ? MathF.Max(0f, hd.Multiplier) : 1f;
                float weight = float.IsFinite(hd.Weight) ? Math.Clamp(hd.Weight, 0f, 1f) : 1f;
                var bakedTex = ResolveTextureRef(file, hd.BakedTexture);
                var customTex = ResolveTextureRef(file, hd.CustomTexture);
                bool effectiveActive = IsActive(owner);
                bool hdEnabled = component.m_Enabled != 0 && effectiveActive;
                string normalizedFile = Scene3DSceneBuilder.NormalizeSceneFileName(file.fileName);

                if (probeIndices.TryGetValue((normalizedFile, owner.m_PathID), out int idx))
                {
                    var existing = reflectionProbes[idx];
                    reflectionProbes[idx] = existing with
                    {
                        BoxSize = boxSize,
                        BoxOffsetRH = Vec3.Zero,
                        Intensity = intensity,
                        BlendDistance = blendDistance,
                        BoxProjection = boxProjection,
                        Mode = hd.Mode,
                        IsEnabled = existing.IsEnabled && hdEnabled,
                        BakedTexture = bakedTex,
                        CustomBakedTexture = customTex,
                        LightLayerMask = hd.LightLayerMask,
                        ProbeWeight = weight,
                        IsSphereInfluence = hd.IsSphere,
                        SphereRadius = sphereRadius,
                        IsHdrpProbe = true
                    };
                }
                else
                {
                    ReflectionProbe? siblingProbe = null;
                    foreach (var cPtr in owner.m_Components)
                    {
                        if (cPtr.m_FileID == 0
                            && file.ObjectInfoDic.TryGetValue(cPtr.m_PathID, out var cInfo)
                            && cInfo.classID == (int)ClassIDType.ReflectionProbe)
                        {
                            siblingProbe = ObjectAt<ReflectionProbe>(file, cPtr.m_PathID);
                            break;
                        }
                    }

                    var posUnity = world.Translation;
                    var worldPosRh = float.IsFinite(posUnity.X) && float.IsFinite(posUnity.Y) && float.IsFinite(posUnity.Z)
                        ? new Vec3(-posUnity.X, posUnity.Y, posUnity.Z)
                        : Vec3.Zero;
                    var worldToProbeRot = Quat.Conjugate(CameraRotation(transform));
                    bool siblingEnabled = siblingProbe == null || siblingProbe.Enabled;
                    string probeName = !string.IsNullOrWhiteSpace(owner.m_Name) ? owner.m_Name : "Reflection Probe";

                    int newIndex = reflectionProbes.Count;
                    reflectionProbes.Add(new Scene3DReflectionProbeInfo(
                        Name: probeName,
                        WorldPositionRH: worldPosRh,
                        BoxSize: boxSize,
                        BoxOffsetRH: Vec3.Zero,
                        Intensity: intensity,
                        BlendDistance: blendDistance,
                        BoxProjection: boxProjection,
                        Importance: siblingProbe?.m_Importance ?? 1,
                        IsHdr: siblingProbe?.m_HDR ?? true,
                        Mode: hd.Mode,
                        IsEnabled: siblingEnabled && hdEnabled,
                        BakedTexture: bakedTex,
                        CustomBakedTexture: customTex)
                    {
                        WorldToProbeRotationUnity = worldToProbeRot,
                        LightLayerMask = hd.LightLayerMask,
                        ProbeWeight = weight,
                        IsSphereInfluence = hd.IsSphere,
                        SphereRadius = sphereRadius,
                        IsHdrpProbe = true,
                        SourceFileName = normalizedFile,
                        GameObjectPathId = owner.m_PathID
                    });
                    probeIndices[(normalizedFile, owner.m_PathID)] = newIndex;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"HDRP reflection probe '{component.assetsFile.fileName}#{component.m_PathID}' could not be read: {ex.Message}");
            }
        }

        static float SanitizeNonNegative(float v) => float.IsFinite(v) ? MathF.Max(0f, v) : 0f;
    }

    private bool TryReadHdrpReflectionData(MonoBehaviour component, MonoScript script, out ParsedHdrpReflectionData parsed)
    {
        parsed = default;
        if (TryReadFields(component, script, out var fields) && fields != null)
        {
            var probeSettings = EffectPreviewAssets.Fields(fields, "m_ProbeSettings");
            int type = probeSettings["type"] is int t ? t : 0;
            int mode = probeSettings["mode"] is int m ? m : 0;
            var lighting = EffectPreviewAssets.Fields(probeSettings, "lighting");
            float multiplier = EffectPreviewAssets.Float(lighting, "multiplier");
            float weight = EffectPreviewAssets.Float(lighting, "weight");
            uint lightLayer = lighting["lightLayer"] is int ll ? unchecked((uint)ll) : uint.MaxValue;

            var influence = EffectPreviewAssets.Fields(probeSettings, "influence");
            int shape = influence["m_Shape"] is int s ? s : 0;
            var boxSize = ReadVec3(influence, "m_BoxSize", new Vec3(10f, 10f, 10f));
            var blendPos = ReadVec3(influence, "m_BoxBlendDistancePositive", Vec3.Zero);
            var blendNeg = ReadVec3(influence, "m_BoxBlendDistanceNegative", Vec3.Zero);
            float sphereRadius = influence["m_SphereRadius"] is float sr ? sr : 0f;
            float sphereBlend = influence["m_SphereBlendDistance"] is float sb ? sb : 0f;

            int proxyShape = 0;
            if (probeSettings.Contains("proxy") && probeSettings["proxy"] is IDictionary proxy && proxy["m_Shape"] is int ps)
                proxyShape = ps;
            bool useInfluenceAsProxy = true;
            if (probeSettings.Contains("proxySettings") && probeSettings["proxySettings"] is IDictionary proxySettings
                && proxySettings.Contains("useInfluenceVolumeAsProxyVolume"))
                useInfluenceAsProxy = Flag(proxySettings, "useInfluenceVolumeAsProxyVolume");

            var bakedPtr = fields.Contains("m_BakedTexture")
                ? Pointer<Texture>(fields["m_BakedTexture"], component.assetsFile)
                : new PPtr<Texture>(0, 0, component.assetsFile);
            var customPtr = fields.Contains("m_CustomTexture")
                ? Pointer<Texture>(fields["m_CustomTexture"], component.assetsFile)
                : new PPtr<Texture>(0, 0, component.assetsFile);

            parsed = new ParsedHdrpReflectionData(
                type, mode, multiplier, weight, lightLayer, shape == 1,
                boxSize, blendPos, blendNeg, sphereRadius, sphereBlend,
                useInfluenceAsProxy, proxyShape, bakedPtr, customPtr);
            return true;
        }

        if (!HasLayout(component, HdrpReflectionDataHash))
            return false;

        parsed = ReadBinaryBody(component, static (reader, end) =>
        {
            long bodyStart = reader.Position;
            RequireBytes(reader, end, 848);
            SkipBytes(reader, end, 16); // frustum
            int type = reader.ReadInt32();
            int mode = reader.ReadInt32();
            SkipBytes(reader, end, 8); // realtimeMode + aligned timeSlicing
            float multiplier = reader.ReadSingle();
            float weight = reader.ReadSingle();
            uint lightLayer = unchecked((uint)reader.ReadInt32());
            SkipBytes(reader, end, 8); // fadeDistance + rangeCompressionFactor
            int shape = reader.ReadInt32();
            var boxSize = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var blendPos = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var blendNeg = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            SkipBytes(reader, end, 48); // normal blend + side fade (4 * Vec3)
            float sphereRadius = reader.ReadSingle();
            float sphereBlend = reader.ReadSingle();

            reader.Position = bodyStart + 264;
            int proxyShape = reader.ReadInt32();
            reader.Position = bodyStart + 296;
            bool useInfluenceAsProxy = ReadAlignedBool(reader, end);

            reader.Position = bodyStart + 824;
            var bakedPtr = new PPtr<Texture>(reader);
            var customPtr = new PPtr<Texture>(reader);
            return new ParsedHdrpReflectionData(
                type, mode, multiplier, weight, lightLayer, shape == 1,
                boxSize, blendPos, blendNeg, sphereRadius, sphereBlend,
                useInfluenceAsProxy, proxyShape, bakedPtr, customPtr);
        });
        return true;
    }

    private Scene3DAssetRef ResolveTextureRef(SerializedFile ownerFile, PPtr<Texture> ptr)
    {
        if (ptr.IsNull) return Scene3DAssetRef.Empty;
        var resolved = resolveAssetRef?.Invoke(ownerFile, ptr.m_FileID, ptr.m_PathID)
            ?? Scene3DSceneBuilder.ResolveDirectPPtrAssetRef(ownerFile, ptr.m_FileID, ptr.m_PathID);
        if (resolved.IsValid
            && !AssetHandleKey.TryParseUniqueId(resolved.AssetUniqueId, out _, out _, out _)
            && resolveDiskPath?.Invoke(resolved.SourceFileName) is { Length: > 0 } diskPath)
        {
            return new Scene3DAssetRef(
                resolved.SourceFileName,
                resolved.PathId,
                AssetHandle.BuildUniqueID(resolved.SourceFileName, diskPath, resolved.PathId));
        }
        return resolved;
    }

    private bool TryReadFields(MonoBehaviour behaviour, MonoScript script, out IDictionary? fields)
    {
        fields = null;
        if (IsStrippedBehaviourWithoutSchema(behaviour))
            return false;
        fields = Fields(behaviour, script);
        return true;
    }

    private static bool HasLayout(MonoBehaviour asset, string hash) =>
        asset.serializedType?.m_OldTypeHash is { } bytes && Convert.ToHexString(bytes) == hash;

    private static T ReadBinaryBody<T>(MonoBehaviour asset, Func<ObjectReader, long, T> read)
    {
        var file = asset.assetsFile;
        using var stream = file.reader.Clone();
        var info = file.ObjectInfoDic.TryGetValue(asset.m_PathID, out var found)
            ? found
            : new ObjectInfo
            {
                byteStart = asset.reader.byteStart,
                byteSize = asset.byteSize,
                classID = (int)asset.type,
                m_PathID = asset.m_PathID,
                serializedType = asset.serializedType
            };
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        _ = new MonoBehaviour(reader);
        return read(reader, reader.byteStart + reader.byteSize);
    }

    private static Scene3DHdrpSkyBaseOverride ReadSkyBaseOverride(IDictionary fields) => new(
        Rotation: ReadOptionalFloatOverride(fields, "rotation"),
        IntensityMode: ReadEnumOverride<Scene3DHdrpSkyIntensityMode>(fields, "skyIntensityMode"),
        Exposure: ReadOptionalFloatOverride(fields, "exposure"),
        Multiplier: ReadOptionalFloatOverride(fields, "multiplier"),
        UpperHemisphereLuxValue: ReadOptionalFloatOverride(fields, "upperHemisphereLuxValue"),
        DesiredLuxValue: ReadOptionalFloatOverride(fields, "desiredLuxValue"));

    private static Scene3DHdrpSkyBaseOverride ReadBinarySkyBase(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 88);
        float? rotation = ReadBinaryFloatParam(reader, end);
        var mode = ReadBinaryEnumParam<Scene3DHdrpSkyIntensityMode>(reader, end);
        float? exposure = ReadBinaryFloatParam(reader, end);
        float? multiplier = ReadBinaryFloatParam(reader, end);
        float? upperLux = ReadBinaryFloatParam(reader, end);
        SkipBytes(reader, end, 16); // upperHemisphereLuxColor
        float? desiredLux = ReadBinaryFloatParam(reader, end);
        SkipBytes(reader, end, 8 + 8 + 8); // updateMode, updatePeriod, includeSunInBaking
        return new Scene3DHdrpSkyBaseOverride(rotation, mode, exposure, multiplier, upperLux, desiredLux);
    }

    private static float? ReadOptionalFloatOverride(IDictionary fields, string name)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary param || !Flag(param, "m_OverrideState"))
            return null;
        return param["m_Value"] is float value && float.IsFinite(value) ? value : null;
    }

    private static int? ReadOptionalIntOverride(IDictionary fields, string name)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary param || !Flag(param, "m_OverrideState"))
            return null;
        return param["m_Value"] is int value ? value : null;
    }

    private static float ReadOptionalFloat(IDictionary fields, string name, float fallback)
    {
        if (!fields.Contains(name)) return fallback;
        return fields[name] switch
        {
            float f when float.IsFinite(f) => f,
            int i => i,
            _ => fallback
        };
    }

    private static bool ReadOptionalFlag(IDictionary fields, string name, bool fallback)
    {
        if (!fields.Contains(name)) return fallback;
        return fields[name] switch
        {
            bool flag => flag,
            byte b when b <= 1 => b != 0,
            _ => fallback
        };
    }

    private static Vec2 ReadVec2(IDictionary fields, string name, Vec2 fallback)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary v)
            return fallback;
        float x = v["x"] is float fx && float.IsFinite(fx) ? fx : fallback.X;
        float y = v["y"] is float fy && float.IsFinite(fy) ? fy : fallback.Y;
        return new Vec2(x, y);
    }

    private static Vec3 ReadColorRgbSrgbToLinear(IDictionary fields, string name, Vec3 fallback)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary color)
            return fallback;
        float r = color["r"] is float fr && float.IsFinite(fr) ? SrgbToLinearChannel(fr) : fallback.X;
        float g = color["g"] is float fg && float.IsFinite(fg) ? SrgbToLinearChannel(fg) : fallback.Y;
        float b = color["b"] is float fb && float.IsFinite(fb) ? SrgbToLinearChannel(fb) : fallback.Z;
        return new Vec3(r, g, b);
    }

    private static float SrgbToLinearChannel(float srgb)
    {
        if (!float.IsFinite(srgb) || srgb <= 0f) return 0f;
        return srgb <= 0.04045f
            ? srgb / 12.92f
            : MathF.Pow((srgb + 0.055f) / 1.055f, 2.4f);
    }

    private static uint? ReadOptionalUIntFromIntOverride(IDictionary fields, string name)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary param || !Flag(param, "m_OverrideState"))
            return null;
        return param["m_Value"] is int value ? unchecked((uint)value)
            : param["m_Value"] is uint uvalue ? uvalue : null;
    }

    private static TEnum? ReadEnumOverride<TEnum>(IDictionary fields, string name) where TEnum : struct, Enum
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary param || !Flag(param, "m_OverrideState"))
            return null;
        if (param["m_Value"] is not int raw)
            return null;
        var candidate = (TEnum)(object)raw;
        return Enum.IsDefined(candidate) ? candidate : null;
    }

    private static Vec3? ReadColorRgbOverride(IDictionary fields, string name)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary param || !Flag(param, "m_OverrideState"))
            return null;
        if (param["m_Value"] is not IDictionary color)
            return null;
        float r = color["r"] is float fr && float.IsFinite(fr) ? fr : 0f;
        float g = color["g"] is float fg && float.IsFinite(fg) ? fg : 0f;
        float b = color["b"] is float fb && float.IsFinite(fb) ? fb : 0f;
        return new Vec3(r, g, b);
    }

    private static Vec4 ReadColorRgba(IDictionary fields, string name, Vec4 fallback)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary color)
            return fallback;
        float r = color["r"] is float fr && float.IsFinite(fr) ? fr : fallback.X;
        float g = color["g"] is float fg && float.IsFinite(fg) ? fg : fallback.Y;
        float b = color["b"] is float fb && float.IsFinite(fb) ? fb : fallback.Z;
        float a = color["a"] is float fa && float.IsFinite(fa) ? fa : fallback.W;
        return new Vec4(r, g, b, a);
    }

    private static Vec3 ReadVec3(IDictionary fields, string name, Vec3 fallback)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary v)
            return fallback;
        float x = v["x"] is float fx && float.IsFinite(fx) ? fx : fallback.X;
        float y = v["y"] is float fy && float.IsFinite(fy) ? fy : fallback.Y;
        float z = v["z"] is float fz && float.IsFinite(fz) ? fz : fallback.Z;
        return new Vec3(x, y, z);
    }

    private static uint ReadBitField(IDictionary fields, string name, uint fallback)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary mask)
            return fallback;
        return mask["m_Bits"] is uint bits ? bits
            : mask["m_Mask"] is int signed ? unchecked((uint)signed)
            : fallback;
    }

    private static bool ReadAlignedBool(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, sizeof(int));
        byte value = reader.ReadByte();
        reader.AlignStream();
        return value <= 1 ? value != 0 : throw new InvalidDataException("Invalid HDRP aligned boolean value.");
    }

    private static float? ReadBinaryFloatParam(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 8);
        bool ov = ReadAlignedBool(reader, end);
        float val = reader.ReadSingle();
        return ov && float.IsFinite(val) ? val : null;
    }

    private static int? ReadBinaryIntParam(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 8);
        bool ov = ReadAlignedBool(reader, end);
        int val = reader.ReadInt32();
        return ov ? val : null;
    }

    private static uint? ReadBinaryUIntFromIntParam(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 8);
        bool ov = ReadAlignedBool(reader, end);
        int val = reader.ReadInt32();
        return ov ? unchecked((uint)val) : null;
    }

    private static TEnum? ReadBinaryEnumParam<TEnum>(ObjectReader reader, long end) where TEnum : struct, Enum
    {
        RequireBytes(reader, end, 8);
        bool ov = ReadAlignedBool(reader, end);
        int val = reader.ReadInt32();
        if (!ov) return null;
        var candidate = (TEnum)(object)val;
        return Enum.IsDefined(candidate) ? candidate : null;
    }

    private static Vec3? ReadBinaryColorRgbParam(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 20);
        bool ov = ReadAlignedBool(reader, end);
        float r = reader.ReadSingle();
        float g = reader.ReadSingle();
        float b = reader.ReadSingle();
        _ = reader.ReadSingle();
        return ov && float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) ? new Vec3(r, g, b) : null;
    }

    private static void SkipBytes(ObjectReader reader, long end, long count)
    {
        RequireBytes(reader, end, count);
        reader.Position += count;
    }

    private static void RequireBytes(ObjectReader reader, long end, long count)
    {
        if (count < 0 || count > end - reader.Position)
            throw new InvalidDataException("Invalid HDRP binary layout.");
    }

    private Scene3DHeightFog? ReadHeightFog(List<(MonoBehaviour Component, MonoScript Script)> components, Dictionary<string, Vec4> globals)
    {
        if (!components.Exists(static c => c.Script.m_ClassName == "HeightFogGlobal")) return null;
        Scene3DHeightFog? global = null;
        Dictionary<string, Vec4>? globalValues = null;
        var volumes = new List<Scene3DHeightFogVolume>();
        foreach (var (component, script) in components)
        {
            var file = component.assetsFile;
            var owner = Resolve(file, component.m_GameObject);
            var fields = Fields(component, script);
            var light = Pointer<Light>(fields["mainDirectional"], file);
            Vec3 direction = Vec3.Zero;
            if (!light.IsNull)
            {
                var source = Resolve(file, light);
                direction = Vec3.Transform(-Vec3.UnitZ, CameraRotation(TransformOf(Resolve(source.assetsFile, source.m_GameObject))));
            }
            var values = new Dictionary<string, Vec4>(StringComparer.Ordinal);
            AtmosphericHeightFog.ReadGlobals(fields, direction, value => Resolve(file, Pointer<Material>(value, file)), values);
            if (script.m_ClassName == "HeightFogOverride")
            {
                var colliders = ReadLocalColliders(owner);
                if (colliders.Length == 0) continue;
                volumes.Add(new(colliders[0], EffectPreviewAssets.Float(fields, "volumeDistanceFade"), values));
                continue;
            }
            if (global != null) throw new InvalidDataException("Multiple active height fog controllers write the same shader globals.");
            Matrix? basis = null;
            if (!Flag(fields, "manualPositionAndScale"))
            {
                var transform = TransformOf(owner);
                var q = transform.m_LocalRotation;
                var rotation = Matrix.CreateFromQuaternion(Quat.Normalize(new(q.X, q.Y, q.Z, q.W)));
                basis = transform.m_Father.IsNull ? rotation : rotation * World(Resolve(file, transform.m_Father));
            }
            if (fields["renderPriority"] is not int priority) throw Missing(component, "renderPriority");
            global = new(new(owner.assetsFile.fileName, owner.m_PathID), checked(3000 + priority), basis, []);
            globalValues = values;
        }
        foreach (var pair in globalValues!) globals.Add(pair.Key, pair.Value);
        return global! with { Volumes = volumes.ToArray() };
    }

    internal static Scene3DLightInfo ReadHdrpLight(Scene3DLightInfo light, IDictionary fields, Scene3DHdrpFrameSettings frame = default)
    {
        uint layers = Flag(fields, "m_LinkShadowLayers") ? light.RenderingLayerMask :
            fields["m_LightlayersMask"] is int mask ? (uint)mask : throw new InvalidDataException("Invalid HDRP light layer mask.");
        float lightDimmer = EffectPreviewAssets.Float(fields, "m_LightDimmer");
        float shadowDimmer = MathF.Max(0f, ReadOptionalFloat(fields, "m_ShadowDimmer", 1f));
        var shadowTintLinear = ReadColorRgbSrgbToLinear(fields, "m_ShadowTint", Vec3.Zero);
        bool penumbraTint = ReadOptionalFlag(fields, "m_PenumbraTint", false);
        float normalBias = MathF.Max(0f, ReadOptionalFloat(fields, "m_NormalBias", 0.75f));
        float slopeBias = MathF.Max(0f, ReadOptionalFloat(fields, "m_SlopeBias", 0.5f));
        float shadowNearPlane = MathF.Max(0.01f, ReadOptionalFloat(fields, "m_ShadowNearPlane", 0.1f));
        float shadowFadeDistance = MathF.Max(0f, ReadOptionalFloat(fields, "m_ShadowFadeDistance", 10000f));
        int shadowResolution = ReadHdrpShadowResolution(fields, light.Kind, frame);
        bool useCustomSpotShadowCone = ReadOptionalFlag(fields, "m_UseCustomSpotLightShadowCone", false);
        float customSpotShadowCone = Math.Clamp(ReadOptionalFloat(fields, "m_CustomSpotLightShadowCone", 30f), 1f, 179f);
        bool castsShadows = light.ShadowType != 0 && shadowDimmer > 0f;

        return light with
        {
            RenderingLayerMask = layers & 255,
            InnerSpotAngle = light.SpotAngle * EffectPreviewAssets.Float(fields, "m_InnerSpotPercent") * 0.01f,
            Intensity = light.Intensity * lightDimmer,
            Hdrp = new(
                Radius: EffectPreviewAssets.Float(fields, "m_ShapeRadius"),
                FadeDistance: EffectPreviewAssets.Float(fields, "m_FadeDistance"),
                ApplyRangeAttenuation: Flag(fields, "m_ApplyRangeAttenuation"),
                AffectDiffuse: Flag(fields, "m_AffectDiffuse"),
                AffectSpecular: Flag(fields, "m_AffectSpecular"),
                SpotShape: fields["m_SpotLightShape"] is int shape ? shape : throw new InvalidDataException("Invalid HDRP spot shape."),
                CastsShadows: castsShadows,
                ShadowDimmer: shadowDimmer,
                ShadowTintLinear: shadowTintLinear,
                PenumbraTint: penumbraTint,
                NormalBias: normalBias,
                SlopeBias: slopeBias,
                ShadowNearPlane: shadowNearPlane,
                ShadowFadeDistance: shadowFadeDistance,
                ShadowResolution: shadowResolution,
                ShadowMaskChannel: light.OcclusionMaskChannel,
                UseCustomSpotShadowCone: useCustomSpotShadowCone,
                CustomSpotShadowCone: customSpotShadowCone)
        };
    }

    private static int ReadHdrpShadowResolution(IDictionary fields, LightType kind, Scene3DHdrpFrameSettings frame)
    {
        int defaultRes = kind == LightType.Directional
            ? frame.ResolveDirectionalShadowResolution(2)
            : frame.ResolvePunctualShadowResolution(1);
        if (!fields.Contains("m_ShadowResolution") || fields["m_ShadowResolution"] is not IDictionary res)
            return defaultRes;
        bool useOverride = res.Contains("m_UseOverride") && Flag(res, "m_UseOverride");
        if (useOverride)
            return res.Contains("m_Override") && res["m_Override"] is int ov && ov > 0 ? ov : defaultRes;
        int level = res.Contains("m_Level") && res["m_Level"] is int lv ? lv : (kind == LightType.Directional ? 2 : 1);
        return kind == LightType.Directional
            ? frame.ResolveDirectionalShadowResolution(level)
            : frame.ResolvePunctualShadowResolution(level);
    }
}
