#nullable enable
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Pipelines;
using Mono.Cecil;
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
    private const string LegacyHdrpNamespace = "UnityEngine.Experimental.Rendering.HDPipeline";

    private static bool IsHdrpNamespace(string? ns) => ns is HdrpNamespace or LegacyHdrpNamespace;

    private const string Hdrp8PipelineHash = "151730E5936BA73E158096308F47B232";
    private const string Hdrp10PipelineHash = "1EA064293DB102474898D653FB8A2933";
    private const string Hdrp17Point3PipelineHash = "382FA3B7EA833DC0D91DA310E16AB7D5";
    private const string Hdrp17Point5PipelineHash = "7609AB7EA20BD1779ED3683351E665A2";
    private const string HdrpGlobalSettingsHash12 = "4688B12B380183ADDA1E70340CFE961C";
    private const string HdrpGlobalSettingsHash13 = "101477DFC89C408ABAE6B04F0823E0ED";
    private const string HdrpGlobalSettingsHash14 = "4AA3BCED95EE2A788E37E2BCD7D188F9";
    private const string HdrpGlobalSettingsHash17 = "51E738DF7DAED2400FC32DD96CFD2D8E";
    private const string VolumeHash8 = "8C328A0FFA03C1BCB9332BB39F4F8453";
    private const string VolumeHash12 = "506A03D4644966D4CBBAD2072683B26E";
    private const string VolumeHash13 = "737B3CD4E6A12BA8D9DB2FE2B614F203";
    private const string VolumeHash14 = "1362033CD491D66AD3CC206AF29CC0DE";
    private const string VolumeProfileHash8 = "4D51D5CCF37D2089BDFE827617B784FF";
    private const string VolumeProfileHash12 = "8205CCB80293B69BB9FD3D75144CD92C";
    private const string VolumeProfileHash13 = "2D9AC64A08F83218F5DCEBB3C31D2189";
    private const string VolumeProfileHash14 = "415316B9BBC4E339C901A46503E2790B";
    private const string HdrpCameraDataHash8 = "18E4F9DCE9165C4169FA83F4C204C773";
    private const string HdrpCameraDataHash10 = "A13C87E20220368726CB7E176FC9B656";
    private const string HdrpCameraDataHash12 = "6598BCBAE7776DD2EA56EE7108B28749";
    private const string HdrpCameraDataHash13 = "2E1513218E3CF2A5855357D90ED22778";
    private const string HdrpCameraDataHash14 = "689650811D52E92A175FC5017CD3780D";
    private const string HdrpCameraDataHash17 = "7D95497770B5D3AA3B18923246553401";
    private const string HdAdditionalLightDataHash8 = "DE6644FF66CC5C04D77C8799C1C725CE";
    private const string HdAdditionalLightDataHash10 = "48AA34FBBCA1A91D4E7CF36766830B6E";
    private const string HdAdditionalLightDataHash12 = "78915D746FB187E3673801A78E2A23E2";
    private const string HdAdditionalLightDataHash13 = "8A9403AD22E412545736E24704C6F43A";
    private const string HdAdditionalLightDataHash14 = "E303564AAFE0D9E38BD5FB97E633FBED";
    private const string HdAdditionalLightDataHash17 = "2618E991567AFA3BCF71BF8BA26DE4B7";
    private const string HdAdditionalLightDataHash17Point3 = "4134ADC5276EA652F53ECA5E2818C312";
    private const string HdAdditionalLightDataHash17Point5 = "A00CB902A0495B2CB5DF4F7385AEE217";
    private const string HdrpReflectionDataHash14 = "4B06BEB017A114E2C104F5C6EFC307CD";
    private const string VisualEnvironmentHash8 = "8BCBC0E2399EF99B70A8F633ACF93B38";
    private const string VisualEnvironmentHash12 = "1D2DBAFF4FF2E88201A776A17C92B0D8";
    private const string VisualEnvironmentHash13 = "06DAD793B14E56F7E74FAEA73DA530D8";
    private const string VisualEnvironmentHash14 = "5C17C888EBEA145BA89EB39B3D43B5DB";
    private const string VisualEnvironmentHash17 = "96A3AE2D29347D30012454F90883472A";
    private const string VisualEnvironmentHash17Point3 = "52F6166572718025EF675E1E3546E767";
    private const string HdriSkyHash8 = "F8093F0CD473FBF61AA6E2A7CB0F1FB3";
    private const string HdriSkyHash12 = "0F96DE91124B23CE65608038F917445B";
    private const string HdriSkyHash13 = "1C97651DC508A5CF6A8CBACEFAE8056B";
    private const string HdriSkyHash14 = "30CB5DC664965CA07732D087562B6B27";
    private const string HdriSkyHash17 = "1B8C5446649EEE1466C0D5039BDE2264";
    private const string PhysicallyBasedSkyHash8 = "D123268CC165ADE301F14BB5F94C926A";
    private const string PhysicallyBasedSkyHash12 = "43A1A1367ADC5F623160873E48A6558B";
    private const string PhysicallyBasedSkyHash13 = "C1E350E4B673D2FCF7EB81D0B963193A";
    private const string PhysicallyBasedSkyHash14 = "B0B03B9A5C665BC8F6F5C22D8DE26632";
    private const string PhysicallyBasedSkyHash17 = "5DE6C5C897714A746AF0FD1A8FE8980B";
    private const string GradientSkyHash8 = "96E638727E592D72FD7AFAE7937400EB";
    private const string GradientSkyHash12 = "DC8233822578EB9CA6408BBE40984633";
    private const string GradientSkyHash13 = "FA236259E1F00967AB39D5FAE8F9C503";
    private const string GradientSkyHash14 = "DB6118E60E373F9C361A4EAC322C563C";
    private const string IndirectLightingHash12 = "B0CF352571B5EE55EDF7C224453AECDD";
    private const string IndirectLightingHash13 = "E521FE1AD776B3AB4174E22CED8F91AF";
    private const string IndirectLightingHash14 = "569B008D5E16AC2B150193FB0F8BDBDC";
    private const string ExposureHash8 = "5173CE219C7CAAFD72D93F056351B0CC";
    private const string ExposureHash12 = "3F264A195CFE29DB8D8A91EDF5BD3C22";
    private const string ExposureHash13 = "3E4BBC503322E5042885093E9221EE00";
    private const string ExposureHash14 = "0363343DDEBC3A5B7B76284D9E6A39EA";
    private const string TonemappingHash8 = "0FE4EC057423FBEA60425BC1A639ADE6";
    private const string TonemappingHash12 = "05F3D346083D49C1A261E7D3B226394E";
    private const string TonemappingHash13 = "81CD1F7254EC90401738357995554251";
    private const string TonemappingHash14 = "576439E4EC96257377C83E3FB18A7D38";
    private const string ColorAdjustmentsHash8 = "6F29B049D6B6B18BEE23AAF2FE273E02";
    private const string ColorAdjustmentsHash12 = "5AF63F58FE0F1AFCA876D4FDBEC53ABE";
    private const string ColorAdjustmentsHash13 = "E316A5E8A52E6E230447A7F7744CA324";
    private const string ColorAdjustmentsHash14 = "84331C03802A1740266F8FFF107F8429";
    private const string ShadowSettingsHash8 = "7C6A1EF31ABF17042DA495CE87EF39EA";
    private const string ShadowSettingsHash12 = "A1554FC0AFFC1E99AD3011A4998FBE41";
    private const string ShadowSettingsHash13 = "2AE4C5F5054DCB8899852A3A022C4DD1";
    private const string ShadowSettingsHash14 = "A5B008DCF3E82B568C0B84066AEF8FC9";
    private const string FogHash8 = "626895A2D861D1207A752E95BF39DF34";
    private const string FogHash12 = "B8A11D4C86E1C51B5614CD92EAC715F5";
    private const string FogHash13 = "DA864466262540C72480D61CFE9900A4";
    private const string FogHash14 = "858BB6FAD6CC40C4869A8439D250F62F";
    private const string FogHash17 = "35796D3E4B54C3625FC950FE28032487";
    private const string FogHash17Point5 = "832BE9DD8D8A78AA6D80B6239227DDBA";
    private const string BloomHash8 = "8B715CDAB4171622D4F4F44D4E1084E5";
    private const string BloomHash12 = "1B6BBA0A2675D24920A42F21E5E90D32";
    private const string BloomHash13 = "370BE7AF90A2C7EA54373D5235FD3DE2";
    private const string BloomHash14 = "D9F8AC82B6A20281CD7EFEA199C0D1FE";
    private const string VignetteHash8 = "053483974E66C52A914376876E6226A5";
    private const string VignetteHash12 = "D28D49085E5552982419B3AE1D09B2C6";
    private const string VignetteHash13 = "3BF3D2CEC6AE4F1D4DA797EB4F0A591F";
    private const string VignetteHash14 = "B807216D90FEDB10E3AB12AE40F5E883";
    private const string AoHash8 = "AC628A1F4F225C3FBAC27618790A68AD";
    private const string AoHash12 = "8924622D07BC30C18619FE755A532FCB";
    private const string AoHash13 = "33593F7ADDE46934D0021AF4E5732A18";
    private const string AoHash14 = "147A84D1A8F1960E6368513ECB824084";
    private const string ContactShadowsHash8 = "06E5F29D6E60B9717295873300143B70";
    private const string ContactShadowsHash13 = "80F119DDF4D60296F5B37339ED7B088A";
    private const string ContactShadowsHash14 = "4EE522268A4A674C67AE84FED33C642A";
    private const string ContactShadowsHash17Point5 = "45AA7A37329DD4BFB193A1D43FAB8C5F";
    private const string DecalProjectorHash7 = "996BAE7400CE00EE0F2D6A28614C9BC1";
    private const string DecalProjectorHash10 = "468F1B53C774D3339641AAD77135F1C9";
    private const string DecalProjectorHash12 = "02DE488C37A830507B1C6EEF802C6199";
    private const string DecalProjectorHash13 = "4BBF364F2DBB8476C3E9CFE9FDCF2F7C";
    private const string DecalProjectorHash14 = "F54EDFE04581A382A1C52F26B9FB69E1";
    private const string DecalProjectorHash17 = "5703BF7907EE8E6717F6D5D44D8C4838";
    private const string DiffusionProfileHash8 = "6F30920998EDAD31EA49EDB6EFC5F036";
    private const string DiffusionProfileHash12 = "50387F1B1E578EF85F19B702B5E05273";
    private const string DiffusionProfileHash13 = "85C1D08BBB91988E0B09ED40701C2D78";
    private const string DiffusionProfileHash14 = "5E89DEE8842B55780D1A95E840F0DEAF";
    private const string DiffusionProfileHash17 = "24A9E2F02CC959B2CAC7934F2C58D97A";
    private const string DiffusionProfileHash17Point3 = "DD73DCF9BD6E40A1D1514E84B299AFDE";
    private const string DiffusionProfileListHash = "9258B26275630971C0268E8AFA3C666D";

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
        Vec3 ProxyBoxSizeLocal,
        float ProxySphereRadiusLocal,
        Vec3 CapturePositionProxySpace,
        int? Importance,
        PPtr<Texture> BakedTexture,
        PPtr<Texture> CustomTexture);

    private SceneCameraData ReadHdrpScene(SerializedFile[] files, List<CameraSource> sources,
        Scene3DCameraInfo[] cameras, List<Scene3DLightInfo> lights, List<Scene3DReflectionProbeInfo>? reflectionProbes,
        SerializedFile player, MonoBehaviour pipeline, MonoScript pipelineScript,
        SettingProvenance pipelineProvenance = SettingProvenance.SerializedProven,
        List<ResolvedPipelineConflict>? pipelineConflicts = null,
        string? chosenSource = null,
        PlayerSettingsMetadata playerMetadata = default)
    {
        var globalRef = PlayerRenderPipelineSettings.ReadGlobalSettings(player, typeTrees, HdrpFrameSettings.PipelineType)
            ?? PlayerRenderPipelineSettings.ReadGlobalSettings(player, typeTrees, HdrpFrameSettings.LegacyPipelineType);
        MonoBehaviour? globals = null;
        MonoScript? script = null;
        HdrpFrameSettings defaults;
        if (globalRef != null && !globalRef.IsNull)
        {
            globals = Resolve(player, globalRef);
            script = Script(globals);
            if (script is not { m_ClassName: "HDRenderPipelineGlobalSettings" } || !IsHdrpNamespace(script.m_Namespace))
                throw new InvalidDataException("The player's HDRP global settings reference has the wrong type.");
            defaults = ReadHdrpFrameSettingsWithVersionSupport(pipeline, pipelineScript, globals, script);
        }
        else if (TryFindHdrpGlobalSettings(files, player, pipeline, out globals, out script))
        {
            defaults = ReadHdrpFrameSettingsWithVersionSupport(pipeline, pipelineScript, globals!, script!);
        }
        else if (TryReadHdrp7Or9FrameSettings(pipeline, pipelineScript, out var hdrp7Or9Defaults))
        {
            defaults = hdrp7Or9Defaults;
        }
        else if (TryReadHdrp8FrameSettings(pipeline, pipelineScript, out var hdrp8Defaults))
        {
            var (litMode8, litProv8) = ReadHdrpAssetLitShaderMode(pipeline, pipelineScript);
            defaults = hdrp8Defaults with
            {
                Capabilities = hdrp8Defaults.Capabilities with
                {
                    SupportedLitShaderMode = litMode8,
                    Provenance = litProv8 != SettingProvenance.Default ? litProv8 : SettingProvenance.SerializedProven
                }
            };
        }
        else if (TryReadHdrp10FrameSettings(pipeline, pipelineScript, out var hdrp10Defaults))
        {
            defaults = hdrp10Defaults;
        }
        else
        {
            throw new InvalidDataException("The player's HDRP global settings are unavailable.");
        }
        var conflicts = pipelineConflicts != null
            ? new List<ResolvedPipelineConflict>(pipelineConflicts)
            : new List<ResolvedPipelineConflict>();
        int assetLitShaderMode = defaults.Capabilities.SupportedLitShaderMode;
        SettingProvenance assetProvenance = defaults.Capabilities.Provenance != SettingProvenance.Default
            ? defaults.Capabilities.Provenance
            : pipelineProvenance;
        Scene3DHdrpFrameSettings? active = null;
        string activeCameraName = string.Empty;
        bool activeIsMain = false;
        for (int i = 0; i < sources.Count; i++)
        {
            var source = sources[i];
            var (cameraFields, cameraData, hdPhysical) = ReadHdrpCameraDataWithPhysical(source.Owner, source.Transform);
            var updatedLens = EnrichPhysicalLensExposure(source.Info.Lens, source.Owner, hdPhysical);
            if (cameraData.HasValue)
            {
                var perCamFrame = ResolveCameraFrameSettings(defaults, cameraFields, source.Info.Name) with
                {
                    SupportedLitShaderMode = assetLitShaderMode,
                    Provenance = assetProvenance
                };
                var resolvedCamData = cameraData.Value with
                {
                    SubsurfaceSampleBudget = perCamFrame.SubsurfaceSampleBudget,
                    SupportedLitShaderMode = assetLitShaderMode,
                    Provenance = cameraData.Value.Provenance != SettingProvenance.Default
                        ? cameraData.Value.Provenance
                        : assetProvenance,
                    FrameSettingsOverride = perCamFrame
                };
                var resolvedPath = RenderPathKindMapping.ResolveHdrpCameraPath(
                    resolvedCamData.CameraLitShaderMode,
                    assetLitShaderMode);
                cameras[i] = source.Info with
                {
                    Lens = updatedLens,
                    Hdrp = resolvedCamData,
                    RenderingPath = resolvedPath,
                    SettingsProvenance = CombineProvenance(source.Info.SettingsProvenance, resolvedCamData.Provenance)
                };
            }
            else
            {
                cameras[i] = source.Info with
                {
                    Lens = updatedLens,
                    RenderingPath = RenderPathKindMapping.FromHdrpSupportedLitShaderMode(assetLitShaderMode)
                };
            }

            if (!source.Info.IsActive) continue;
            var settings = cameras[i].Hdrp?.FrameSettingsOverride ?? (ResolveCameraFrameSettings(defaults, cameraFields, source.Info.Name) with
            {
                SupportedLitShaderMode = assetLitShaderMode,
                Provenance = assetProvenance
            });
            if (!active.HasValue)
            {
                active = settings;
                activeCameraName = source.Info.Name;
                activeIsMain = source.Info.IsMain;
            }
            else if (active.Value != settings)
            {
                if (source.Info.IsMain && !activeIsMain)
                {
                    conflicts.Add(new ResolvedPipelineConflict(
                        "HdrpCameraFrameSettings",
                        $"Active HDRP cameras have differing frame settings; selected main camera '{source.Info.Name}' over '{activeCameraName}'.",
                        ChosenSource: source.Info.Name,
                        IgnoredSource: activeCameraName));
                    active = settings;
                    activeCameraName = source.Info.Name;
                    activeIsMain = true;
                }
                else
                {
                    conflicts.Add(new ResolvedPipelineConflict(
                        "HdrpCameraFrameSettings",
                        $"Active HDRP camera '{source.Info.Name}' uses differing frame settings from '{activeCameraName}'; preserving per-camera data and using '{activeCameraName}' as scene default.",
                        ChosenSource: activeCameraName,
                        IgnoredSource: source.Info.Name));
                }
            }
        }
        var frame = active ?? (defaults.ForCamera(null) with
        {
            SupportedLitShaderMode = assetLitShaderMode,
            Provenance = assetProvenance
        });
        var vectors = new Dictionary<string, Vec4>(StringComparer.Ordinal)
        {
            ["_EnableLightLayers"] = new(frame.LightLayers ? 1 : 0, 0, 0, 0),
            ["_EnableDecals"] = new(frame.Decals ? 1 : 0, 0, 0, 0)
        };
        var lightIndices = new Dictionary<(string, long), int>();
        var fogComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var localVolumetricFogComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var planarProbeComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var volumeComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var reflectionComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var decalProjectorComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        for (int i = 0; i < lights.Count; i++)
        {
            var l = lights[i];
            bool isBakedOnly = l.IsBaked
                ? l.BakingOutputLightmapType == LightBakingOutput.Baked
                    || (l.BakingOutputLightmapType == LightBakingOutput.Realtime && l.Lightmapping == LightBakingOutput.Baked)
                : l.Lightmapping == LightBakingOutput.Baked;
            if (l.IsEnabled && float.IsFinite(l.Intensity) && l.Intensity > 0f && !isBakedOnly)
            {
                lightIndices[(Scene3DSceneBuilder.NormalizeSceneFileName(l.SourceFileName), l.LightPathId)] = i;
            }
        }
        var diffusionProfileComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        bool capturedDirPcss = false;
        int capturedDirBlockerSamples = 0;
        int capturedDirFilterSamples = 0;
        float capturedDirMinFilterSize = 0f;
        float capturedDirAngularDiameter = Scene3DHdrpLight.DefaultAngularDiameter;
        bool capturedFilterQuality = false;
        int capturedDirFilteringQuality = 0;
        int capturedPunctualFilteringQuality = 0;
        int capturedAreaFilteringQuality = 0;
        if (TryReadFields(pipeline, pipelineScript, out var pipelineAssetFields) && pipelineAssetFields != null
            && pipelineAssetFields.Contains("m_RenderPipelineSettings") && pipelineAssetFields["m_RenderPipelineSettings"] is IDictionary assetRps
            && assetRps.Contains("hdShadowInitParams") && assetRps["hdShadowInitParams"] is IDictionary assetShadowInit)
        {
            int dirQ = ReadOptionalInt(assetShadowInit, "directionalLightFilteringQuality", -1);
            int puncQ = ReadOptionalInt(assetShadowInit, "punctualLightFilteringQuality", -1);
            int areaQ = ReadOptionalInt(assetShadowInit, "areaLightFilteringQuality", -1);
            if (dirQ < 0)
            {
                dirQ = ReadOptionalInt(assetShadowInit, "shadowFilteringQuality", -1);
            }
            if (dirQ >= 0 || puncQ >= 0 || areaQ >= 0)
            {
                capturedFilterQuality = true;
                capturedDirFilteringQuality = dirQ >= 0 ? dirQ : 1;
                capturedPunctualFilteringQuality = puncQ >= 0 ? puncQ : 1;
                capturedAreaFilteringQuality = areaQ >= 0 ? areaQ : 1;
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
                if (componentScript is { m_ClassName: "HDAdditionalLightData" } && IsHdrpNamespace(componentScript.m_Namespace))
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (!component.m_GameObject.IsNull)
                    {
                        var owner = Resolve(file, component.m_GameObject);
                        string normalizedOwnerFile = Scene3DSceneBuilder.NormalizeSceneFileName(owner.assetsFile.fileName);
                        foreach (var ptr in owner.m_Components)
                        {
                            if (ptr.m_FileID == 0 && lightIndices.TryGetValue((normalizedOwnerFile, ptr.m_PathID), out int index))
                            {
                                var lightRotLH = WorldRotation(TransformOf(owner));
                                var rightLH = Vec3.Normalize(Vec3.Transform(Vec3.UnitX, lightRotLH));
                                var upLH = Vec3.Normalize(Vec3.Transform(Vec3.UnitY, lightRotLH));
                                Scene3DAssetRef lightCookieRef = Scene3DAssetRef.Empty;
                                float? lightCookieWidth = null;
                                float? lightCookieHeight = null;
                                Vec2? lightAreaSize = null;
                                float? lightShapeRadius = null;
                                if (owner.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var lightObjInfo)
                                    && lightObjInfo.classID == (int)ClassIDType.Light)
                                {
                                    var lightObj = ObjectAt<Light>(owner.assetsFile, ptr.m_PathID);
                                    if (lightObj.m_Cookie is { IsNull: false } cookiePtr)
                                        lightCookieRef = ResolveTextureRef(owner.assetsFile, cookiePtr);
                                    if (lightObj.m_AreaSize.X > 0f || lightObj.m_AreaSize.Y > 0f)
                                        lightAreaSize = new Vec2(lightObj.m_AreaSize.X, lightObj.m_AreaSize.Y);
                                    if (lightObj.m_ShapeRadius > 0f)
                                        lightShapeRadius = lightObj.m_ShapeRadius;
                                    if (lightObj.m_Type == LightType.Directional)
                                    {
                                        if (lightObj.m_CookieSize2D.X > 0f && lightObj.m_CookieSize2D.Y > 0f)
                                        {
                                            lightCookieWidth = lightObj.m_CookieSize2D.X;
                                            lightCookieHeight = lightObj.m_CookieSize2D.Y;
                                        }
                                        else if (lightObj.m_CookieSize > 0f)
                                        {
                                            lightCookieWidth = lightObj.m_CookieSize;
                                            lightCookieHeight = lightObj.m_CookieSize;
                                        }
                                    }
                                    if (lightObj.HasSerializedLightUnit && lightObj.m_LightUnit >= 0)
                                    {
                                        lights[index] = lights[index] with
                                        {
                                            LightUnit = lightObj.m_LightUnit,
                                            LuxAtDistance = float.IsFinite(lightObj.m_LuxAtDistance) && lightObj.m_LuxAtDistance > 0f
                                                ? lightObj.m_LuxAtDistance
                                                : 1f,
                                            EnableSpotReflector = lightObj.m_EnableSpotReflector
                                        };
                                    }
                                }
                                try
                                {
                                    var hdFields = ReadHdrpLightFields(component, componentScript);
                                    lights[index] = ReadHdrpLight(
                                        lights[index],
                                        hdFields,
                                        frame,
                                        rightLH,
                                        upLH,
                                        lightCookieRef,
                                        p => ResolveTextureRef(component.assetsFile, p),
                                        component.assetsFile,
                                        lightCookieWidth,
                                        lightCookieHeight,
                                        lightAreaSize,
                                        lightShapeRadius);
                                    if (lights[index].Kind == LightType.Directional && !capturedDirPcss)
                                    {
                                        int blockerSamples = ReadOptionalInt(hdFields, "m_DirLightPCSSBlockerSampleCount",
                                            ReadOptionalInt(hdFields, "m_BlockerSampleCount", 0));
                                        int filterSamples = ReadOptionalInt(hdFields, "m_DirLightPCSSFilterSampleCount",
                                            ReadOptionalInt(hdFields, "m_FilterSampleCount", 0));
                                        float minFilterSize = ReadOptionalFloat(hdFields, "m_DirLightPCSSMinFilterSizeTexels",
                                            ReadOptionalFloat(hdFields, "m_MinFilterSize",
                                                ReadOptionalFloat(hdFields, "m_MinFilterSizeForShadowHardness", -1f)));
                                        float angDiam = lights[index].Hdrp?.AngularDiameter ?? Scene3DHdrpLight.DefaultAngularDiameter;
                                        if (blockerSamples > 0 || filterSamples > 0 || minFilterSize >= 0f
                                            || hdFields.Contains("m_AngularDiameter"))
                                        {
                                            capturedDirPcss = true;
                                            capturedDirBlockerSamples = Math.Max(0, blockerSamples);
                                            capturedDirFilterSamples = Math.Max(0, filterSamples);
                                            capturedDirMinFilterSize = minFilterSize >= 0f && float.IsFinite(minFilterSize) ? minFilterSize : 0.5f;
                                            capturedDirAngularDiameter = angDiam;
                                        }
                                    }
                                }
                                catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
                                {
                                    Logger.Warning($"HDRP additional light data '{component.assetsFile.fileName}#{component.m_PathID}' could not be read: {ex.Message}");
                                }
                            }
                        }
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
                if (componentScript is { m_ClassName: "HDAdditionalReflectionData" } && IsHdrpNamespace(componentScript.m_Namespace))
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (!component.m_GameObject.IsNull)
                        reflectionComponents.Add((component, componentScript));
                    continue;
                }
                if (componentScript is { m_ClassName: "PlanarReflectionProbe" } && IsHdrpNamespace(componentScript.m_Namespace))
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (component.m_Enabled != 0 && !component.m_GameObject.IsNull && IsActive(Resolve(file, component.m_GameObject)))
                        planarProbeComponents.Add((component, componentScript));
                    continue;
                }
                if (componentScript is { m_ClassName: "LocalVolumetricFog" or "DensityVolume" } && IsHdrpNamespace(componentScript.m_Namespace))
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (component.m_Enabled != 0 && !component.m_GameObject.IsNull && IsActive(Resolve(file, component.m_GameObject)))
                        localVolumetricFogComponents.Add((component, componentScript));
                    continue;
                }
                if (componentScript is { m_ClassName: "DecalProjector" } && IsHdrpNamespace(componentScript.m_Namespace))
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (component.m_Enabled != 0 && !component.m_GameObject.IsNull && IsActive(Resolve(file, component.m_GameObject)))
                        decalProjectorComponents.Add((component, componentScript));
                    continue;
                }
                if (componentScript is { m_ClassName: "DiffusionProfileSettings" } && IsHdrpNamespace(componentScript.m_Namespace))
                {
                    component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    diffusionProfileComponents.Add((component, componentScript));
                    continue;
                }
                if (componentScript is not { m_Namespace: "AtmosphericHeightFog", m_ClassName: "HeightFogGlobal" or "HeightFogOverride" }) continue;
                component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                if (component.m_Enabled == 0 || component.m_GameObject.IsNull || !IsActive(Resolve(file, component.m_GameObject))) continue;
                fogComponents.Add((component, componentScript));
            }
        }

        if (capturedFilterQuality)
        {
            vectors["_HdrpShadowFilterParams"] = new(
                capturedDirFilteringQuality,
                capturedPunctualFilteringQuality,
                capturedAreaFilteringQuality,
                1f);
        }
        if (capturedDirPcss)
        {
            vectors["_HdrpDirPcssParams"] = new(
                capturedDirBlockerSamples,
                capturedDirFilterSamples,
                capturedDirMinFilterSize,
                capturedDirAngularDiameter);
        }

        // When cameras exist, cameras without HDAdditionalCameraData default to layer 0 (1u).
        // For additive sub-scenes with no cameras, include all volume layers so global scene volumes remain active.
        var hdrpVolumes = ReadHdrpVolumeStack(files, pipeline, pipelineScript, globals, script, volumeComponents,
            diffusionProfileComponents, defaultVolumeLayerMask: cameras.Length == 0 ? uint.MaxValue : 1u);

        if (reflectionProbes != null && reflectionComponents.Count > 0)
        {
            ApplyHdrpReflectionProbes(reflectionProbes, reflectionComponents);
        }

        var decalProjectors = decalProjectorComponents.Count > 0
            ? ReadHdrpDecalProjectors(decalProjectorComponents)
            : Array.Empty<Scene3DHdrpDecalProjectorInfo>();

        var planarProbes = planarProbeComponents.Count > 0
            ? ReadHdrpPlanarReflectionProbes(planarProbeComponents)
            : Array.Empty<Scene3DPlanarProbeInfo>();

        var localVolumetricFogs = localVolumetricFogComponents.Count > 0
            ? ReadHdrpLocalVolumetricFogs(localVolumetricFogComponents)
            : Array.Empty<Scene3DLocalVolumetricFogInfo>();

        Scene3DHeightFog? fog = null;
        try { fog = ReadHeightFog(fogComponents, vectors); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            Logger.Warning($"Atmospheric height fog could not be prepared: {ex.Message}");
        }
        var hdrpDescriptor = new RenderPipelineDescriptor
        {
            Family = RenderPipelineFamily.Hdrp,
            DisplayName = PlayerRenderPipelineSettings.HighDefinition,
            Generation = frame.HdrpGeneration.ToString(System.Globalization.CultureInfo.InvariantCulture),
            RenderingPath = RenderPathKindMapping.FromHdrpSupportedLitShaderMode(frame.SupportedLitShaderMode),
            ColorSpace = string.IsNullOrWhiteSpace(playerMetadata.ColorSpaceName) ? "Unknown" : playerMetadata.ColorSpaceName,
            Platform = playerMetadata.Platform != BuildTarget.NoTarget && playerMetadata.Platform != BuildTarget.UnknownPlatform
                ? playerMetadata.Platform
                : player.m_TargetPlatform,
            ActiveQualityLevelIndex = playerMetadata.ActiveQualityIndex,
            ActiveQualityLevelName = playerMetadata.ActiveQualityName,
            QualityOverrideActive = playerMetadata.QualityOverrideActive,
            PipelineAssetName = pipeline.m_Name,
            PipelineScriptClassName = pipelineScript.m_ClassName,
            GlobalSettingsName = globals?.m_Name,
            Conflicts = conflicts,
            Diagnostics = chosenSource != null ? [$"Selected via {chosenSource}"] : Array.Empty<string>(),
            SignatureFiles = CollectSignatureFiles(files, player, pipeline.assetsFile, globals?.assetsFile)
        };
        return new(cameras, null, [], vectors, ActiveRenderPipeline: PlayerRenderPipelineSettings.HighDefinition,
            HdrpSettings: frame, HeightFog: fog, HdrpVolumes: hdrpVolumes, HdrpDecalProjectors: decalProjectors,
            PipelineDescriptor: hdrpDescriptor,
            EnvironmentProvenance: pipelineProvenance)
        {
            PlanarReflectionProbes = planarProbes,
            LocalVolumetricFogs = localVolumetricFogs
        };
    }

    private Scene3DHdrpVolumeStack ReadHdrpVolumeStack(
        SerializedFile[] sceneFiles,
        MonoBehaviour pipeline,
        MonoScript pipelineScript,
        MonoBehaviour? globals,
        MonoScript? globalScript,
        List<(MonoBehaviour Component, MonoScript Script)> volumeComponents,
        List<(MonoBehaviour Component, MonoScript Script)> sceneDiffusionProfiles,
        uint defaultVolumeLayerMask)
    {
        Scene3DHdrpVolume? defaultProfile = null;
        int lensAttenuationMode = 0;
        var allDiffusionProfiles = new List<Scene3DHdrpDiffusionProfile>();
        var seenDiffusionHashes = new HashSet<uint>();

        void TryAddDiffusionProfile(MonoBehaviour dpComp, MonoScript? dpScript = null)
        {
            try
            {
                dpScript ??= dpComp.m_Script.IsNull ? null : Script(dpComp);
                if (dpScript is not { m_ClassName: "DiffusionProfileSettings" } || !IsHdrpNamespace(dpScript.m_Namespace))
                    return;
                if (ReadDiffusionProfile(dpComp, dpScript) is { Hash: > 0 } dp && seenDiffusionHashes.Add(dp.Hash))
                {
                    allDiffusionProfiles.Add(dp);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"HDRP DiffusionProfileSettings '{dpComp.assetsFile.fileName}#{dpComp.m_PathID}' could not be read: {ex.Message}");
            }
        }

        void TryAddDiffusionProfilePtr(SerializedFile ownerFile, PPtr<MonoBehaviour> ptr)
        {
            if (ptr.IsNull) return;
            try
            {
                TryAddDiffusionProfile(Resolve(ownerFile, ptr));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"HDRP DiffusionProfileSettings reference '{ownerFile.fileName}' ({ptr.m_FileID}:{ptr.m_PathID}) could not be resolved: {ex.Message}");
            }
        }

        try
        {
            if (globals != null && globalScript != null)
            {
                var (defaultProfilePtr, lensMode, globalDpPtrs) = ReadHdrpGlobalSettingsRefs(globals, globalScript);
                lensAttenuationMode = lensMode;
                if (!defaultProfilePtr.IsNull)
                {
                    var profileObj = Resolve(globals.assetsFile, defaultProfilePtr);
                    defaultProfile = ReadHdrpVolumeProfile(profileObj, isGlobal: true, priority: float.NegativeInfinity,
                        weight: 1f, blendDistance: 0f, layer: 0, colliders: null, TryAddDiffusionProfilePtr);
                }
                for (int i = 0; i < globalDpPtrs.Count; i++)
                {
                    TryAddDiffusionProfilePtr(globals.assetsFile, globalDpPtrs[i]);
                }
            }
            else
            {
                // HDRP 7/9 (Unity 2019.x), HDRP 8 (Unity 2020.1) & HDRP 10 (Unity 2020.3): default VolumeProfile,
                // lens attenuation, and DiffusionProfileSettingsList live directly on HDRenderPipelineAsset
                // (no HDRenderPipelineGlobalSettings asset).
                var (defaultProfilePtr, lensMode, legacyDpPtrs) =
                    IsHdrp7Or9Asset(pipeline)
                        ? ReadHdrp7Or9PipelineVolumeRefs(pipeline, pipelineScript)
                        : (HasLayout(pipeline, Hdrp8PipelineHash) || IsHdrp8Asset(pipeline))
                            ? ReadHdrp8PipelineVolumeRefs(pipeline, pipelineScript)
                            : ReadHdrp10PipelineVolumeRefs(pipeline, pipelineScript);
                lensAttenuationMode = lensMode;
                if (!defaultProfilePtr.IsNull)
                {
                    var profileObj = Resolve(pipeline.assetsFile, defaultProfilePtr);
                    defaultProfile = ReadHdrpVolumeProfile(profileObj, isGlobal: true, priority: float.NegativeInfinity,
                        weight: 1f, blendDistance: 0f, layer: 0, colliders: null, TryAddDiffusionProfilePtr);
                }
                for (int i = 0; i < legacyDpPtrs.Count; i++)
                {
                    TryAddDiffusionProfilePtr(pipeline.assetsFile, legacyDpPtrs[i]);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            Logger.Warning($"HDRP default volume profile could not be read: {ex.Message}");
        }

        // HDRP 17 optional per-quality-level default VolumeProfile override + asset DiffusionProfileSettings
        try
        {
            if (TryReadFields(pipeline, pipelineScript, out var pipelineFields) && pipelineFields != null)
            {
                if (pipelineFields.Contains("m_VolumeProfile"))
                {
                    var assetProfilePtr = Pointer<MonoBehaviour>(pipelineFields["m_VolumeProfile"], pipeline.assetsFile);
                    if (!assetProfilePtr.IsNull)
                    {
                        var assetProfileObj = Resolve(pipeline.assetsFile, assetProfilePtr);
                        var assetProfile = ReadHdrpVolumeProfile(assetProfileObj, isGlobal: true, priority: float.NegativeInfinity,
                            weight: 1f, blendDistance: 0f, layer: 0, colliders: null, TryAddDiffusionProfilePtr);
                        if (assetProfile != null)
                        {
                            defaultProfile = defaultProfile == null
                                ? assetProfile
                                : MergeVolumeOverrides(defaultProfile, assetProfile);
                        }
                    }
                }
                if (pipelineFields.Contains("diffusionProfileSettings"))
                {
                    var assetDpPtr = Pointer<MonoBehaviour>(pipelineFields["diffusionProfileSettings"], pipeline.assetsFile);
                    TryAddDiffusionProfilePtr(pipeline.assetsFile, assetDpPtr);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            Logger.Warning($"HDRP pipeline asset volume profile override could not be read: {ex.Message}");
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
                var parsed = ReadHdrpVolumeProfile(profile, isGlobal, safePriority, weight, safeBlend, layer, colliders, TryAddDiffusionProfilePtr);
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

        // Collect any standalone DiffusionProfileSettings assets already present in scene files or globals/pipeline file.
        for (int i = 0; i < sceneDiffusionProfiles.Count; i++)
        {
            TryAddDiffusionProfile(sceneDiffusionProfiles[i].Component, sceneDiffusionProfiles[i].Script);
        }
        CollectDiffusionProfilesInFile(globals?.assetsFile ?? pipeline.assetsFile, TryAddDiffusionProfile);

        // HDRP's GPU diffusion profile table has 15 active slots (slots 1..15, slot 0 reserved for neutral default).
        Scene3DHdrpDiffusionProfile[]? finalProfiles = null;
        if (allDiffusionProfiles.Count > 0)
        {
            const int HdrpGpuDiffusionSlotCount = 15;
            if (allDiffusionProfiles.Count > HdrpGpuDiffusionSlotCount)
            {
                var referencedHashes = CollectActiveMaterialDiffusionProfileHashes(sceneFiles);
                Logger.Warning(
                    $"HDRP scene declares {allDiffusionProfiles.Count} unique DiffusionProfileSettings assets, exceeding the {HdrpGpuDiffusionSlotCount}-slot GPU table. Prioritizing {referencedHashes.Count} hashes referenced by loaded materials.");
                var prioritized = new List<Scene3DHdrpDiffusionProfile>(HdrpGpuDiffusionSlotCount);
                for (int i = 0; i < allDiffusionProfiles.Count && prioritized.Count < HdrpGpuDiffusionSlotCount; i++)
                {
                    if (referencedHashes.Contains(allDiffusionProfiles[i].Hash))
                        prioritized.Add(allDiffusionProfiles[i]);
                }
                for (int i = 0; i < allDiffusionProfiles.Count && prioritized.Count < HdrpGpuDiffusionSlotCount; i++)
                {
                    if (!referencedHashes.Contains(allDiffusionProfiles[i].Hash))
                        prioritized.Add(allDiffusionProfiles[i]);
                }
                finalProfiles = prioritized.ToArray();
            }
            else
            {
                finalProfiles = allDiffusionProfiles.ToArray();
            }
        }

        // OrderBy is stable, matching Unity VolumeManager registration order for tied priorities.
        var sorted = parsedVolumes.OrderBy(static v => v.Priority).Select(static v => v.Volume).ToArray();
        return new Scene3DHdrpVolumeStack(
            defaultProfile,
            sorted,
            lensAttenuationMode,
            defaultVolumeLayerMask,
            finalProfiles);
    }

    private static HashSet<uint> CollectActiveMaterialDiffusionProfileHashes(SerializedFile[] files)
    {
        var hashes = new HashSet<uint>();
        for (int f = 0; f < files.Length; f++)
        {
            var file = files[f];
            if (file?.Objects == null) continue;
            for (int i = 0; i < file.Objects.Count; i++)
            {
                if (file.Objects[i] is not Material mat || mat.m_SavedProperties == null) continue;
                var ints = mat.m_SavedProperties.m_Ints;
                if (ints != null)
                {
                    for (int k = 0; k < ints.Length; k++)
                    {
                        if (string.Equals(ints[k].Key, "_DiffusionProfileHash", StringComparison.Ordinal) && ints[k].Value != 0)
                            hashes.Add(unchecked((uint)ints[k].Value));
                    }
                }
                var floats = mat.m_SavedProperties.m_Floats;
                if (floats != null)
                {
                    for (int k = 0; k < floats.Length; k++)
                    {
                        if (string.Equals(floats[k].Key, "_DiffusionProfileHash", StringComparison.Ordinal) && floats[k].Value != 0f)
                            hashes.Add(unchecked((uint)BitConverter.SingleToInt32Bits(floats[k].Value)));
                    }
                }
            }
        }
        return hashes;
    }

    internal static Scene3DHdrpDiffusionProfile ReadMaterialDiffusionProfile(
        SerializedFile materialFile, uint hash, System.Threading.CancellationToken cancellation)
    {
        SerializedFile[] loadedSnapshot;
        lock (materialFile.assetsManager.loadLock)
        {
            loadedSnapshot = materialFile.assetsManager.assetsFileList.ToArray();
        }
        var files = loadedSnapshot
            .Where(file => file != null && UnityPlayerScope.IsSamePlayer(materialFile.originalPath, file.originalPath))
            .Prepend(materialFile)
            .Distinct()
            .ToArray();
        using var reader = new SceneCameraReader(null, materialFile.assetsManager.TypeTreeStore, cancellation, alreadyOpenFiles: files);
        foreach (var file in files)
        {
            cancellation.ThrowIfCancellationRequested();
            bool hasKnownHash = file.m_Types?.Any(type =>
                type.m_OldTypeHash is { Length: > 0 } bytes && IsDiffusionProfileLayout(Convert.ToHexString(bytes))) == true;
            var scriptsByType = hasKnownHash ? null : new Dictionary<SerializedType, MonoScript?>();
            foreach (var info in file.m_Objects)
            {
                if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
                bool matchedHash = info.serializedType?.m_OldTypeHash is { Length: > 0 } bytes
                    && IsDiffusionProfileLayout(Convert.ToHexString(bytes));
                MonoBehaviour? component = null;
                MonoScript? script = null;
                if (!matchedHash)
                {
                    scriptsByType ??= new Dictionary<SerializedType, MonoScript?>();
                    script = reader.ComponentScript(file, info, scriptsByType, out component);
                    if (script is not { m_ClassName: "DiffusionProfileSettings" } || !IsHdrpNamespace(script.m_Namespace))
                        continue;
                }
                component ??= reader.ObjectAt<MonoBehaviour>(file, info.m_PathID);
                script ??= reader.Script(component);
                if (reader.ReadDiffusionProfile(component, script) is { } profile && profile.Hash == hash)
                    return profile;
            }
        }
        throw new InvalidDataException($"HDRP diffusion profile {hash:X8} is missing from the loaded assets.");
    }

    private static bool IsDiffusionProfileLayout(string hash) => hash is DiffusionProfileHash8 or DiffusionProfileHash12
        or DiffusionProfileHash13 or DiffusionProfileHash14 or DiffusionProfileHash17 or DiffusionProfileHash17Point3;

    private void CollectDiffusionProfilesInFile(SerializedFile file, Action<MonoBehaviour, MonoScript?> addProfile)
    {
        var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
        foreach (var info in file.m_Objects)
        {
            if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
            token.ThrowIfCancellationRequested();
            if (info.serializedType?.m_OldTypeHash is { Length: > 0 } hashBytes)
            {
                string hash = Convert.ToHexString(hashBytes);
                if (IsDiffusionProfileLayout(hash))
                {
                    var comp = ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    addProfile(comp, null);
                    continue;
                }
            }
            var compScript = ComponentScript(file, info, scriptsByType, out var loaded);
            if (compScript is { m_ClassName: "DiffusionProfileSettings" } && IsHdrpNamespace(compScript.m_Namespace))
            {
                loaded ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                addProfile(loaded, compScript);
            }
        }
    }

    private (PPtr<MonoBehaviour> DefaultProfile, int LensAttenuationMode, List<PPtr<MonoBehaviour>> DiffusionProfilePtrs) ReadHdrpGlobalSettingsRefs(
        MonoBehaviour globals,
        MonoScript globalScript)
    {
        var dpPtrs = new List<PPtr<MonoBehaviour>>();
        if (TryReadFields(globals, globalScript, out var fields) && fields != null)
        {
            var ptr = new PPtr<MonoBehaviour>(0, 0, globals.assetsFile);
            if (HdrpFrameSettings.FindManagedReferenceData(fields, "HDRPDefaultVolumeProfileSettings") is { } volRefData
                && volRefData.Contains("m_VolumeProfile"))
            {
                ptr = Pointer<MonoBehaviour>(volRefData["m_VolumeProfile"], globals.assetsFile);
            }
            else if (fields.Contains("m_DefaultVolumeProfile"))
            {
                ptr = Pointer<MonoBehaviour>(fields["m_DefaultVolumeProfile"], globals.assetsFile);
            }

            int lensMode = 0;
            if (HdrpFrameSettings.FindManagedReferenceData(fields, "LensSettings") is { } lensRefData
                && lensRefData.Contains("m_LensAttenuationMode") && lensRefData["m_LensAttenuationMode"] is int mRef)
            {
                lensMode = mRef;
            }
            else if (fields.Contains("lensAttenuationMode") && fields["lensAttenuationMode"] is int m1)
            {
                lensMode = m1;
            }
            else if (fields.Contains("m_LensAttenuation") && fields["m_LensAttenuation"] is int m2)
            {
                lensMode = m2;
            }

            if (HdrpFrameSettings.FindManagedReferenceData(fields, "HDRenderPipelineRuntimeAssets") is { } rtAssets
                && rtAssets.Contains("m_DefaultDiffusionProfile"))
            {
                var p = Pointer<MonoBehaviour>(rtAssets["m_DefaultDiffusionProfile"], globals.assetsFile);
                if (!p.IsNull) dpPtrs.Add(p);
            }
            if (HdrpFrameSettings.FindManagedReferenceData(fields, "DiffusionProfileDefaultSettings") is { } dpDefaults)
            {
                if (dpDefaults.Contains("m_DiffusionProfileSettingsList") && dpDefaults["m_DiffusionProfileSettingsList"] is IList dpList)
                {
                    foreach (var item in dpList)
                    {
                        var p = Pointer<MonoBehaviour>(item, globals.assetsFile);
                        if (!p.IsNull) dpPtrs.Add(p);
                    }
                }
                if (dpDefaults.Contains("m_AutoRegister") && dpDefaults["m_AutoRegister"] is IList autoList)
                {
                    foreach (var item in autoList)
                    {
                        var p = Pointer<MonoBehaviour>(item, globals.assetsFile);
                        if (!p.IsNull) dpPtrs.Add(p);
                    }
                }
            }
            foreach (string listKey in new[] { "diffusionProfileSettingsList", "m_ObsoleteDiffusionProfileSettingsList" })
            {
                if (fields.Contains(listKey) && fields[listKey] is IList dpList)
                {
                    foreach (var item in dpList)
                    {
                        var p = Pointer<MonoBehaviour>(item, globals.assetsFile);
                        if (!p.IsNull) dpPtrs.Add(p);
                    }
                }
            }
            return (ptr, lensMode, dpPtrs);
        }

        if (HasLayout(globals, HdrpGlobalSettingsHash14) || HasLayout(globals, HdrpGlobalSettingsHash13) || HasLayout(globals, HdrpGlobalSettingsHash12))
        {
            var (ptr, lensMode, parsedDpPtrs) = ReadBinaryBody(globals, static (reader, end) =>
            {
                RequireBytes(reader, end, 12);
                var volPtr = new PPtr<MonoBehaviour>(reader);
                int lm = 0;
                var extraDps = new List<PPtr<MonoBehaviour>>();
                long afterVolPos = reader.Position;
                // Full HDRP 12/13/14 HDRenderPipelineGlobalSettings follows m_DefaultVolumeProfile with:
                // 3x FrameSettings (60B or 64B each), 4x custom post-process string lists, shaderVariantLogLevel (4B),
                // lensAttenuationMode (4B), diffusionProfileSettingsList (PPtr array).
                foreach (int fsSize in new[] { 64, 60 })
                {
                    reader.Position = afterVolPos;
                    extraDps.Clear();
                    try
                    {
                        if (end - reader.Position < 3 * fsSize + 4 * sizeof(int) + 2 * sizeof(int))
                            continue;
                        SkipBytes(reader, end, 3L * fsSize);
                        for (int i = 0; i < 4; i++)
                            SkipBinaryStringList(reader, end);
                        SkipBytes(reader, end, sizeof(int)); // m_ShaderVariantLogLevel
                        if (end - reader.Position < 2 * sizeof(int))
                            continue;
                        int candidateLens = reader.ReadInt32();
                        if (candidateLens is not (0 or 1))
                            continue;
                        int dpCount = reader.ReadInt32();
                        if (dpCount < 0 || (long)dpCount * 12 > end - reader.Position)
                            continue;
                        lm = candidateLens;
                        for (int i = 0; i < dpCount; i++)
                        {
                            var dp = new PPtr<MonoBehaviour>(reader);
                            if (!dp.IsNull) extraDps.Add(dp);
                        }
                        break;
                    }
                    catch (InvalidDataException)
                    {
                        lm = 0;
                        extraDps.Clear();
                    }
                }
                return (volPtr, lm, extraDps);
            });
            dpPtrs.AddRange(parsedDpPtrs);
            return (ptr, lensMode, dpPtrs);
        }

        if (HasLayout(globals, HdrpGlobalSettingsHash17) || IsHdrp17Point3OrNewer(globals) || IsHdrp12OrNewer(globals))
        {
            var (volPtr, lensMode, defaultDpPtr) = ReadBinaryBody(globals, static (reader, end) =>
            {
                long bodyStart = reader.Position;
                var vp = new PPtr<MonoBehaviour>(0, 0, reader.assetsFile);
                bool foundManagedRef = false;
                if (HdrpFrameSettings.TrySeekManagedReferenceData(reader, end, "HDRPDefaultVolumeProfileSettings")
                    && end - reader.Position >= 16)
                {
                    SkipBytes(reader, end, sizeof(int)); // m_Version
                    vp = new PPtr<MonoBehaviour>(reader);
                    foundManagedRef = true;
                }

                reader.Position = bodyStart;
                int lm = 0;
                if (HdrpFrameSettings.TrySeekManagedReferenceData(reader, end, "LensSettings")
                    && end - reader.Position >= 8)
                {
                    SkipBytes(reader, end, sizeof(int)); // m_Version
                    lm = reader.ReadInt32();
                    foundManagedRef = true;
                }

                reader.Position = bodyStart;
                var dp = new PPtr<MonoBehaviour>(0, 0, reader.assetsFile);
                if (HdrpFrameSettings.TrySeekManagedReferenceData(reader, end, "HDRenderPipelineRuntimeAssets")
                    && end - reader.Position >= 16)
                {
                    SkipBytes(reader, end, sizeof(int)); // m_Version
                    dp = new PPtr<MonoBehaviour>(reader);
                    foundManagedRef = true;
                }

                if (!foundManagedRef && end - bodyStart >= 12)
                {
                    reader.Position = bodyStart;
                    var candidate = new PPtr<MonoBehaviour>(reader);
                    if (IsValidPPtr(reader.assetsFile, candidate))
                        vp = candidate;
                }
                return (vp, lm, dp);
            });
            if (!defaultDpPtr.IsNull) dpPtrs.Add(defaultDpPtr);
            return (volPtr, lensMode, dpPtrs);
        }

        return (new PPtr<MonoBehaviour>(0, 0, globals.assetsFile), 0, dpPtrs);
    }

    private bool TryFindHdrpGlobalSettings(
        SerializedFile[] files,
        SerializedFile player,
        MonoBehaviour pipeline,
        out MonoBehaviour? globals,
        out MonoScript? script)
    {
        globals = null;
        script = null;
        var orderedFiles = new List<SerializedFile>(files.Length + 8);
        var seen = new HashSet<SerializedFile>();

        void AddIfNew(SerializedFile? candidate)
        {
            if (candidate != null && seen.Add(candidate)) orderedFiles.Add(candidate);
        }

        // Prioritize pipeline owner (typically globalgamemanagers.assets), player settings file, and manager-loaded global/resource files.
        string? scopePath = !string.IsNullOrEmpty(player.originalPath) ? player.originalPath : pipeline.assetsFile?.originalPath;
        AddIfNew(pipeline.assetsFile);
        AddIfNew(player);
        var loadedLists = new List<SerializedFile[]>(2);
        if (player.assetsManager != null)
        {
            lock (player.assetsManager.loadLock)
            {
                loadedLists.Add(player.assetsManager.assetsFileList.ToArray());
            }
        }
        if (pipeline.assetsFile?.assetsManager != null && !ReferenceEquals(pipeline.assetsFile.assetsManager, player.assetsManager))
        {
            lock (pipeline.assetsFile.assetsManager.loadLock)
            {
                loadedLists.Add(pipeline.assetsFile.assetsManager.assetsFileList.ToArray());
            }
        }
        foreach (var list in loadedLists)
        {
            foreach (var file in list)
            {
                if (file == null || !UnityPlayerScope.IsSamePlayer(scopePath, file.originalPath)) continue;
                string name = file.fileName ?? string.Empty;
                if (name.StartsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase)
                    || name.Equals("resources.assets", StringComparison.OrdinalIgnoreCase))
                {
                    AddIfNew(file);
                }
            }
        }
        foreach (var file in files)
        {
            if (file != null && UnityPlayerScope.IsSamePlayer(scopePath, file.originalPath))
            {
                AddIfNew(file);
            }
        }
        foreach (var list in loadedLists)
        {
            foreach (var file in list)
            {
                if (file != null && UnityPlayerScope.IsSamePlayer(scopePath, file.originalPath))
                {
                    AddIfNew(file);
                }
            }
        }

        foreach (var file in orderedFiles)
        {
            var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
            foreach (var info in file.m_Objects)
            {
                if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
                token.ThrowIfCancellationRequested();
                var candidateScript = ComponentScript(file, info, scriptsByType, out var loaded);
                if (candidateScript is { m_ClassName: "HDRenderPipelineGlobalSettings" } && IsHdrpNamespace(candidateScript.m_Namespace))
                {
                    globals = loaded ?? ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    script = candidateScript;
                    return true;
                }
            }
        }
        return false;
    }

    private HdrpFrameSettings ReadHdrpFrameSettingsWithVersionSupport(
        MonoBehaviour pipeline,
        MonoScript pipelineScript,
        MonoBehaviour globals,
        MonoScript globalScript)
    {
        bool hasKnownLegacyOr170PipelineHash =
            HasLayout(pipeline, HdrpFrameSettings.Hdrp17PipelineHash)
            || HasLayout(pipeline, HdrpFrameSettings.Hdrp14PipelineHash)
            || HasLayout(pipeline, HdrpFrameSettings.Hdrp13PipelineHash)
            || HasLayout(pipeline, HdrpFrameSettings.Hdrp12PipelineHash);
        if (IsHdrp17Point3OrNewer(pipeline)
            && IsStrippedBehaviourWithoutSchema(pipeline)
            && !hasKnownLegacyOr170PipelineHash)
        {
            int pipeGen = IsHdrp18OrNewer(pipeline) ? 18 : 17;
            int pipeMinor = ResolveHdrp17MinorGeneration(pipeline);
            var (capabilities, sssLevels) = ReadBinaryBody(pipeline, (reader, end) =>
                ReadStrippedHdrp17Or18CapabilitiesWithSss(reader, end, pipeGen, pipeMinor));
            HdrpSubsurfaceSelection? sssSelection = null;
            var (d1, d2) = TryReadFields(globals, globalScript, out var globalFields) && globalFields != null
                ? ReadGlobalCameraFrameBitsFromFields(globalFields, out sssSelection)
                : ReadBinaryBody(globals, (reader, end) =>
                {
                    if (!HdrpFrameSettings.TrySeekManagedReferenceData(reader, end, "RenderingPathFrameSettings"))
                        throw new InvalidDataException("Missing RenderingPathFrameSettings in stripped HDRP 17 global settings.");
                    SkipBytes(reader, end, sizeof(int)); // m_Version
                    RequireBytes(reader, end, 2 * sizeof(ulong));
                    ulong bits1 = reader.ReadUInt64();
                    ulong bits2 = reader.ReadUInt64();
                    if (sssLevels.HasValue)
                    {
                        sssSelection = HdrpFrameSettings.TryReadSubsurfaceSelection(reader, out var parsedSel)
                            ? parsedSel
                            : new HdrpSubsurfaceSelection(0, 1, sssLevels.Value.Medium);
                    }
                    return (bits1, bits2);
                });
            if (sssLevels.HasValue && !sssSelection.HasValue)
                sssSelection = new HdrpSubsurfaceSelection(0, 1, sssLevels.Value.Medium);
            return new HdrpFrameSettings(capabilities, d1, d2, sssLevels, sssSelection);
        }

        if (IsHdrp17Point3OrNewer(globals)
            && IsStrippedBehaviourWithoutSchema(globals)
            && !HasLayout(globals, HdrpFrameSettings.Hdrp17GlobalSettingsHash))
        {
            int pipeGen = IsHdrp18OrNewer(pipeline) ? 18 : 17;
            int pipeMinor = ResolveHdrp17MinorGeneration(pipeline);
            Scene3DHdrpFrameSettings capabilities;
            HdrpSubsurfaceLevels? sssLevels = null;
            if (TryReadFields(pipeline, pipelineScript, out var pFields) && pFields != null)
            {
                var rps = EffectPreviewAssets.Fields(pFields, "m_RenderPipelineSettings");
                capabilities = ReadPipelineCapabilitiesFromFields(rps, generation: pipeGen);
                if (ReadOptionalFlag(rps, "supportSubsurfaceScattering", false))
                {
                    sssLevels = rps.Contains("sssSampleBudget")
                        ? HdrpFrameSettings.ReadSubsurfaceLevels(rps)
                        : HdrpFrameSettings.DefaultSubsurfaceLevels;
                }
            }
            else
            {
                (capabilities, sssLevels) = ReadBinaryBody(pipeline, (reader, end) =>
                    ReadStrippedHdrp17Or18CapabilitiesWithSss(reader, end, pipeGen, pipeMinor));
            }
            HdrpSubsurfaceSelection? sssSelection = null;
            var (d1, d2) = ReadBinaryBody(globals, (reader, end) =>
            {
                if (!HdrpFrameSettings.TrySeekManagedReferenceData(reader, end, "RenderingPathFrameSettings"))
                    throw new InvalidDataException("Missing RenderingPathFrameSettings in stripped HDRP 17 global settings.");
                SkipBytes(reader, end, sizeof(int)); // m_Version
                RequireBytes(reader, end, 2 * sizeof(ulong));
                ulong bits1 = reader.ReadUInt64();
                ulong bits2 = reader.ReadUInt64();
                if (sssLevels.HasValue)
                {
                    sssSelection = HdrpFrameSettings.TryReadSubsurfaceSelection(reader, out var parsedSel)
                        ? parsedSel
                        : new HdrpSubsurfaceSelection(0, 1, sssLevels.Value.Medium);
                }
                return (bits1, bits2);
            });
            if (sssLevels.HasValue && !sssSelection.HasValue)
                sssSelection = new HdrpSubsurfaceSelection(0, 1, sssLevels.Value.Medium);
            return new HdrpFrameSettings(capabilities, d1, d2, sssLevels, sssSelection);
        }

        var baseSettings = HdrpFrameSettings.Read(pipeline, pipelineScript, globals, globalScript, behaviourFields);
        var (litMode, litProv) = ReadHdrpAssetLitShaderMode(pipeline, pipelineScript);
        return baseSettings with
        {
            Capabilities = baseSettings.Capabilities with
            {
                SupportedLitShaderMode = litMode,
                Provenance = litProv != SettingProvenance.Default ? litProv : SettingProvenance.SerializedProven
            }
        };
    }

    private (int Mode, SettingProvenance Provenance) ReadHdrpAssetLitShaderMode(MonoBehaviour pipeline, MonoScript pipelineScript)
    {
        if (TryReadFields(pipeline, pipelineScript, out var fields) && fields != null
            && fields.Contains("m_RenderPipelineSettings") && fields["m_RenderPipelineSettings"] is IDictionary rps
            && rps.Contains("supportedLitShaderMode") && rps["supportedLitShaderMode"] is int fieldMode
            && fieldMode is >= 0 and <= 2)
        {
            return (fieldMode, SettingProvenance.SerializedProven);
        }

        try
        {
            byte[] body = ReadBinaryBody(pipeline, static (reader, end) =>
            {
                int remaining = checked((int)(end - reader.Position));
                return remaining > 0 ? reader.ReadBytes(remaining) : Array.Empty<byte>();
            });
            if (LegacySrpStrippedDecoders.TryDecodeHdrpPipelineAsset(body, pipeline.assetsFile.version, out var decoded, out _)
                && decoded.SupportedLitShaderMode is >= 0 and <= 2)
            {
                return (decoded.SupportedLitShaderMode, SettingProvenance.SerializedProven);
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or OverflowException)
        {
        }

        return (2, SettingProvenance.Default);
    }

    private enum Hdrp7Or9StrippedLayout
    {
        Invalid = 0,
        Hdrp9NoObsolete = 1,
        Hdrp9WithObsolete = 2,
        Hdrp7WithObsolete = 3,
        Hdrp7Serialized = 4,
    }

    private static bool IsPlausibleBinaryPPtr(ObjectReader reader, long offset, long end, int maxFileId, out bool isNonNull)
    {
        isNonNull = false;
        if (offset < 0 || end - offset < 12)
            return false;

        long saved = reader.Position;
        reader.Position = offset;
        int fileId = reader.ReadInt32();
        long pathId = reader.ReadInt64();
        reader.Position = saved;

        if (fileId < 0 || fileId > maxFileId)
            return false;
        if (fileId != 0 && pathId == 0)
            return false;

        isNonNull = pathId != 0;
        return true;
    }

    private static bool HasValidHdrp10RenderPipelineSettings(ObjectReader reader, long offset, long end)
    {
        // Minimum prefix of HDRP 9/10 RenderPipelineSettings through supportDecals:
        // 6 aligned bools (24B) + ScalableSetting<int> (count 4B + count*4B + idLen 4B + aligned idBytes)
        // + supportVolumetrics (4B) + supportLightLayers (4B)
        // + 7 ints (28B: supportDistortion..supportedLitShaderMode) + supportDecals (4B) = 72B + count*4B + alignedIdBytes.
        if (offset < 0 || end - offset < 72)
            return false;

        long saved = reader.Position;
        try
        {
            reader.Position = offset;
            for (int i = 0; i < 6; i++)
            {
                uint b = reader.ReadUInt32();
                if (b > 1u) return false;
            }

            // sssSampleBudget: ScalableSetting<int> = [int count][int values[count]][int idLen][UTF8 idBytes][align4]
            if (end - reader.Position < sizeof(int))
                return false;
            int sssCount = reader.ReadInt32();
            if (sssCount < 0 || sssCount > 8 || end - reader.Position < (long)sssCount * sizeof(int) + sizeof(int))
                return false;
            reader.Position += (long)sssCount * sizeof(int);

            int idLen = reader.ReadInt32();
            if (idLen < 0 || idLen > 256)
                return false;
            long idPadded = ((long)idLen + 3L) & ~3L;
            if (end - reader.Position < idPadded + 10 * sizeof(int))
                return false;
            reader.Position += idPadded;

            uint supportVolumetrics = reader.ReadUInt32();
            uint supportLightLayers = reader.ReadUInt32();
            if (supportVolumetrics > 1u || supportLightLayers > 1u)
                return false;

            // 7 ints: supportDistortion(0/1), supportTransparentBackface(0/1), supportTransparentDepthPrepass(0/1),
            // supportTransparentDepthPostpass(0/1), colorBufferFormat (Unity GraphicsFormat enum: e.g. R11G11B10=90/94, R16G16B16A16=48/51),
            // supportCustomPass(0/1), supportedLitShaderMode (0=ForwardOnly, 1=DeferredOnly, 2=Both).
            for (int i = 0; i < 4; i++)
            {
                if (reader.ReadUInt32() > 1u) return false;
            }
            uint colorBufferFormat = reader.ReadUInt32();
            uint supportCustomPass = reader.ReadUInt32();
            uint litShaderMode = reader.ReadUInt32();
            uint supportDecals = reader.ReadUInt32();
            if (colorBufferFormat > 200u || supportCustomPass > 1u || litShaderMode > 2u || supportDecals > 1u)
                return false;

            if (end - reader.Position >= sizeof(int))
            {
                uint supportDecalLayers = reader.ReadUInt32();
                if (supportDecalLayers > 1u)
                    return false;
            }

            return true;
        }
        finally
        {
            reader.Position = saved;
        }
    }

    private static bool HasValidHdrp7Or8StringsAndCapabilities(ObjectReader reader, long stringsOffset, long end)
    {
        if (stringsOffset < 0 || end - stringsOffset < 8 * sizeof(int) + 13 * sizeof(int))
            return false;

        long saved = reader.Position;
        try
        {
            reader.Position = stringsOffset;
            for (int i = 0; i < 8; i++)
            {
                if (end - reader.Position < sizeof(int))
                    return false;
                int len = reader.ReadInt32();
                if (len < 0 || len > 256)
                    return false;
                long padded = ((long)len + 3L) & ~3L;
                if (end - reader.Position < padded)
                    return false;
                reader.Position += padded;
            }

            if (end - reader.Position < 13 * sizeof(int))
                return false;
            reader.Position += 10 * sizeof(int);
            uint layers = reader.ReadUInt32();
            uint decals = reader.ReadUInt32();
            uint decalLayers = reader.ReadUInt32();
            return layers <= 1u && decals <= 1u && decalLayers <= 1u;
        }
        finally
        {
            reader.Position = saved;
        }
    }

    private static bool HasValidHdrp7SerializedSettings(ObjectReader reader, long settingsOffset, long end)
    {
        if (settingsOffset < 0 || end - settingsOffset < 8 * sizeof(int) + 8 * sizeof(int) + 9 * sizeof(int))
            return false;

        long saved = reader.Position;
        try
        {
            reader.Position = settingsOffset;
            for (int i = 0; i < 8; i++)
            {
                if (reader.ReadUInt32() > 1u)
                    return false;
            }
            for (int i = 0; i < 8; i++)
            {
                if (end - reader.Position < sizeof(int))
                    return false;
                int len = reader.ReadInt32();
                if (len < 0 || len > 256)
                    return false;
                long padded = ((long)len + 3L) & ~3L;
                if (end - reader.Position < padded)
                    return false;
                reader.Position += padded;
            }
            if (end - reader.Position < 9 * sizeof(int))
                return false;
            for (int i = 0; i < 4; i++)
            {
                if (reader.ReadUInt32() > 1u)
                    return false;
            }
            uint colorBufferFormat = reader.ReadUInt32();
            uint supportCustomPass = reader.ReadUInt32();
            uint customBufferFormat = reader.ReadUInt32();
            uint litShaderMode = reader.ReadUInt32();
            uint supportDecals = reader.ReadUInt32();
            return colorBufferFormat > 0u && colorBufferFormat <= 200u
                && supportCustomPass <= 1u
                && customBufferFormat > 0u && customBufferFormat <= 200u
                && litShaderMode <= 2u
                && supportDecals <= 1u;
        }
        finally
        {
            reader.Position = saved;
        }
    }

    private static Hdrp7Or9StrippedLayout ClassifyHdrp7Or9StrippedLayout(ObjectReader reader, long bodyStart, long end)
    {
        long bodySize = end - bodyStart;
        if (bodySize < 236 + 72)
            return Hdrp7Or9StrippedLayout.Invalid;

        long saved = reader.Position;
        try
        {
            reader.Position = bodyStart;
            int firstWord = reader.ReadInt32();
            int maxFileId = reader.assetsFile.m_Externals.Count;

            // Layout B: HDRP 9 with migration header (m_Version 8..12 + 3x172B obsolete frames + 3 PPtrs + lensAtten + lookDevPPtr + 3x60B FrameSettings + HDRP 9/10 RenderPipelineSettings).
            if (firstWord is >= 8 and <= 12 && bodySize >= 752 + 72)
            {
                bool p0 = IsPlausibleBinaryPPtr(reader, bodyStart + 520, end, maxFileId, out _);
                bool p1 = IsPlausibleBinaryPPtr(reader, bodyStart + 532, end, maxFileId, out _);
                bool p2 = IsPlausibleBinaryPPtr(reader, bodyStart + 544, end, maxFileId, out _);
                reader.Position = bodyStart + 556;
                int lensAtten = reader.ReadInt32();
                bool p3 = IsPlausibleBinaryPPtr(reader, bodyStart + 560, end, maxFileId, out _);
                if (p0 && p1 && p2 && p3 && (lensAtten is 0 or 1)
                    && HasValidHdrp10RenderPipelineSettings(reader, bodyStart + 752, end))
                {
                    return Hdrp7Or9StrippedLayout.Hdrp9WithObsolete;
                }
            }

            // Layout D: Real Unity 2019.4 HDRP 7.7.1 (hash 151730E5936BA73E158096308F47B232, m_Version=14):
            // m_Version (1..16) + 3x172B ObsoleteFrameSettings (516B) + 3 PPtrs (36B) + 3x44B FrameSettings (BitArray128 = 132B) + RenderPipelineSettings at +688.
            if (firstWord is >= 1 and <= 16 && bodySize >= 688 + 25 * sizeof(int))
            {
                bool p0 = IsPlausibleBinaryPPtr(reader, bodyStart + 520, end, maxFileId, out bool nn0);
                bool p1 = IsPlausibleBinaryPPtr(reader, bodyStart + 532, end, maxFileId, out bool nn1);
                bool p2 = IsPlausibleBinaryPPtr(reader, bodyStart + 544, end, maxFileId, out bool nn2);
                reader.Position = bodyStart + 556;
                ulong d1 = reader.ReadUInt64();
                ulong d2 = reader.ReadUInt64();
                if (p0 && p1 && p2 && (nn0 || nn1 || nn2 || d1 != 0UL || d2 != 0UL)
                    && HasValidHdrp7SerializedSettings(reader, bodyStart + 688, end))
                {
                    return Hdrp7Or9StrippedLayout.Hdrp7Serialized;
                }
            }

            // Layout C: HDRP 7 with migration header (m_Version 1..7 + 3x172B obsolete frames + 3 PPtrs + 3x44B FrameSettings + 8 ints + 8 lightLayerName strings + HDRP 7/8 RenderPipelineSettings).
            if (firstWord is >= 1 and <= 7 && bodySize >= 720 + 8 * sizeof(int) + 13 * sizeof(int))
            {
                bool p0 = IsPlausibleBinaryPPtr(reader, bodyStart + 520, end, maxFileId, out bool nn0);
                bool p1 = IsPlausibleBinaryPPtr(reader, bodyStart + 532, end, maxFileId, out bool nn1);
                bool p2 = IsPlausibleBinaryPPtr(reader, bodyStart + 544, end, maxFileId, out bool nn2);
                reader.Position = bodyStart + 556;
                ulong d1 = reader.ReadUInt64();
                uint d2 = reader.ReadUInt32();
                if (p0 && p1 && p2 && (nn0 || nn1 || nn2 || d1 != 0UL || d2 != 0u)
                    && HasValidHdrp7Or8StringsAndCapabilities(reader, bodyStart + 720, end))
                {
                    return Hdrp7Or9StrippedLayout.Hdrp7WithObsolete;
                }
            }

            // Layout A: HDRP 9 without obsolete 3x172B frames (any bodySize >= 304B, including realistic >= 800B full RenderPipelineSettings):
            // 3x PPtr (36B) + m_LensAttenuation (0/1) + m_UseRenderGraph (0/1) + m_DefaultLookDevProfile PPtr (12B) + 3x60B FrameSettings + HDRP 9/10 RenderPipelineSettings.
            {
                bool p0 = IsPlausibleBinaryPPtr(reader, bodyStart + 0, end, maxFileId, out bool nn0);
                bool p1 = IsPlausibleBinaryPPtr(reader, bodyStart + 12, end, maxFileId, out bool nn1);
                bool p2 = IsPlausibleBinaryPPtr(reader, bodyStart + 24, end, maxFileId, out bool nn2);
                reader.Position = bodyStart + 36;
                int lensAtten = reader.ReadInt32();
                int useRenderGraph = reader.ReadInt32();
                bool p3 = IsPlausibleBinaryPPtr(reader, bodyStart + 44, end, maxFileId, out bool nn3);
                reader.Position = bodyStart + 56;
                ulong d1 = reader.ReadUInt64();
                ulong d2 = reader.ReadUInt64();
                if (p0 && p1 && p2 && p3
                    && (lensAtten is 0 or 1)
                    && (useRenderGraph is 0 or 1)
                    && (nn0 || nn1 || nn2 || nn3 || d1 != 0UL || d2 != 0UL)
                    && HasValidHdrp10RenderPipelineSettings(reader, bodyStart + 236, end))
                {
                    return Hdrp7Or9StrippedLayout.Hdrp9NoObsolete;
                }
            }

            return Hdrp7Or9StrippedLayout.Invalid;
        }
        finally
        {
            reader.Position = saved;
        }
    }

    private bool TryReadHdrp7Or9FrameSettings(MonoBehaviour pipeline, MonoScript pipelineScript, out HdrpFrameSettings defaults)
    {
        defaults = default;
        if (!IsHdrp7Or9Asset(pipeline))
            return false;

        if (TryReadFields(pipeline, pipelineScript, out var fields) && fields != null)
        {
            if (!fields.Contains("m_RenderPipelineSettings") || fields["m_RenderPipelineSettings"] is not IDictionary rps)
                return false;

            bool isHdrp9Fields = fields.Contains("m_LensAttenuation")
                || fields.Contains("m_DefaultLookDevProfile")
                || (fields.Contains("m_Version") && fields["m_Version"] is int ver && ver >= 8);
            int generation = isHdrp9Fields ? 9 : 7;
            var capabilities = ReadPipelineCapabilitiesFromFields(rps, generation);
            ulong d1 = 0UL;
            ulong d2 = 0UL;
            if (fields.Contains("m_RenderingPathDefaultCameraFrameSettings")
                && fields["m_RenderingPathDefaultCameraFrameSettings"] is IDictionary camFrame
                && camFrame.Contains("bitDatas") && camFrame["bitDatas"] is IDictionary bitDatas)
            {
                d1 = bitDatas.Contains("data1") && bitDatas["data1"] is ulong v1 ? v1 : 0UL;
                d2 = bitDatas.Contains("data2")
                    ? bitDatas["data2"] switch { ulong v2 => v2, uint u2 => u2, int i2 => unchecked((uint)i2), _ => 0UL }
                    : 0UL;
            }
            bool sssEnabled7 = ReadOptionalFlag(rps, "supportSubsurfaceScattering", false);
            HdrpSubsurfaceLevels? sssLevels7 = sssEnabled7
                ? (rps.Contains("sssSampleBudget") ? HdrpFrameSettings.ReadSubsurfaceLevels(rps) : HdrpFrameSettings.DefaultSubsurfaceLevels)
                : null;
            HdrpSubsurfaceSelection? sssSel7 = sssLevels7.HasValue
                ? new HdrpSubsurfaceSelection(0, 1, sssLevels7.Value.Medium)
                : null;
            defaults = new HdrpFrameSettings(capabilities, d1, d2, sssLevels7, sssSel7);
            return true;
        }

        var (ok, parsed) = ReadBinaryBody(pipeline, static (reader, end) =>
        {
            long bodyStart = reader.Position;
            var layout = ClassifyHdrp7Or9StrippedLayout(reader, bodyStart, end);
            switch (layout)
            {
                case Hdrp7Or9StrippedLayout.Hdrp9NoObsolete:
                {
                    reader.Position = bodyStart;
                    SkipBytes(reader, end, 56); // 3x PPtr + lensAttenuation + useRenderGraph + defaultLookDevProfile
                    ulong d1Nine = reader.ReadUInt64();
                    ulong d2Nine = reader.ReadUInt64();
                    SkipBytes(reader, end, 44 + 60 + 60);
                    var (capsNine, sssLevelsNine) = ReadStrippedHdrp10CapabilitiesWithSss(reader, end, generation: 9);
                    HdrpSubsurfaceSelection? sssSelNine = sssLevelsNine.HasValue ? new(0, 1, sssLevelsNine.Value.Medium) : null;
                    return (true, new HdrpFrameSettings(capsNine, d1Nine, d2Nine, sssLevelsNine, sssSelNine));
                }
                case Hdrp7Or9StrippedLayout.Hdrp9WithObsolete:
                {
                    reader.Position = bodyStart;
                    SkipBytes(reader, end, 4 + 3 * 172 + 3 * 12 + 4 + 12);
                    ulong d1Nine = reader.ReadUInt64();
                    ulong d2Nine = reader.ReadUInt64();
                    SkipBytes(reader, end, 44 + 2 * 60);
                    var (capsNine, sssLevelsNine) = ReadStrippedHdrp10CapabilitiesWithSss(reader, end, generation: 9);
                    HdrpSubsurfaceSelection? sssSelNine = sssLevelsNine.HasValue ? new(0, 1, sssLevelsNine.Value.Medium) : null;
                    return (true, new HdrpFrameSettings(capsNine, d1Nine, d2Nine, sssLevelsNine, sssSelNine));
                }
                case Hdrp7Or9StrippedLayout.Hdrp7Serialized:
                {
                    reader.Position = bodyStart;
                    SkipBytes(reader, end, 4 + 3 * 172 + 3 * 12);
                    ulong d1 = reader.ReadUInt64();
                    ulong d2 = reader.ReadUInt64();
                    SkipBytes(reader, end, 28 + 2 * 44);
                    var (caps, sssLevels7) = ReadStrippedHdrp7SerializedCapabilitiesWithSss(reader, end, generation: 7);
                    HdrpSubsurfaceSelection? sssSel7 = sssLevels7.HasValue ? new(0, 1, sssLevels7.Value.Medium) : null;
                    return (true, new HdrpFrameSettings(caps, d1, d2, sssLevels7, sssSel7));
                }
                case Hdrp7Or9StrippedLayout.Hdrp7WithObsolete:
                {
                    reader.Position = bodyStart;
                    SkipBytes(reader, end, 4 + 3 * 172 + 3 * 12);
                    ulong d1 = reader.ReadUInt64();
                    ulong d2 = reader.ReadUInt32();
                    SkipBytes(reader, end, 32 + 2 * 44 + 8 * sizeof(int));
                    for (int i = 0; i < 8; i++)
                        SkipBinaryString(reader, end);

                    var (caps, sssLevels7b) = ReadStrippedHdrp8CapabilitiesWithSss(reader, end, generation: 7);
                    HdrpSubsurfaceSelection? sssSel7b = sssLevels7b.HasValue ? new(0, 1, sssLevels7b.Value.Medium) : null;
                    return (true, new HdrpFrameSettings(caps, d1, d2, sssLevels7b, sssSel7b));
                }
                default:
                    return (false, default(HdrpFrameSettings));
            }
        });
        if (!ok)
            return false;

        defaults = parsed;
        return true;
    }

    private (PPtr<MonoBehaviour> DefaultProfile, int LensAttenuationMode, List<PPtr<MonoBehaviour>> DiffusionProfilePtrs) ReadHdrp7Or9PipelineVolumeRefs(
        MonoBehaviour pipeline,
        MonoScript pipelineScript)
    {
        var dpPtrs = new List<PPtr<MonoBehaviour>>();
        if (TryReadFields(pipeline, pipelineScript, out var fields) && fields != null)
        {
            var ptr = fields.Contains("m_DefaultVolumeProfile")
                ? Pointer<MonoBehaviour>(fields["m_DefaultVolumeProfile"], pipeline.assetsFile)
                : new PPtr<MonoBehaviour>(0, 0, pipeline.assetsFile);
            int lensMode = fields.Contains("m_LensAttenuation") && fields["m_LensAttenuation"] is int lm ? lm : 0;
            if (fields.Contains("diffusionProfileSettingsList") && fields["diffusionProfileSettingsList"] is IList list)
            {
                foreach (var item in list)
                {
                    var p = Pointer<MonoBehaviour>(item, pipeline.assetsFile);
                    if (!p.IsNull) dpPtrs.Add(p);
                }
            }
            if (fields.Contains("diffusionProfileSettings"))
            {
                var p = Pointer<MonoBehaviour>(fields["diffusionProfileSettings"], pipeline.assetsFile);
                if (!p.IsNull) dpPtrs.Add(p);
            }
            return (ptr, lensMode, dpPtrs);
        }

        if (IsHdrp7Or9Asset(pipeline))
        {
            var (vp, lm) = ReadBinaryBody(pipeline, static (reader, end) =>
            {
                long bodyStart = reader.Position;
                var layout = ClassifyHdrp7Or9StrippedLayout(reader, bodyStart, end);
                switch (layout)
                {
                    case Hdrp7Or9StrippedLayout.Hdrp9NoObsolete:
                    {
                        reader.Position = bodyStart + 24; // 2x resources PPtr
                        var volPtr9 = new PPtr<MonoBehaviour>(reader);
                        int lens9 = reader.ReadInt32();
                        return (volPtr9, lens9);
                    }
                    case Hdrp7Or9StrippedLayout.Hdrp9WithObsolete:
                    {
                        reader.Position = bodyStart + 4 + 3 * 172 + 2 * 12;
                        var volPtr = new PPtr<MonoBehaviour>(reader);
                        int lens = reader.ReadInt32();
                        return (volPtr, lens is 0 or 1 ? lens : 0);
                    }
                    case Hdrp7Or9StrippedLayout.Hdrp7Serialized:
                    case Hdrp7Or9StrippedLayout.Hdrp7WithObsolete:
                    {
                        reader.Position = bodyStart + 4 + 3 * 172 + 2 * 12;
                        var volPtr = new PPtr<MonoBehaviour>(reader);
                        return (volPtr, 0);
                    }
                    default:
                        return (new PPtr<MonoBehaviour>(0, 0, reader.assetsFile), 0);
                }
            });
            return (vp, lm, dpPtrs);
        }

        return (new PPtr<MonoBehaviour>(0, 0, pipeline.assetsFile), 0, dpPtrs);
    }

    private bool TryReadHdrp8FrameSettings(MonoBehaviour pipeline, MonoScript pipelineScript, out HdrpFrameSettings defaults)
    {
        defaults = default;
        if (TryReadFields(pipeline, pipelineScript, out var fields) && fields != null)
        {
            if (!IsHdrp8Asset(pipeline) && !HasLayout(pipeline, Hdrp8PipelineHash))
                return false;
            if (!fields.Contains("m_RenderPipelineSettings") || fields["m_RenderPipelineSettings"] is not IDictionary rps)
                return false;

            var capabilities = ReadPipelineCapabilitiesFromFields(rps, generation: 8);
            ulong d1 = 0UL;
            ulong d2 = 0UL;
            if (fields.Contains("m_RenderingPathDefaultCameraFrameSettings")
                && fields["m_RenderingPathDefaultCameraFrameSettings"] is IDictionary camFrame
                && camFrame.Contains("bitDatas") && camFrame["bitDatas"] is IDictionary bitDatas)
            {
                d1 = bitDatas.Contains("data1") && bitDatas["data1"] is ulong v1 ? v1 : 0UL;
                d2 = bitDatas.Contains("data2")
                    ? bitDatas["data2"] switch { ulong v2 => v2, uint u2 => u2, int i2 => unchecked((uint)i2), _ => 0UL }
                    : 0UL;
            }
            defaults = new HdrpFrameSettings(capabilities, d1, d2);
            return true;
        }

        if (!HasLayout(pipeline, Hdrp8PipelineHash) && !IsHdrp8Asset(pipeline))
            return false;

        defaults = ReadBinaryBody(pipeline, static (reader, end) =>
        {
            // Exact HDRP 8 (Unity 2020.1) HDRenderPipelineAsset stripped binary layout:
            //   0: m_Version (4B) + 3x m_ObsoleteFrameSettings (3 * 172B) = 520B
            // 520: m_RenderPipelineResources (12B) + m_RenderPipelineRayTracingResources (12B) + m_DefaultVolumeProfile (12B)
            // 556: m_RenderingPathDefaultCameraFrameSettings (44B: bitDatas.data1 ulong + data2 uint + 32B)
            // 600: 2x reflection FrameSettings (2 * 44B)
            // 688: 8 ints/bools (32B)
            // 720: 8 fixed lightLayerName strings (variable length, aligned)
            // ...: m_RenderPipelineSettings (HDRP 8 layout)
            RequireBytes(reader, end, 720);
            SkipBytes(reader, end, 4 + 3 * 172 + 3 * 12);
            ulong d1 = reader.ReadUInt64();
            ulong d2 = reader.ReadUInt32();
            SkipBytes(reader, end, 32 + 2 * 44 + 8 * sizeof(int));
            for (int i = 0; i < 8; i++)
                SkipBinaryString(reader, end);

            var (caps, sssLevels8) = ReadStrippedHdrp8CapabilitiesWithSss(reader, end);
            HdrpSubsurfaceSelection? sssSel8 = sssLevels8.HasValue ? new(0, 1, sssLevels8.Value.Medium) : null;
            return new HdrpFrameSettings(caps, d1, d2, sssLevels8, sssSel8);
        });
        return true;
    }

    private (PPtr<MonoBehaviour> DefaultProfile, int LensAttenuationMode, List<PPtr<MonoBehaviour>> DiffusionProfilePtrs) ReadHdrp8PipelineVolumeRefs(
        MonoBehaviour pipeline,
        MonoScript pipelineScript)
    {
        var dpPtrs = new List<PPtr<MonoBehaviour>>();
        if (TryReadFields(pipeline, pipelineScript, out var fields) && fields != null)
        {
            var ptr = fields.Contains("m_DefaultVolumeProfile")
                ? Pointer<MonoBehaviour>(fields["m_DefaultVolumeProfile"], pipeline.assetsFile)
                : new PPtr<MonoBehaviour>(0, 0, pipeline.assetsFile);
            if (fields.Contains("diffusionProfileSettingsList") && fields["diffusionProfileSettingsList"] is IList list)
            {
                foreach (var item in list)
                {
                    var p = Pointer<MonoBehaviour>(item, pipeline.assetsFile);
                    if (!p.IsNull) dpPtrs.Add(p);
                }
            }
            if (fields.Contains("diffusionProfileSettings"))
            {
                var p = Pointer<MonoBehaviour>(fields["diffusionProfileSettings"], pipeline.assetsFile);
                if (!p.IsNull) dpPtrs.Add(p);
            }
            return (ptr, 0, dpPtrs);
        }

        if (HasLayout(pipeline, Hdrp8PipelineHash) || IsHdrp8Asset(pipeline))
        {
            var vp = ReadBinaryBody(pipeline, static (reader, end) =>
            {
                RequireBytes(reader, end, 556);
                SkipBytes(reader, end, 4 + 3 * 172 + 2 * 12);
                return new PPtr<MonoBehaviour>(reader);
            });
            return (vp, 0, dpPtrs);
        }

        return (new PPtr<MonoBehaviour>(0, 0, pipeline.assetsFile), 0, dpPtrs);
    }

    private static (Scene3DHdrpFrameSettings Capabilities, HdrpSubsurfaceLevels? SubsurfaceLevels) ReadStrippedHdrp7SerializedCapabilitiesWithSss(
        ObjectReader reader, long end, int generation = 7)
    {
        // Real Unity 2019.4 HDRP 7.7.1 RenderPipelineSettings:
        // 7 aligned bools + supportLightLayers + 8 lightLayerName strings + 4 aligned bools + colorBufferFormat
        // + supportCustomPass + customBufferFormat + supportedLitShaderMode + supportDecals
        // + 6*4B + 20*4B GlobalLightLoopSettings + 9*4B HDShadowInitParameters + 3x IntScalableSetting + 6*4B + GlobalDecalSettings.
        RequireBytes(reader, end, 8 * sizeof(int));
        SkipBytes(reader, end, 5 * sizeof(int));
        bool sssEnabled = ReadAlignedBool(reader, end);
        SkipBytes(reader, end, sizeof(int));
        bool layers = ReadAlignedBool(reader, end);
        for (int i = 0; i < 8; i++)
            SkipBinaryString(reader, end);
        RequireBytes(reader, end, 9 * sizeof(int));
        SkipBytes(reader, end, 7 * sizeof(int)); // 4 bools + colorBufferFormat + supportCustomPass + customBufferFormat
        int rawLitShaderMode = reader.ReadInt32();
        bool hasLitShaderMode = rawLitShaderMode is >= 0 and <= 2;
        bool decals = ReadAlignedBool(reader, end);

        int decalBufferCount = decals ? 3 : 0;
        float decalDrawDistance = 1000f;
        var dirRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        var punctualRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        if (end - reader.Position >= 35 * sizeof(int) + 4)
        {
            SkipBytes(reader, end, 35 * sizeof(int)); // 6*4 + 20*4 GlobalLightLoopSettings + 9*4 HDShadowInitParameters
            dirRes = ReadBinaryScalableIntSetting(reader, end);
            punctualRes = ReadBinaryScalableIntSetting(reader, end);
            SkipBinaryScalableSetting(reader, end); // shadowResolutionArea
            SkipBytes(reader, end, 6 * sizeof(int)); // shadow limits
            if (end - reader.Position >= 4 * sizeof(int))
            {
                int rawDrawDist = reader.ReadInt32();
                if (rawDrawDist > 0) decalDrawDistance = rawDrawDist;
                SkipBytes(reader, end, 2 * sizeof(int)); // atlasWidth, atlasHeight
                bool perChannelMask = ReadAlignedBool(reader, end);
                decalBufferCount = decals ? (perChannelMask ? 4 : 3) : 0;
            }
        }

        return (new(
            layers,
            decals,
            decalBufferCount,
            DecalSurfaceGradient: false,
            HighPrecisionDecalNormal: false,
            DecalLayers: false,
            DecalDrawDistance: decalDrawDistance,
            dirRes.R0, dirRes.R1, dirRes.R2, dirRes.R3,
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3,
            HdrpGeneration: generation,
            SupportedLitShaderMode: hasLitShaderMode ? rawLitShaderMode : 2,
            Provenance: hasLitShaderMode ? SettingProvenance.SerializedProven : SettingProvenance.Inferred),
            sssEnabled ? HdrpFrameSettings.DefaultSubsurfaceLevels : null);
    }

    private static (Scene3DHdrpFrameSettings Capabilities, HdrpSubsurfaceLevels? SubsurfaceLevels) ReadStrippedHdrp8CapabilitiesWithSss(
        ObjectReader reader, long end, int generation = 8)
    {
        // RenderPipelineSettings (HDRP 7/8 / Unity 2019.3-2020.1):
        // 10 ints (supportShadowMask..supportDistortion/etc.), then supportLightLayers, supportDecals, supportDecalLayers.
        RequireBytes(reader, end, 13 * sizeof(int));
        SkipBytes(reader, end, 5 * sizeof(int));
        bool sssEnabled = ReadAlignedBool(reader, end);
        SkipBytes(reader, end, 4 * sizeof(int));
        bool layers = ReadAlignedBool(reader, end);
        bool decals = ReadAlignedBool(reader, end);
        bool rawDecalLayers = ReadAlignedBool(reader, end);
        bool decalLayers = decals && rawDecalLayers;

        int decalBufferCount = decals ? 3 : 0;
        float decalDrawDistance = 1000f;
        var dirRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        var punctualRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        if (end - reader.Position >= 31 * sizeof(int) + 4)
        {
            SkipBytes(reader, end, 31 * sizeof(int)); // msaa/probe/lightLoop/shadowInit header before shadowResolutionDirectional
            dirRes = ReadBinaryScalableIntSetting(reader, end);
            punctualRes = ReadBinaryScalableIntSetting(reader, end);
            SkipBinaryScalableSetting(reader, end); // shadowResolutionArea
            SkipBytes(reader, end, 6 * sizeof(int)); // shadow limits
            if (end - reader.Position >= 4 * sizeof(int))
            {
                int rawDrawDist = reader.ReadInt32();
                if (rawDrawDist > 0) decalDrawDistance = rawDrawDist;
                SkipBytes(reader, end, 2 * sizeof(int)); // atlasWidth, atlasHeight
                bool perChannelMask = ReadAlignedBool(reader, end);
                decalBufferCount = decals ? (perChannelMask ? 4 : 3) : 0;
            }
        }

        return (new(
            layers,
            decals,
            decalBufferCount,
            DecalSurfaceGradient: false,
            HighPrecisionDecalNormal: false,
            DecalLayers: decalLayers,
            DecalDrawDistance: decalDrawDistance,
            dirRes.R0, dirRes.R1, dirRes.R2, dirRes.R3,
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3,
            HdrpGeneration: generation,
            SupportedLitShaderMode: 2,
            Provenance: SettingProvenance.Inferred),
            sssEnabled ? HdrpFrameSettings.DefaultSubsurfaceLevels : null);
    }

    private bool TryReadHdrp10FrameSettings(MonoBehaviour pipeline, MonoScript pipelineScript, out HdrpFrameSettings defaults)
    {
        defaults = default;
        if (TryReadFields(pipeline, pipelineScript, out var fields) && fields != null)
        {
            if (!fields.Contains("m_RenderPipelineSettings") || fields["m_RenderPipelineSettings"] is not IDictionary rps)
                return false;
            if (!fields.Contains("m_RenderingPathDefaultCameraFrameSettings") && !IsHdrp10Asset(pipeline))
                return false;

            var capabilities = ReadPipelineCapabilitiesFromFields(rps, generation: 10);
            ulong d1 = 0UL;
            ulong d2 = 0UL;
            if (fields.Contains("m_RenderingPathDefaultCameraFrameSettings")
                && fields["m_RenderingPathDefaultCameraFrameSettings"] is IDictionary camFrame
                && camFrame.Contains("bitDatas") && camFrame["bitDatas"] is IDictionary bitDatas)
            {
                d1 = bitDatas.Contains("data1") && bitDatas["data1"] is ulong v1 ? v1 : 0UL;
                d2 = bitDatas.Contains("data2") && bitDatas["data2"] is ulong v2 ? v2 : 0UL;
            }
            defaults = new HdrpFrameSettings(capabilities, d1, d2);
            return true;
        }

        if (!IsHdrp10Asset(pipeline) && !HasLayout(pipeline, Hdrp10PipelineHash))
            return false;

        bool knownReal10Hash = HasLayout(pipeline, Hdrp10PipelineHash);
        defaults = ReadBinaryBody(pipeline, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            int firstWord = bodySize >= 4 ? reader.ReadInt32() : -1;
            reader.Position = bodyStart;

            // Real Unity 2020.3 (HDRP 10.x) HDRenderPipelineAsset layout:
            //   0: m_Version (4B, 8..32) + 3x ObsoleteFrameSettings (3 * 172B) = 520B
            // 520: m_RenderPipelineResources (12B) + m_RenderPipelineRayTracingResources (12B) + m_DefaultVolumeProfile (12B)
            // 556: m_LensAttenuation (4B) + m_UseRenderGraph (4B)
            // 564: m_RenderingPathDefaultCameraFrameSettings (56B) + 2x reflection FrameSettings (2 * 56B)
            // 732: m_RenderPipelineSettings (with 8 lightLayerName strings, planarReflectionResolution, 8 decalLayerName strings)
            if (knownReal10Hash || (firstWord is >= 8 and <= 32 && bodySize >= 732 + 64))
            {
                try
                {
                    SkipBytes(reader, end, 4 + 3 * 172 + 3 * 12 + 4 + 4);
                    ulong d1Real = reader.ReadUInt64();
                    ulong d2Real = reader.ReadUInt64();
                    SkipBytes(reader, end, 40 + 56 + 56);
                    var (capsReal, sssLevelsReal) = ReadStrippedHdrp10SerializedCapabilitiesWithSss(reader, end);
                    HdrpSubsurfaceSelection? sssSelReal = sssLevelsReal.HasValue ? new(0, 1, sssLevelsReal.Value.Medium) : null;
                    return new HdrpFrameSettings(capsReal, d1Real, d2Real, sssLevelsReal, sssSelReal);
                }
                catch (InvalidDataException) when (!knownReal10Hash)
                {
                    reader.Position = bodyStart;
                }
            }

            // Compact HDRP 10 layout (without migration header):
            //  0: m_RenderPipelineResources (12B) + m_RenderPipelineRayTracingResources (12B) + m_DefaultVolumeProfile (12B)
            // 36: m_LensAttenuation (4B) + m_UseRenderGraph (4B) + m_DefaultLookDevProfile (12B)
            // 56: m_RenderingPathDefaultCameraFrameSettings (60B) + 2x reflection FrameSettings (2 * 60B)
            //236: m_RenderPipelineSettings
            RequireBytes(reader, end, 236 + 16);
            SkipBytes(reader, end, 56);
            ulong d1 = reader.ReadUInt64();
            ulong d2 = reader.ReadUInt64();
            SkipBytes(reader, end, 44 + 60 + 60); // remainder of camera FrameSettings + 2 reflection FrameSettings

            var (caps, sssLevels10) = ReadStrippedHdrp10CapabilitiesWithSss(reader, end);
            HdrpSubsurfaceSelection? sssSel10 = sssLevels10.HasValue ? new(0, 1, sssLevels10.Value.Medium) : null;
            return new HdrpFrameSettings(caps, d1, d2, sssLevels10, sssSel10);
        });
        return true;
    }

    private (PPtr<MonoBehaviour> DefaultProfile, int LensAttenuationMode, List<PPtr<MonoBehaviour>> DiffusionProfilePtrs) ReadHdrp10PipelineVolumeRefs(
        MonoBehaviour pipeline,
        MonoScript pipelineScript)
    {
        var dpPtrs = new List<PPtr<MonoBehaviour>>();
        if (TryReadFields(pipeline, pipelineScript, out var fields) && fields != null)
        {
            var ptr = fields.Contains("m_DefaultVolumeProfile")
                ? Pointer<MonoBehaviour>(fields["m_DefaultVolumeProfile"], pipeline.assetsFile)
                : new PPtr<MonoBehaviour>(0, 0, pipeline.assetsFile);
            int lensMode = fields.Contains("m_LensAttenuation") && fields["m_LensAttenuation"] is int lm ? lm : 0;
            if (fields.Contains("diffusionProfileSettingsList") && fields["diffusionProfileSettingsList"] is IList list)
            {
                foreach (var item in list)
                {
                    var p = Pointer<MonoBehaviour>(item, pipeline.assetsFile);
                    if (!p.IsNull) dpPtrs.Add(p);
                }
            }
            if (fields.Contains("diffusionProfileSettings"))
            {
                var p = Pointer<MonoBehaviour>(fields["diffusionProfileSettings"], pipeline.assetsFile);
                if (!p.IsNull) dpPtrs.Add(p);
            }
            return (ptr, lensMode, dpPtrs);
        }

        if (IsHdrp10Asset(pipeline) || HasLayout(pipeline, Hdrp10PipelineHash))
        {
            bool knownReal10Hash = HasLayout(pipeline, Hdrp10PipelineHash);
            var (vp, lm) = ReadBinaryBody(pipeline, (reader, end) =>
            {
                long bodyStart = reader.Position;
                long bodySize = end - bodyStart;
                int firstWord = bodySize >= 4 ? reader.ReadInt32() : -1;
                reader.Position = bodyStart;
                if (knownReal10Hash || (firstWord is >= 8 and <= 32 && bodySize >= 560))
                {
                    RequireBytes(reader, end, 560);
                    SkipBytes(reader, end, 4 + 3 * 172 + 2 * 12);
                    var volPtrReal = new PPtr<MonoBehaviour>(reader);
                    int lensReal = reader.ReadInt32();
                    return (volPtrReal, lensReal is 0 or 1 ? lensReal : 0);
                }
                RequireBytes(reader, end, 40);
                SkipBytes(reader, end, 24); // m_RenderPipelineResources + m_RenderPipelineRayTracingResources
                var volPtr = new PPtr<MonoBehaviour>(reader);
                int lens = reader.ReadInt32();
                return (volPtr, lens);
            });
            return (vp, lm, dpPtrs);
        }

        return (new PPtr<MonoBehaviour>(0, 0, pipeline.assetsFile), 0, dpPtrs);
    }

    private static (ulong Data1, ulong Data2) ReadGlobalCameraFrameBitsFromFields(
        IDictionary globalFields,
        out HdrpSubsurfaceSelection? sssSelection)
    {
        sssSelection = null;
        if (HdrpFrameSettings.FindManagedReferenceData(globalFields, "RenderingPathFrameSettings") is { } refData
            && refData.Contains("m_Camera") && refData["m_Camera"] is IDictionary cam
            && cam.Contains("bitDatas") && cam["bitDatas"] is IDictionary bits)
        {
            ulong d1 = bits.Contains("data1") && bits["data1"] is ulong v1 ? v1 : 0UL;
            ulong d2 = bits.Contains("data2") && bits["data2"] is ulong v2 ? v2 : 0UL;
            sssSelection = cam.Contains("sssQualityMode") ? HdrpSubsurfaceSelection.Read(cam) : null;
            return (d1, d2);
        }
        throw new InvalidDataException("Invalid HDRP global camera frame settings.");
    }

    private static Scene3DHdrpFrameSettings ReadPipelineCapabilitiesFromFields(IDictionary settings, int generation)
    {
        bool layers = ReadOptionalFlag(settings, "supportLightLayers", false);
        bool decals = ReadOptionalFlag(settings, "supportDecals", false);
        bool decalLayers = decals && ReadOptionalFlag(settings, "supportDecalLayers", false);
        bool gradient = decals && ReadOptionalFlag(settings, "supportSurfaceGradient", false);
        bool highPrecision = gradient && ReadOptionalFlag(settings, "decalNormalBufferHP", false);
        int decalBufferCount = 0;
        float decalDrawDistance = 1000f;
        if (settings.Contains("decalSettings") && settings["decalSettings"] is IDictionary decalSettings)
        {
            if (decals)
                decalBufferCount = ReadOptionalFlag(decalSettings, "perChannelMask", false) ? 4 : 3;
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
            decalBufferCount = 3;
        }

        var dirRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        var punctualRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        if (settings.Contains("hdShadowInitParams") && settings["hdShadowInitParams"] is IDictionary shadowInit)
        {
            dirRes = ReadScalableIntSettingFromDict(shadowInit, "shadowResolutionDirectional", dirRes);
            punctualRes = ReadScalableIntSettingFromDict(shadowInit, "shadowResolutionPunctual", punctualRes);
        }

        int supportedLitShaderMode = 2;
        SettingProvenance provenance = SettingProvenance.Inferred;
        if (settings.Contains("supportedLitShaderMode") && settings["supportedLitShaderMode"] is int lsm && lsm is >= 0 and <= 2)
        {
            supportedLitShaderMode = lsm;
            provenance = SettingProvenance.SerializedProven;
        }

        return new(
            layers,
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

    private static (int R0, int R1, int R2, int R3) ReadScalableIntSettingFromDict(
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

    private static (Scene3DHdrpFrameSettings Capabilities, HdrpSubsurfaceLevels? SubsurfaceLevels) ReadStrippedHdrp10SerializedCapabilitiesWithSss(
        ObjectReader reader, long end)
    {
        var sssLevels = HdrpFrameSettings.ReadSubsurfaceLevels(reader, hasAttenuation: false);
        _ = ReadAlignedBool(reader, end); // supportVolumetrics
        bool layers = ReadAlignedBool(reader, end);
        for (int i = 0; i < 8; i++)
            SkipBinaryString(reader, end); // lightLayerName0..7
        SkipBytes(reader, end, 7 * sizeof(int)); // supportDistortion..customBufferFormat
        int rawLitShaderMode = reader.ReadInt32();
        bool hasLitShaderMode = rawLitShaderMode is >= 0 and <= 2;
        SkipBinaryScalableSetting(reader, end); // planarReflectionResolution
        bool decals = ReadAlignedBool(reader, end);
        bool rawDecalLayers = ReadAlignedBool(reader, end);
        bool decalLayers = decals && rawDecalLayers;
        for (int i = 0; i < 8; i++)
            SkipBinaryString(reader, end); // decalLayerName0..7

        // 9 ints (msaaSampleCount..supportedRayTracingMode) + 2 ints (probeVolumeSettings) + 19 ints (GlobalLightLoopSettings on Unity 2020.1+) + 11 ints (hdShadowInitParams)
        SkipBytes(reader, end, (9 + 2 + 19 + 11) * sizeof(int));
        var dirRes = ReadBinaryScalableIntSetting(reader, end);
        var punctualRes = ReadBinaryScalableIntSetting(reader, end);
        SkipBinaryScalableSetting(reader, end); // shadowResolutionArea
        SkipBytes(reader, end, 6 * sizeof(int)); // shadow limits & screen-space shadow settings

        int decalBufferCount = decals ? 3 : 0;
        float decalDrawDistance = 1000f;
        if (end - reader.Position >= 4 * sizeof(int))
        {
            int rawDrawDist = reader.ReadInt32();
            if (rawDrawDist > 0) decalDrawDistance = rawDrawDist;
            SkipBytes(reader, end, 2 * sizeof(int)); // atlasWidth, atlasHeight
            bool perChannelMask = ReadAlignedBool(reader, end);
            decalBufferCount = decals ? (perChannelMask ? 4 : 3) : 0;
        }

        return (new(
            layers,
            decals,
            decalBufferCount,
            DecalSurfaceGradient: false,
            HighPrecisionDecalNormal: false,
            DecalLayers: decalLayers,
            DecalDrawDistance: decalDrawDistance,
            dirRes.R0, dirRes.R1, dirRes.R2, dirRes.R3,
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3,
            HdrpGeneration: 10,
            SupportedLitShaderMode: hasLitShaderMode ? rawLitShaderMode : 2,
            Provenance: hasLitShaderMode ? SettingProvenance.SerializedProven : SettingProvenance.Inferred), sssLevels);
    }

    private static (Scene3DHdrpFrameSettings Capabilities, HdrpSubsurfaceLevels? SubsurfaceLevels) ReadStrippedHdrp10CapabilitiesWithSss(
        ObjectReader reader, long end, int generation = 10)
    {
        var sssLevels = HdrpFrameSettings.ReadSubsurfaceLevels(reader, hasAttenuation: false);
        SkipBytes(reader, end, sizeof(int));     // supportVolumetrics (no supportVolumetricClouds in HDRP 9/10)
        bool layers = ReadAlignedBool(reader, end);
        SkipBytes(reader, end, 6 * sizeof(int)); // supportDistortion..supportCustomPass
        int rawLitShaderMode = reader.ReadInt32();
        bool hasLitShaderMode = rawLitShaderMode is >= 0 and <= 2;
        bool decals = ReadAlignedBool(reader, end);
        if (reader.Position >= end)
            return (new(layers, decals, decals ? 3 : 0, HdrpGeneration: generation,
                SupportedLitShaderMode: hasLitShaderMode ? rawLitShaderMode : 2,
                Provenance: hasLitShaderMode ? SettingProvenance.SerializedProven : SettingProvenance.Inferred), sssLevels);
        bool rawDecalLayers = ReadAlignedBool(reader, end);
        bool decalLayers = decals && rawDecalLayers;

        // Remaining HDRP 9/10 RenderPipelineSettings before decalSettings if full body is present:
        // msaaSampleCount..supportRayTracing (8 ints), GlobalProbeVolumeSettings + GlobalLightLoopSettings + HDShadowInitParameters.
        // If caller serialized a compact/truncated body, return cleanly with defaults for shadow resolutions & 3RT decals.
        int decalBufferCount = decals ? 3 : 0;
        float decalDrawDistance = 1000f;
        var dirRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        var punctualRes = (R0: 256, R1: 512, R2: 1024, R3: 2048);
        if (end - reader.Position >= (8 + 20 + 11) * sizeof(int))
        {
            SkipBytes(reader, end, 8 * sizeof(int));  // msaaSampleCount..supportRayTracing
            SkipBytes(reader, end, 20 * sizeof(int)); // probeVolumeSettings + GlobalLightLoopSettings (HDRP 9/10)
            SkipBytes(reader, end, 11 * sizeof(int)); // hdShadowInitParams before shadowResolutionDirectional
            dirRes = ReadBinaryScalableIntSetting(reader, end);
            punctualRes = ReadBinaryScalableIntSetting(reader, end);
            SkipBinaryScalableSetting(reader, end); // area resolution
            SkipBytes(reader, end, 6 * sizeof(int)); // shadow limits
            if (end - reader.Position >= 4 * sizeof(int))
            {
                int rawDrawDist = reader.ReadInt32();
                if (rawDrawDist > 0) decalDrawDistance = rawDrawDist;
                SkipBytes(reader, end, 2 * sizeof(int)); // atlasWidth, atlasHeight
                bool perChannelMask = ReadAlignedBool(reader, end);
                decalBufferCount = decals ? (perChannelMask ? 4 : 3) : 0;
            }
        }

        return (new(
            layers,
            decals,
            decalBufferCount,
            DecalSurfaceGradient: false,
            HighPrecisionDecalNormal: false,
            DecalLayers: decalLayers,
            DecalDrawDistance: decalDrawDistance,
            dirRes.R0, dirRes.R1, dirRes.R2, dirRes.R3,
            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3,
            HdrpGeneration: generation,
            SupportedLitShaderMode: hasLitShaderMode ? rawLitShaderMode : 2,
            Provenance: hasLitShaderMode ? SettingProvenance.SerializedProven : SettingProvenance.Inferred), sssLevels);
    }

    private static (Scene3DHdrpFrameSettings Capabilities, HdrpSubsurfaceLevels? SubsurfaceLevels) ReadStrippedHdrp17Or18CapabilitiesWithSss(
        ObjectReader reader,
        long end,
        int generation,
        int minorGen)
    {
        long bodyStart = reader.Position;
        int[] minorCandidates = generation >= 18 || minorGen >= 7
            ? [7, 5, 3, 0]
            : minorGen >= 5
                ? [5, 7, 3, 0]
                : [3, 5, 0];
        for (int i = 0; i < minorCandidates.Length; i++)
        {
            reader.Position = bodyStart;
            try
            {
                return ReadStrippedHdrp17VariantCapabilitiesWithSss(reader, end, generation, minorCandidates[i]);
            }
            catch (InvalidDataException) when (i + 1 < minorCandidates.Length)
            {
            }
        }
        throw new InvalidDataException("Invalid HDRP 17/18 binary layout.");
    }

    private static (Scene3DHdrpFrameSettings Capabilities, HdrpSubsurfaceLevels? SubsurfaceLevels) ReadStrippedHdrp17VariantCapabilitiesWithSss(
        ObjectReader reader,
        long end,
        int generation,
        int minorGen)
    {
        // HDRP 17.3/17.5/17.7/18 migration fields precede HDRenderPipelineAsset fields:
        // m_Version (4), 3x ObsoleteFrameSettings (3*172), 2x PPtr (24), 3x FrameSettings (3*64),
        // 4x string lists, 2 ints, obsolete diffusion profile PPtr list,
        // then 6000.3 added m_ShouldUseConservativeEnclosingSphere (4B), and 6000.5 added m_NumIterationsEnclosingSphere (4B).
        SkipBytes(reader, end, sizeof(int)); // m_Version
        SkipBytes(reader, end, 3 * 172);     // 3x ObsoleteFrameSettings
        SkipBytes(reader, end, 2 * 12);      // m_ObsoleteDefaultVolumeProfile, m_ObsoleteDefaultLookDevProfile
        SkipBytes(reader, end, 3 * 64);      // 3x FrameSettings
        for (int i = 0; i < 4; i++)
            SkipBinaryStringList(reader, end);
        SkipBytes(reader, end, 2 * sizeof(int));
        SkipBinaryPPtrList(reader, end);

        if (minorGen >= 3) SkipBytes(reader, end, sizeof(int)); // m_ShouldUseConservativeEnclosingSphere (6000.3+)
        if (minorGen >= 5) SkipBytes(reader, end, sizeof(int)); // m_NumIterationsEnclosingSphere (6000.5+)

        var sssLevels = HdrpFrameSettings.ReadSubsurfaceLevels(reader, hasAttenuation: minorGen >= 3);
        SkipBinaryScalableSetting(reader, end);  // sssDownsampleSteps
        SkipBytes(reader, end, 2 * sizeof(int)); // supportVolumetrics, supportVolumetricClouds
        bool layers = ReadAlignedBool(reader, end);
        SkipBytes(reader, end, sizeof(int)); // renderingLayerMaskBuffer
        long postLayerBufPos = reader.Position;
        int[] waterToLitCandidates = minorGen >= 7
            ? [22, 23, 21, 18]
            : minorGen >= 5
                ? [22]
                : minorGen >= 3
                    ? [21]
                    : [18];
        (int LightLoopInts, int ShadowLimitInts)[] tailCandidates = minorGen >= 7
            ? [(26, 7), (26, 6), (27, 7), (27, 6)]
            : minorGen >= 5
                ? [(26, 7), (26, 6)]
                : [(26, 6)];

        for (int w = 0; w < waterToLitCandidates.Length; w++)
        {
            reader.Position = postLayerBufPos;
            try
            {
                SkipBytes(reader, end, waterToLitCandidates[w] * sizeof(int)); // supportWater..supportCustomPass
                int rawLitShaderMode = reader.ReadInt32();
                if (rawLitShaderMode is < 0 or > 2)
                    throw new InvalidDataException("Invalid HDRP supportedLitShaderMode.");
                SkipBinaryScalableSetting(reader, end); // planarReflectionResolution
                SkipBinaryScalableSetting(reader, end); // cubeReflectionResolution
                bool decals = ReadAlignedBool(reader, end);
                if (reader.Position >= end)
                    return (new(layers, decals, 0, HdrpGeneration: generation,
                        SupportedLitShaderMode: rawLitShaderMode,
                        Provenance: SettingProvenance.SerializedProven), sssLevels);
                bool rawDecalLayers = ReadAlignedBool(reader, end);
                bool rawGradient = ReadAlignedBool(reader, end);
                bool rawHighPrecision = ReadAlignedBool(reader, end);
                SkipBytes(reader, end, 21 * sizeof(int)); // supportHighQualityLineRendering..supportedRayTracingMode
                long postLinesPos = reader.Position;
                for (int i = 0; i < tailCandidates.Length; i++)
                {
                    reader.Position = postLinesPos;
                    try
                    {
                        SkipBytes(reader, end, tailCandidates[i].LightLoopInts * sizeof(int));
                        SkipBytes(reader, end, 14 * sizeof(int)); // hdShadowInitParams before shadowResolutionDirectional
                        var dirRes = ReadBinaryScalableIntSetting(reader, end);
                        var punctualRes = ReadBinaryScalableIntSetting(reader, end);
                        SkipBinaryScalableSetting(reader, end); // area resolution
                        SkipBytes(reader, end, tailCandidates[i].ShadowLimitInts * sizeof(int)); // shadow limits
                        RequireBytes(reader, end, 3 * sizeof(int));
                        int rawDrawDistance = reader.ReadInt32();
                        int atlasWidth = reader.ReadInt32();
                        int atlasHeight = reader.ReadInt32();
                        if (rawDrawDistance < 0 || atlasWidth <= 0 || atlasHeight <= 0)
                            throw new InvalidDataException("Invalid HDRP decal atlas settings.");
                        float decalDrawDistance = rawDrawDistance > 0 ? rawDrawDistance : 1000f;
                        SkipBinaryScalableSetting(reader, end); // transparentTextureResolution
                        bool perChannelMask = ReadAlignedBool(reader, end);
                        bool gradient = decals && rawGradient;
                        bool highPrecision = gradient && rawHighPrecision;
                        bool decalLayers = decals && rawDecalLayers;
                        return (new(
                            layers,
                            decals,
                            decals ? (perChannelMask ? 4 : 3) : 0,
                            gradient,
                            highPrecision,
                            decalLayers,
                            decalDrawDistance,
                            dirRes.R0, dirRes.R1, dirRes.R2, dirRes.R3,
                            punctualRes.R0, punctualRes.R1, punctualRes.R2, punctualRes.R3,
                            HdrpGeneration: generation,
                            SupportedLitShaderMode: rawLitShaderMode,
                            Provenance: SettingProvenance.SerializedProven), sssLevels);
                    }
                    catch (InvalidDataException) when (i + 1 < tailCandidates.Length)
                    {
                    }
                }
            }
            catch (InvalidDataException) when (w + 1 < waterToLitCandidates.Length)
            {
            }
        }
        throw new InvalidDataException("Invalid HDRP 17/18 binary layout.");
    }

    private static void SkipBinaryStringList(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, sizeof(int));
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("Invalid HDRP string list count.");
        for (int i = 0; i < count; i++)
        {
            RequireBytes(reader, end, sizeof(int));
            int len = reader.ReadInt32();
            SkipBytes(reader, end, len);
            reader.AlignStream();
        }
    }

    private static void SkipBinaryPPtrList(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, sizeof(int));
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("Invalid HDRP PPtr list count.");
        SkipBytes(reader, end, (long)count * 12);
    }

    private static void SkipBinaryScalableSetting(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, sizeof(int));
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("Invalid HDRP scalable setting count.");
        SkipBytes(reader, end, (long)count * sizeof(int));
        RequireBytes(reader, end, sizeof(int));
        int idLen = reader.ReadInt32();
        SkipBytes(reader, end, idLen);
        reader.AlignStream();
    }

    private static (int R0, int R1, int R2, int R3) ReadBinaryScalableIntSetting(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, sizeof(int));
        int count = reader.ReadInt32();
        if (count < 0)
            throw new InvalidDataException("Invalid HDRP scalable setting count.");
        RequireBytes(reader, end, (long)count * sizeof(int));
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
        RequireBytes(reader, end, sizeof(int));
        int idLen = reader.ReadInt32();
        SkipBytes(reader, end, idLen);
        reader.AlignStream();
        return (r0, r1, r2, r3);
    }

    private static Scene3DHdrpVolume MergeVolumeOverrides(Scene3DHdrpVolume baseVol, Scene3DHdrpVolume ov) =>
        baseVol with
        {
            VisualEnvironment = ov.VisualEnvironment != null && baseVol.VisualEnvironment != null
                ? new(ov.VisualEnvironment.SkyType ?? baseVol.VisualEnvironment.SkyType,
                    ov.VisualEnvironment.SkyAmbientMode ?? baseVol.VisualEnvironment.SkyAmbientMode)
                : (ov.VisualEnvironment ?? baseVol.VisualEnvironment),
            HdriSky = ov.HdriSky ?? baseVol.HdriSky,
            PhysicallyBasedSky = ov.PhysicallyBasedSky ?? baseVol.PhysicallyBasedSky,
            GradientSky = ov.GradientSky ?? baseVol.GradientSky,
            IndirectLighting = ov.IndirectLighting ?? baseVol.IndirectLighting,
            Exposure = ov.Exposure ?? baseVol.Exposure,
            Tonemapping = ov.Tonemapping ?? baseVol.Tonemapping,
            ColorAdjustments = ov.ColorAdjustments ?? baseVol.ColorAdjustments,
            ShadowSettings = ov.ShadowSettings ?? baseVol.ShadowSettings,
            Fog = ov.Fog ?? baseVol.Fog,
            Bloom = ov.Bloom ?? baseVol.Bloom,
            Vignette = ov.Vignette ?? baseVol.Vignette,
            AmbientOcclusion = ov.AmbientOcclusion ?? baseVol.AmbientOcclusion,
            ContactShadows = ov.ContactShadows ?? baseVol.ContactShadows,
            WhiteBalance = ov.WhiteBalance ?? baseVol.WhiteBalance,
            LiftGammaGain = ov.LiftGammaGain ?? baseVol.LiftGammaGain,
            ShadowsMidtonesHighlights = ov.ShadowsMidtonesHighlights ?? baseVol.ShadowsMidtonesHighlights,
            ScreenSpaceReflection = ov.ScreenSpaceReflection ?? baseVol.ScreenSpaceReflection,
            MicroShadows = ov.MicroShadows ?? baseVol.MicroShadows,
            GlobalIllumination = ov.GlobalIllumination ?? baseVol.GlobalIllumination
        };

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

        var (ok, header) = ReadBinaryBody(volume, static (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            if (bodySize < 28)
                return (false, (false, 0f, 0f, 0f, new PPtr<MonoBehaviour>(0, 0, reader.assetsFile)));

            if (TryReadHdrpVolumeHeaderAt(reader, bodyStart, end, allowUnclampedWeight: bodySize == 28, out var exact))
                return (true, exact);
            if (bodySize > 28 && TryReadHdrpVolumeHeaderAt(reader, end - 28, end, allowUnclampedWeight: false, out var suffix))
                return (true, suffix);
            return (false, (false, 0f, 0f, 0f, new PPtr<MonoBehaviour>(0, 0, reader.assetsFile)));
        });
        if (!ok)
            return false;
        (isGlobal, priority, blendDistance, weight, sharedProfile) = header;
        return true;

        static bool TryReadHdrpVolumeHeaderAt(
            ObjectReader reader,
            long offset,
            long end,
            bool allowUnclampedWeight,
            out (bool IsGlobal, float Priority, float BlendDistance, float Weight, PPtr<MonoBehaviour> Profile) result)
        {
            result = default;
            if (offset < 0 || end - offset < 28)
                return false;
            reader.Position = offset;
            if (!TryReadSafeAlignedBool(reader, end, out bool globalFlag))
                return false;
            float prio = reader.ReadSingle();
            float blend = reader.ReadSingle();
            float w = reader.ReadSingle();
            if (!float.IsFinite(prio) || !float.IsFinite(blend) || !float.IsFinite(w))
                return false;
            if (!allowUnclampedWeight && (blend < 0f || w is < 0f or > 1f))
                return false;
            var profilePtr = new PPtr<MonoBehaviour>(reader);
            if (!allowUnclampedWeight && !IsValidPPtr(reader.assetsFile, profilePtr))
                return false;
            result = (globalFlag, prio, blend, w, profilePtr);
            return true;
        }
    }

    private Scene3DHdrpVolume? ReadHdrpVolumeProfile(
        MonoBehaviour profile,
        bool isGlobal,
        float priority,
        float weight,
        float blendDistance,
        int layer,
        Scene3DVolumeCollider[]? colliders,
        Action<SerializedFile, PPtr<MonoBehaviour>>? collectDiffusionProfilePtr = null)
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
        else
        {
            bool knownProfileHash = HasLayout(profile, VolumeProfileHash14) || HasLayout(profile, VolumeProfileHash13)
                || HasLayout(profile, VolumeProfileHash12) || HasLayout(profile, VolumeProfileHash8)
                || IsLegacyHdrp7To9VolumeAsset(profile) || IsHdrp10Asset(profile) || IsHdrp17Point3OrNewer(profile);
            var parsedPtrs = ReadBinaryBody(profile, (reader, end) =>
            {
                if (end - reader.Position < sizeof(int))
                    return (PPtr<MonoBehaviour>[]?)null;
                int count = reader.ReadInt32();
                if (count < 0 || (long)count * 12 > end - reader.Position)
                {
                    if (knownProfileHash)
                        throw new InvalidDataException("Invalid HDRP VolumeProfile component count.");
                    return null;
                }
                var ptrs = new PPtr<MonoBehaviour>[count];
                for (int i = 0; i < count; i++)
                {
                    var p = new PPtr<MonoBehaviour>(reader);
                    if (!knownProfileHash && !IsValidPPtr(reader.assetsFile, p))
                        return null;
                    ptrs[i] = p;
                }
                return ptrs;
            });
            if (parsedPtrs == null)
                return null;
            componentPtrs = parsedPtrs;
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
        Scene3DHdrpFogOverride? fog = null;
        Scene3DHdrpBloomOverride? bloom = null;
        Scene3DHdrpVignetteOverride? vignette = null;
        Scene3DHdrpAoOverride? ambientOcclusion = null;
        Scene3DHdrpContactShadowsOverride? contactShadows = null;
        Scene3DUrpWhiteBalanceOverride? whiteBalance = null;
        Scene3DUrpLiftGammaGainOverride? liftGammaGain = null;
        Scene3DUrpShadowsMidtonesHighlightsOverride? shadowsMidtonesHighlights = null;
        Scene3DHdrpSsrOverride? screenSpaceReflection = null;
        Scene3DHdrpMicroShadowsOverride? microShadows = null;
        Scene3DHdrpGlobalIlluminationOverride? globalIllumination = null;
        Scene3DColorCurvesOverride? colorCurves = null;
        Scene3DChannelMixerOverride? channelMixer = null;
        Scene3DColorLookupOverride? colorLookup = null;
        Scene3DSplitToningOverride? splitToning = null;
        Scene3DPaniniProjectionOverride? paniniProjection = null;
        Scene3DDofOverride? depthOfField = null;
        Scene3DMotionBlurOverride? motionBlur = null;
        Scene3DChromaticAberrationOverride? chromaticAberration = null;
        Scene3DLensDistortionOverride? lensDistortion = null;
        Scene3DFilmGrainOverride? filmGrain = null;

        foreach (var ptr in componentPtrs)
        {
            if (ptr.IsNull) continue;
            var comp = Resolve(profile.assetsFile, ptr);
            if (comp.m_Script.IsNull) continue;
            var compScript = Script(comp);
            if (!IsHdrpNamespace(compScript.m_Namespace)) continue;

            try
            {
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
                    case "Fog":
                        if (ReadFog(comp, compScript) is { } fg) fog = fg;
                        break;
                    case "Bloom":
                        if (ReadBloom(comp, compScript) is { } bl) bloom = bl;
                        break;
                    case "Vignette":
                        if (ReadVignette(comp, compScript) is { } vg) vignette = vg;
                        break;
                    case "ScreenSpaceAmbientOcclusion":
                    case "AmbientOcclusion":
                        if (ReadAmbientOcclusion(comp, compScript) is { } ao) ambientOcclusion = ao;
                        break;
                    case "ContactShadows":
                        if (ReadContactShadows(comp, compScript) is { } cs) contactShadows = cs;
                        break;
                    case "WhiteBalance":
                        if (ReadWhiteBalance(comp, compScript) is { } wb) whiteBalance = wb;
                        break;
                    case "LiftGammaGain":
                        if (ReadLiftGammaGain(comp, compScript) is { } lgg) liftGammaGain = lgg;
                        break;
                    case "ShadowsMidtonesHighlights":
                        if (ReadShadowsMidtonesHighlights(comp, compScript) is { } smh) shadowsMidtonesHighlights = smh;
                        break;
                    case "ScreenSpaceReflection":
                        if (ReadScreenSpaceReflection(comp, compScript) is { } ssr) screenSpaceReflection = ssr;
                        break;
                    case "MicroShadows":
                        if (ReadMicroShadows(comp, compScript) is { } ms) microShadows = ms;
                        break;
                    case "GlobalIllumination":
                        if (ReadGlobalIllumination(comp, compScript) is { } gi) globalIllumination = gi;
                        break;
                    case "ColorCurves":
                        if (ReadHdrpColorCurves(comp, compScript) is { HasAnyOverride: true } cc) colorCurves = cc;
                        break;
                    case "ChannelMixer":
                        if (ReadHdrpChannelMixer(comp, compScript) is { HasAnyOverride: true } cm) channelMixer = cm;
                        break;
                    case "ColorLookup":
                        if (ReadHdrpColorLookup(comp, compScript) is { HasAnyOverride: true } cl) colorLookup = cl;
                        break;
                    case "SplitToning":
                        if (ReadHdrpSplitToning(comp, compScript) is { HasAnyOverride: true } st) splitToning = st;
                        break;
                    case "PaniniProjection":
                        if (ReadHdrpPaniniProjection(comp, compScript) is { HasAnyOverride: true } pp) paniniProjection = pp;
                        break;
                    case "DepthOfField":
                        if (ReadHdrpDepthOfField(comp, compScript) is { HasAnyOverride: true } dof) depthOfField = dof;
                        break;
                    case "MotionBlur":
                        if (ReadHdrpMotionBlur(comp, compScript) is { HasAnyOverride: true } mb) motionBlur = mb;
                        break;
                    case "ChromaticAberration":
                        if (ReadHdrpChromaticAberration(comp, compScript) is { HasAnyOverride: true } ch) chromaticAberration = ch;
                        break;
                    case "LensDistortion":
                        if (ReadHdrpLensDistortion(comp, compScript) is { HasAnyOverride: true } ld) lensDistortion = ld;
                        break;
                    case "FilmGrain":
                        if (ReadHdrpFilmGrain(comp, compScript) is { HasAnyOverride: true } fg2) filmGrain = fg2;
                        break;
                    case "DiffusionProfileList":
                        if (collectDiffusionProfilePtr != null)
                            ReadDiffusionProfileList(comp, compScript, collectDiffusionProfilePtr);
                        break;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"HDRP volume component '{compScript.m_ClassName}' ({comp.assetsFile.fileName}#{comp.m_PathID}) could not be read: {ex.Message}");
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
            shadowSettings,
            fog,
            bloom,
            vignette,
            ambientOcclusion,
            contactShadows)
        {
            WhiteBalance = whiteBalance,
            LiftGammaGain = liftGammaGain,
            ShadowsMidtonesHighlights = shadowsMidtonesHighlights,
            ScreenSpaceReflection = screenSpaceReflection,
            MicroShadows = microShadows,
            GlobalIllumination = globalIllumination,
            ColorCurves = colorCurves,
            ChannelMixer = channelMixer,
            ColorLookup = colorLookup,
            SplitToning = splitToning,
            PaniniProjection = paniniProjection,
            DepthOfField = depthOfField,
            MotionBlur = motionBlur,
            ChromaticAberration = chromaticAberration,
            LensDistortion = lensDistortion,
            FilmGrain = filmGrain
        };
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

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && (HasLayout(comp, VisualEnvironmentHash8) || IsLegacyHdrp7To9VolumeAsset(comp));
        bool hasKnownLeadingVersion17 = HasLayout(comp, VisualEnvironmentHash17);
        bool hasKnownNoVersion17 = HasLayout(comp, VisualEnvironmentHash17Point3);
        bool hasKnown12To14 = HasLayout(comp, VisualEnvironmentHash14) || HasLayout(comp, VisualEnvironmentHash13) || HasLayout(comp, VisualEnvironmentHash12);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodyLen = end - bodyStart;
            if (bodyLen < 20 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpVisualEnvironmentOverride?)null;
            long afterActive = reader.Position;

            if (isHdrp8 && !hasKnownLeadingVersion17 && !hasKnownNoVersion17 && !hasKnown12To14)
            {
                if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn)
                    && TryReadVeLegacy(reader, afterDn, end, out var dnOv))
                    return dnOv;
                if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    && TryReadVeLegacy(reader, afterActive + 4, end, out var advOv))
                    return advOv;
                return TryReadVeLegacy(reader, afterActive, end, out var raw8Ov) ? raw8Ov : null;
            }

            if (isHdrp10 && !hasKnownLeadingVersion17 && !hasKnownNoVersion17 && !hasKnown12To14)
            {
                if (bodyLen >= 32 && TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    && TryReadVeLegacy(reader, afterActive + 4, end, out var adv10Ov))
                    return adv10Ov;
                if (TryReadVeLegacy(reader, afterActive, end, out var raw10Ov))
                    return raw10Ov;
                return TryReadVeModern(reader, afterActive, end, skipLeadingVersion: false, out var mod10Ov) ? mod10Ov : null;
            }

            if (hasKnownLeadingVersion17)
                return TryReadVeModern(reader, afterActive, end, skipLeadingVersion: true, out var v17Ov) ? v17Ov : null;

            if (hasKnownNoVersion17 || hasKnown12To14)
                return TryReadVeModern(reader, afterActive, end, skipLeadingVersion: false, out var v14Ov) ? v14Ov : null;

            // Unseen TypeHash across HDRP 12-18+: try no leading version first (verified on HDRP 17.3 96B), then leading m_Version, then legacy.
            if (TryReadVeModern(reader, afterActive, end, skipLeadingVersion: false, out var autoNoVer))
                return autoNoVer;
            if (TryReadVeModern(reader, afterActive, end, skipLeadingVersion: true, out var autoVer))
                return autoVer;
            if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterFallbackDn)
                && TryReadVeLegacy(reader, afterFallbackDn, end, out var autoDn))
                return autoDn;
            if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                && TryReadVeLegacy(reader, afterActive + 4, end, out var autoAdv))
                return autoAdv;
            return TryReadVeLegacy(reader, afterActive, end, out var autoLegacy) ? autoLegacy : null;
        });

        static bool TryReadVeLegacy(ObjectReader r, long offset, long end, out Scene3DHdrpVisualEnvironmentOverride? ov)
        {
            ov = null;
            if (end - offset < 16) return false;
            r.Position = offset;
            if (!TryReadSafeEnumParam<Scene3DHdrpSkyType>(r, end, out var skyType)
                || !TryReadSafeEnumParam<Scene3DHdrpSkyAmbientMode>(r, end, out var ambientMode))
                return false;
            var candidate = new Scene3DHdrpVisualEnvironmentOverride(skyType, ambientMode);
            ov = candidate.HasAnyOverride ? candidate : null;
            return true;
        }

        static bool TryReadVeModern(ObjectReader r, long offset, long end, bool skipLeadingVersion, out Scene3DHdrpVisualEnvironmentOverride? ov)
        {
            ov = null;
            int minBytes = skipLeadingVersion ? 28 : 24;
            if (end - offset < minBytes) return false;
            r.Position = offset;
            if (skipLeadingVersion)
            {
                int ver = r.ReadInt32();
                if (ver < 0) return false;
            }
            if (!TryReadSafeEnumParam<Scene3DHdrpSkyType>(r, end, out var skyType))
                return false;
            if (!TryReadSafeAlignedBool(r, end, out _)) // cloudType overrideState
                return false;
            _ = r.ReadInt32(); // cloudType value
            if (!TryReadSafeEnumParam<Scene3DHdrpSkyAmbientMode>(r, end, out var ambientMode))
                return false;
            var candidate = new Scene3DHdrpVisualEnvironmentOverride(skyType, ambientMode);
            ov = candidate.HasAnyOverride ? candidate : null;
            return true;
        }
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

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && (HasLayout(comp, HdriSkyHash8) || IsLegacyHdrp7To9VolumeAsset(comp));
        bool isHdrp17 = HasLayout(comp, HdriSkyHash17) || IsHdrp17Point3OrNewer(comp);
        bool hasKnownModern = HasLayout(comp, HdriSkyHash17) || HasLayout(comp, HdriSkyHash14) || HasLayout(comp, HdriSkyHash13) || HasLayout(comp, HdriSkyHash12);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 108 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpHdriSkyOverride?)null;
            long afterActive = reader.Position;

            if (isHdrp8 && !hasKnownModern)
            {
                bool exactHdrp8 = HasLayout(comp, HdriSkyHash8);
                if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn)
                    && TryReadHdriSky8At(reader, afterDn, end, comp.assetsFile, checkLocalObject: true, out var dnOv))
                    return dnOv;
                if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    && TryReadHdriSky8At(reader, afterActive + 4, end, comp.assetsFile, checkLocalObject: true, out var advOv))
                    return advOv;
                if (TryReadHdriSky8At(reader, afterActive, end, comp.assetsFile, checkLocalObject: true, out var rawOv))
                    return rawOv;
                if (exactHdrp8)
                {
                    if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterExactDn)
                        && TryReadHdriSky8At(reader, afterExactDn, end, comp.assetsFile, checkLocalObject: false, out var exactDnOv))
                        return exactDnOv;
                    if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                        && TryReadHdriSky8At(reader, afterActive + 4, end, comp.assetsFile, checkLocalObject: false, out var exactAdvOv))
                        return exactAdvOv;
                    if (TryReadHdriSky8At(reader, afterActive, end, comp.assetsFile, checkLocalObject: false, out var exactRawOv))
                        return exactRawOv;
                }
                return null;
            }

            if (isHdrp10 && !hasKnownModern)
            {
                if (bodyLen >= 132 && TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    && TryReadHdriSky8At(reader, afterActive + 4, end, comp.assetsFile, checkLocalObject: true, out var adv10Ov))
                    return adv10Ov;
                return TryReadHdriSkyModernAt(reader, afterActive, end, skipScrollBlock: false, comp.assetsFile, checkLocalObject: true, out var compact10Ov) ? compact10Ov : null;
            }

            if (hasKnownModern)
                return TryReadHdriSkyModernAt(reader, afterActive, end, skipScrollBlock: HasLayout(comp, HdriSkyHash17), comp.assetsFile, checkLocalObject: false, out var exactOv) ? exactOv : null;

            // Unseen TypeHash across HDRP 12-18+: probe 17+ scroll header vs 12-15 layout using PPtr validity.
            if (isHdrp17 && TryReadHdriSkyModernAt(reader, afterActive, end, skipScrollBlock: true, comp.assetsFile, checkLocalObject: true, out var modern17Ov))
                return modern17Ov;
            if (TryReadHdriSkyModernAt(reader, afterActive, end, skipScrollBlock: false, comp.assetsFile, checkLocalObject: true, out var modernOv))
                return modernOv;
            if (!isHdrp17 && TryReadHdriSkyModernAt(reader, afterActive, end, skipScrollBlock: true, comp.assetsFile, checkLocalObject: true, out var modernScrollOv))
                return modernScrollOv;
            return null;
        });

        Scene3DHdrpHdriSkyOverride? BuildHdriOverride(Scene3DHdrpSkyBaseOverride skyBase, SerializedFile file, bool hasCube, PPtr<Texture> texPtr)
        {
            Scene3DAssetRef? cubemap = hasCube ? ResolveTextureRef(file, texPtr) : null;
            var ov = new Scene3DHdrpHdriSkyOverride(skyBase, cubemap);
            return ov.HasAnyOverride ? ov : null;
        }

        bool TryReadHdriSky8At(ObjectReader r, long offset, long end, SerializedFile file, bool checkLocalObject, out Scene3DHdrpHdriSkyOverride? ov)
        {
            ov = null;
            if (end - offset < 124) return false;
            r.Position = offset;
            Scene3DHdrpSkyBaseOverride skyBase;
            try { skyBase = ReadBinarySkyBase8(r, end); }
            catch (InvalidDataException) { return false; }
            if (!TryReadSafeAlignedBool(r, end, out bool hasCube) || end - r.Position < 12) return false;
            var texPtr = new PPtr<Texture>(r);
            if (!IsValidPPtr(file, texPtr, checkLocalObject)) return false;
            ov = BuildHdriOverride(skyBase, file, hasCube, texPtr);
            return true;
        }

        bool TryReadHdriSkyModernAt(ObjectReader r, long offset, long end, bool skipScrollBlock, SerializedFile file, bool checkLocalObject, out Scene3DHdrpHdriSkyOverride? ov)
        {
            ov = null;
            int minBytes = 104 + (skipScrollBlock ? 36 : 0);
            if (end - offset < minBytes) return false;
            r.Position = offset;
            Scene3DHdrpSkyBaseOverride skyBase;
            try { skyBase = ReadBinarySkyBase(r, end); }
            catch (InvalidDataException) { return false; }
            if (skipScrollBlock) r.Position += 36; // m_SkyVersion, enableDistortion, procedural, scrollDirection, m_ObsoleteScrollSpeed
            if (!TryReadSafeAlignedBool(r, end, out bool hasCube) || end - r.Position < 12) return false;
            var texPtr = new PPtr<Texture>(r);
            if (!IsValidPPtr(file, texPtr, checkLocalObject)) return false;
            ov = BuildHdriOverride(skyBase, file, hasCube, texPtr);
            return true;
        }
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

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && (HasLayout(comp, PhysicallyBasedSkyHash8) || IsLegacyHdrp7To9VolumeAsset(comp));
        bool isHdrp17 = HasLayout(comp, PhysicallyBasedSkyHash17) || IsHdrp17Point3OrNewer(comp);
        if (!isHdrp8 && !isHdrp10 && !isHdrp17 && !HasLayout(comp, PhysicallyBasedSkyHash14) && !HasLayout(comp, PhysicallyBasedSkyHash13) && !HasLayout(comp, PhysicallyBasedSkyHash12)
            && !IsHdrp12OrNewer(comp))
            return null;
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (isHdrp8 || (isHdrp10 && bodyLen >= 520))
            {
                if (!ReadAlignedBool(reader, end)) return null;
                if (isHdrp10) _ = ReadAlignedBool(reader, end); // m_AdvancedMode
                else SkipBinaryString(reader, end); // displayName
                var skyBase8 = ReadBinarySkyBase8(reader, end);
                var modelType8 = ReadBinaryEnumParam<Scene3DHdrpPhysicallyBasedSkyModel>(reader, end);
                SkipBytes(reader, end, 8 + 8 + 12 + 16); // sphericalMode(8), seaLevel(8), planetaryRadius(MinFloat 12), planetCenterPosition(16)
                float? airR8 = ReadBinaryClampedFloatParam8(reader, end);
                float? airG8 = ReadBinaryClampedFloatParam8(reader, end);
                float? airB8 = ReadBinaryClampedFloatParam8(reader, end);
                Vec3? airTint8 = ReadBinaryColorRgbParam8(reader, end);
                SkipBytes(reader, end, 12); // airMaximumAltitude (MinFloat 12)
                float? aeroDensity8 = ReadBinaryClampedFloatParam8(reader, end);
                Vec3? aeroTint8 = ReadBinaryColorRgbParam8(reader, end);
                SkipBytes(reader, end, 12); // aerosolMaximumAltitude (MinFloat 12)
                float? aeroAniso8 = ReadBinaryClampedFloatParam8(reader, end);
                SkipBytes(reader, end, 16); // numberOfBounces (ClampedInt 16)
                Vec3? groundTint8 = ReadBinaryColorRgbParam8(reader, end);
                SkipBytes(reader, end, 16 + 16); // groundColorTexture, groundEmissionTexture
                float? groundEmissionMul8 = ReadBinaryMinFloatParam8(reader, end);
                SkipBytes(reader, end, 16 + 16); // planetRotation, spaceEmissionTexture
                float? spaceEmissionMul8 = ReadBinaryMinFloatParam8(reader, end);
                SkipBytes(reader, end, 16); // spaceRotation
                float? colorSat8 = ReadBinaryClampedFloatParam8(reader, end);
                SkipBytes(reader, end, 16 + 16); // alphaSaturation, alphaMultiplier (ClampedFloat 16 each)
                Vec3? horizonTint8 = ReadBinaryColorRgbParam8(reader, end);
                Vec3? zenithTint8 = ReadBinaryColorRgbParam8(reader, end);
                float? horizonZenithShift8 = ReadBinaryClampedFloatParam8(reader, end);
                var ov8 = new Scene3DHdrpPhysicallyBasedSkyOverride(
                    Sky: skyBase8,
                    ModelType: modelType8,
                    AirDensityR: airR8,
                    AirDensityG: airG8,
                    AirDensityB: airB8,
                    AirTint: airTint8,
                    AerosolDensity: aeroDensity8,
                    AerosolTint: aeroTint8,
                    AerosolAnisotropy: aeroAniso8,
                    GroundTint: groundTint8,
                    HorizonTint: horizonTint8,
                    ZenithTint: zenithTint8,
                    HorizonZenithShift: horizonZenithShift8,
                    ColorSaturation: colorSat8,
                    SpaceEmissionMultiplier: spaceEmissionMul8,
                    GroundEmissionMultiplier: groundEmissionMul8);
                return ov8.HasAnyOverride ? ov8 : null;
            }

            if (!ReadAlignedBool(reader, end)) return null;
            var skyBase = ReadBinarySkyBase(reader, end);
            Scene3DHdrpPhysicallyBasedSkyModel? modelType;
            if (isHdrp17)
            {
                SkipBytes(reader, end, 4 + 8 + 8 + 16); // m_SkyVersion, m_ObsoleteEarthPreset, planetaryRadius, planetCenterPosition
                modelType = ReadBinaryEnumParam<Scene3DHdrpPhysicallyBasedSkyModel>(reader, end);
                SkipBytes(reader, end, 8 + 8 + 16); // atmosphericScattering, renderingMode, material
            }
            else
            {
                modelType = ReadBinaryEnumParam<Scene3DHdrpPhysicallyBasedSkyModel>(reader, end);
                SkipBytes(reader, end, 8 + 8 + 8 + 16); // sphericalMode, seaLevel, planetaryRadius, planetCenterPosition
            }
            float? airR = ReadBinaryFloatParam(reader, end);
            float? airG = ReadBinaryFloatParam(reader, end);
            float? airB = ReadBinaryFloatParam(reader, end);
            Vec3? airTint = ReadBinaryColorRgbParam(reader, end);
            SkipBytes(reader, end, 8); // airMaximumAltitude
            float? aeroDensity = ReadBinaryFloatParam(reader, end);
            Vec3? aeroTint = ReadBinaryColorRgbParam(reader, end);
            SkipBytes(reader, end, 8); // aerosolMaximumAltitude
            float? aeroAniso = ReadBinaryFloatParam(reader, end);
            if (isHdrp10) SkipBytes(reader, end, 8); // numberOfBounces (present in compact HDRP 10)
            if (isHdrp17) SkipBytes(reader, end, 8 + 8 + 8); // ozoneDensityDimmer, ozoneMinimumAltitude, ozoneLayerWidth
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

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && (HasLayout(comp, GradientSkyHash8) || IsLegacyHdrp7To9VolumeAsset(comp));
        bool hasKnownModern = HasLayout(comp, GradientSkyHash14) || HasLayout(comp, GradientSkyHash13) || HasLayout(comp, GradientSkyHash12);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 160 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpGradientSkyOverride?)null;
            long afterActive = reader.Position;

            if (isHdrp8 || (isHdrp10 && bodyLen >= 220))
            {
                long start = afterActive;
                if (isHdrp10)
                {
                    if (!TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)) return null;
                    start = afterActive + 4;
                }
                else if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn))
                {
                    start = afterDn;
                }
                else if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && end - (afterActive + 4) >= 212)
                {
                    start = afterActive + 4;
                }
                else if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOpt))
                {
                    start = afterOpt;
                }
                return TryReadGradientSky8At(reader, start, end);
            }

            if (hasKnownModern)
                return TryReadGradientSkyModernAt(reader, afterActive, end);

            if (TryReadGradientSkyModernAt(reader, afterActive, end) is { } modOv)
                return modOv;
            if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && end - (afterActive + 4) >= 212)
                return TryReadGradientSky8At(reader, afterActive + 4, end);
            return null;
        });

        static Scene3DHdrpGradientSkyOverride? TryReadGradientSky8At(ObjectReader r, long offset, long end)
        {
            if (end - offset < 212) return null;
            r.Position = offset;
            try
            {
                var skyBase8 = ReadBinarySkyBase8(r, end);
                var top8 = ReadBinaryColorRgbParam8(r, end);
                var middle8 = ReadBinaryColorRgbParam8(r, end);
                var bottom8 = ReadBinaryColorRgbParam8(r, end);
                var diffusion8 = ReadBinaryFloatParam(r, end);
                var ov8 = new Scene3DHdrpGradientSkyOverride(skyBase8, top8, middle8, bottom8, diffusion8);
                return ov8.HasAnyOverride ? ov8 : null;
            }
            catch (InvalidDataException) { return null; }
        }

        static Scene3DHdrpGradientSkyOverride? TryReadGradientSkyModernAt(ObjectReader r, long offset, long end)
        {
            if (end - offset < 156) return null;
            r.Position = offset;
            try
            {
                var skyBase = ReadBinarySkyBase(r, end);
                var top = ReadBinaryColorRgbParam(r, end);
                var middle = ReadBinaryColorRgbParam(r, end);
                var bottom = ReadBinaryColorRgbParam(r, end);
                var diffusion = ReadBinaryFloatParam(r, end);
                var ov = new Scene3DHdrpGradientSkyOverride(skyBase, top, middle, bottom, diffusion);
                return ov.HasAnyOverride ? ov : null;
            }
            catch (InvalidDataException) { return null; }
        }
    }

    private Scene3DHdrpIndirectLightingOverride? ReadIndirectLighting(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpIndirectLightingOverride(
                IndirectDiffuseMultiplier: ReadOptionalFloatOverride(fields, "indirectDiffuseLightingMultiplier")
                    ?? ReadOptionalFloatOverride(fields, "indirectDiffuseIntensity"),
                IndirectDiffuseLayers: ReadOptionalUIntFromIntOverride(fields, "indirectDiffuseLightingLayers"),
                ReflectionLightingMultiplier: ReadOptionalFloatOverride(fields, "reflectionLightingMultiplier")
                    ?? ReadOptionalFloatOverride(fields, "indirectSpecularIntensity"),
                ReflectionLayers: ReadOptionalUIntFromIntOverride(fields, "reflectionLightingLayers"),
                ReflectionProbeIntensityMultiplier: ReadOptionalFloatOverride(fields, "reflectionProbeIntensityMultiplier"));
            return ov.HasAnyOverride ? ov : null;
        }

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isLegacy7To9 = !isHdrp10 && IsLegacyHdrp7To9VolumeAsset(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 28 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpIndirectLightingOverride?)null;
            long afterActive = reader.Position;

            if (isLegacy7To9 || (isHdrp10 && bodyLen >= 60))
            {
                long start = afterActive;
                if (isHdrp10)
                {
                    if (!TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)) return null;
                    start = afterActive + 4;
                }
                else if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn))
                {
                    start = afterDn;
                }
                else if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && (end - (afterActive + 4) == 24 || end - (afterActive + 4) >= 52))
                {
                    start = afterActive + 4;
                }
                else if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOpt))
                {
                    start = afterOpt;
                }
                return TryReadIndirectLegacyAt(reader, start, end);
            }

            if (TryReadIndirectModernAt(reader, afterActive, end) is { } modOv)
                return modOv;
            if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _))
                return TryReadIndirectLegacyAt(reader, afterActive + 4, end);
            return null;
        });

        static Scene3DHdrpIndirectLightingOverride? TryReadIndirectLegacyAt(ObjectReader r, long offset, long end)
        {
            long remaining = end - offset;
            r.Position = offset;
            try
            {
                if (remaining == 24)
                {
                    float? diffMul7 = ReadBinaryMinFloatParam8(r, end);
                    float? specMul7 = ReadBinaryMinFloatParam8(r, end);
                    var ov7 = new Scene3DHdrpIndirectLightingOverride(diffMul7, null, specMul7, null, null);
                    return ov7.HasAnyOverride ? ov7 : null;
                }
                if (remaining >= 52)
                {
                    float? diffMul9 = ReadBinaryMinFloatParam8(r, end);
                    uint? diffLayers9 = ReadBinaryUIntFromIntParam(r, end);
                    float? reflMul9 = ReadBinaryMinFloatParam8(r, end);
                    uint? reflLayers9 = ReadBinaryUIntFromIntParam(r, end);
                    float? probeMul9 = ReadBinaryMinFloatParam8(r, end);
                    var ov9 = new Scene3DHdrpIndirectLightingOverride(diffMul9, diffLayers9, reflMul9, reflLayers9, probeMul9);
                    return ov9.HasAnyOverride ? ov9 : null;
                }
            }
            catch (InvalidDataException) { }
            return null;
        }

        static Scene3DHdrpIndirectLightingOverride? TryReadIndirectModernAt(ObjectReader r, long offset, long end)
        {
            if (end - offset < 40) return null;
            r.Position = offset;
            try
            {
                float? diffMul = ReadBinaryFloatParam(r, end);
                uint? diffLayers = ReadBinaryUIntFromIntParam(r, end);
                float? reflMul = ReadBinaryFloatParam(r, end);
                uint? reflLayers = ReadBinaryUIntFromIntParam(r, end);
                float? probeMul = ReadBinaryFloatParam(r, end);
                var ov = new Scene3DHdrpIndirectLightingOverride(diffMul, diffLayers, reflMul, reflLayers, probeMul);
                return ov.HasAnyOverride ? ov : null;
            }
            catch (InvalidDataException) { return null; }
        }
    }

    private Scene3DHdrpExposureOverride? ReadExposure(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var histPct = ReadOptionalVec2Override(fields, "histogramPercentages");
            var curveMap = ReadAnimationCurveOverride(fields, "curveMap");
            var limitMinCurveMap = ReadAnimationCurveOverride(fields, "limitMinCurveMap");
            var limitMaxCurveMap = ReadAnimationCurveOverride(fields, "limitMaxCurveMap");
            var ov = new Scene3DHdrpExposureOverride(
                Mode: ReadEnumOverride<Scene3DHdrpExposureMode>(fields, "mode"),
                FixedExposure: ReadOptionalFloatOverride(fields, "fixedExposure"),
                Compensation: ReadOptionalFloatOverride(fields, "compensation"),
                LimitMin: ReadOptionalFloatOverride(fields, "limitMin"),
                LimitMax: ReadOptionalFloatOverride(fields, "limitMax"),
                MeteringMode: ReadOptionalIntOverride(fields, "meteringMode"),
                AdaptationMode: ReadOptionalIntOverride(fields, "adaptationMode"),
                AdaptationSpeedDarkToLight: ReadOptionalFloatOverride(fields, "adaptationSpeedDarkToLight"),
                AdaptationSpeedLightToDark: ReadOptionalFloatOverride(fields, "adaptationSpeedLightToDark"),
                HistogramLowPercent: histPct?.X,
                HistogramHighPercent: histPct?.Y,
                TargetMidGray: ReadOptionalIntOverride(fields, "targetMidGray"),
                ProceduralCenter: ReadOptionalVec2Override(fields, "proceduralCenter"),
                ProceduralRadii: ReadOptionalVec2Override(fields, "proceduralRadii"),
                ProceduralSoftness: ReadOptionalFloatOverride(fields, "proceduralSoftness"))
            {
                CurveMap = curveMap,
                LimitMinCurveMap = limitMinCurveMap,
                LimitMaxCurveMap = limitMaxCurveMap,
                WeightTextureMask = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "weightTextureMask"),
                LuminanceSource = ReadOptionalIntOverride(fields, "luminanceSource"),
                HistogramUseCurveRemapping = ReadOptionalBoolOverride(fields, "histogramUseCurveRemapping"),
                CenterAroundExposureTarget = ReadOptionalBoolOverride(fields, "centerAroundExposureTarget")
            };
            return ov.HasAnyOverride ? ov : null;
        }

        bool isHdrp10 = IsHdrp10Asset(comp);
        if (isHdrp10)
        {
            var expFile10 = comp.assetsFile;
            return ReadBinaryBody(comp, (reader, end) =>
            {
                long bodyLen = end - reader.Position;
                if (!ReadAlignedBool(reader, end)) return null;
                bool hasMetadata = bodyLen >= 100;
                if (hasMetadata) _ = ReadAlignedBool(reader, end); // m_AdvancedMode (real Unity 2020.3 = 436B; compact = 60B)
                var mode = ReadBinaryEnumParam<Scene3DHdrpExposureMode>(reader, end);
                int? meteringMode = ReadBinaryIntParam(reader, end);
                int? lumSource10 = ReadBinaryIntParam(reader, end);
                float? fixedExp = ReadBinaryFloatParam(reader, end);
                float? compVal = ReadBinaryFloatParam(reader, end);
                float? limitMin = ReadBinaryFloatParam(reader, end);
                float? limitMax = ReadBinaryFloatParam(reader, end);

                int? adaptationMode = null;
                float? speedD2L = null;
                float? speedL2D = null;
                float? histLow = null;
                float? histHigh = null;
                int? targetMidGray = null;
                Vec2? procCenter = null;
                Vec2? procRadii = null;
                float? procSoftness = null;
                Scene3DAssetRef? weightMask10 = null;
                bool? histUseCurve10 = null;
                bool? centerTarget10 = null;

                Scene3DHdrpExposureCurvePoint[]? curveMap10 = null;
                Scene3DHdrpExposureCurvePoint[]? limitMinCurve10 = null;
                Scene3DHdrpExposureCurvePoint[]? limitMaxCurve10 = null;

                if (reader.Position < end)
                {
                    curveMap10 = ReadBinaryAnimationCurveParam(reader, end);
                    limitMinCurve10 = ReadBinaryAnimationCurveParam(reader, end);
                    limitMaxCurve10 = ReadBinaryAnimationCurveParam(reader, end);

                    if (hasMetadata && end - reader.Position >= 144)
                    {
                        adaptationMode = ReadBinaryIntParam(reader, end);
                        speedD2L = ReadBinaryMinFloatParam8(reader, end);
                        speedL2D = ReadBinaryMinFloatParam8(reader, end);
                        weightMask10 = ReadBinaryTextureRefParam(expFile10, reader, end);
                        bool histOv = ReadAlignedBool(reader, end);
                        float hLow = reader.ReadSingle();
                        float hHigh = reader.ReadSingle();
                        SkipBytes(reader, end, 8); // FloatRangeParameter min, max
                        if (histOv && float.IsFinite(hLow) && float.IsFinite(hHigh))
                        {
                            histLow = hLow;
                            histHigh = hHigh;
                        }
                        histUseCurve10 = ReadBinaryBoolParam(reader, end);
                        targetMidGray = ReadBinaryIntParam(reader, end);
                        centerTarget10 = ReadBinaryBoolParam(reader, end);
                        procCenter = ReadBinaryVec2Param(reader, end);
                        procRadii = ReadBinaryVec2Param(reader, end);
                        SkipBytes(reader, end, 8 + 8); // maskMinIntensity, maskMaxIntensity
                        procSoftness = ReadBinaryMinFloatParam8(reader, end);
                    }
                }

                var ov = new Scene3DHdrpExposureOverride(
                    mode, fixedExp, compVal, limitMin, limitMax,
                    meteringMode, adaptationMode, speedD2L, speedL2D,
                    histLow, histHigh, targetMidGray, procCenter, procRadii, procSoftness)
                {
                    CurveMap = curveMap10,
                    LimitMinCurveMap = limitMinCurve10,
                    LimitMaxCurveMap = limitMaxCurve10,
                    WeightTextureMask = weightMask10,
                    LuminanceSource = lumSource10,
                    HistogramUseCurveRemapping = histUseCurve10,
                    CenterAroundExposureTarget = centerTarget10
                };
                return ov.HasAnyOverride ? ov : null;
            });
        }

        if (HasLayout(comp, ExposureHash8) || IsLegacyHdrp7To9VolumeAsset(comp))
        {
            return ReadBinaryBody(comp, static (reader, end) =>
            {
                if (end - reader.Position < 60 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                    return (Scene3DHdrpExposureOverride?)null;
                long afterActive = reader.Position;
                if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn))
                    reader.Position = afterDn;
                else if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && end - (afterActive + 4) >= 56)
                    reader.Position = afterActive + 4;
                else if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOpt) && end - afterOpt >= 56)
                    reader.Position = afterOpt;
                else
                    reader.Position = afterActive;

                var mode = ReadBinaryEnumParam<Scene3DHdrpExposureMode>(reader, end);
                int? meteringMode = ReadBinaryIntParam(reader, end);
                int? lumSource8 = ReadBinaryIntParam(reader, end);
                float? fixedExp = ReadBinaryFloatParam(reader, end);
                float? compVal = ReadBinaryFloatParam(reader, end);
                float? limitMin = ReadBinaryFloatParam(reader, end);
                float? limitMax = ReadBinaryFloatParam(reader, end);

                int? adaptationMode = null;
                float? speedD2L = null;
                float? speedL2D = null;
                Scene3DHdrpExposureCurvePoint[]? curveMap8 = null;
                if (reader.Position < end)
                {
                    try
                    {
                        curveMap8 = ReadBinaryAnimationCurveParam(reader, end); // curveMap
                        if (end - reader.Position >= 32)
                        {
                            adaptationMode = ReadBinaryIntParam(reader, end);
                            speedD2L = ReadBinaryMinFloatParam8(reader, end);
                            speedL2D = ReadBinaryMinFloatParam8(reader, end);
                        }
                    }
                    catch (InvalidDataException) { }
                }

                var ov = new Scene3DHdrpExposureOverride(
                    mode, fixedExp, compVal, limitMin, limitMax,
                    meteringMode, adaptationMode, speedD2L, speedL2D,
                    null, null, null, null, null, null)
                {
                    CurveMap = curveMap8,
                    LuminanceSource = lumSource8
                };
                return ov.HasAnyOverride ? ov : null;
            });
        }

        var expFile = comp.assetsFile;
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 60 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpExposureOverride?)null;
            var mode = ReadBinaryEnumParam<Scene3DHdrpExposureMode>(reader, end);
            int? meteringMode = ReadBinaryIntParam(reader, end);
            int? lumSource = ReadBinaryIntParam(reader, end);
            float? fixedExp = ReadBinaryFloatParam(reader, end);
            float? compVal = ReadBinaryFloatParam(reader, end);
            float? limitMin = ReadBinaryFloatParam(reader, end);
            float? limitMax = ReadBinaryFloatParam(reader, end);

            int? adaptationMode = null;
            float? speedD2L = null;
            float? speedL2D = null;
            float? histLow = null;
            float? histHigh = null;
            int? targetMidGray = null;
            Vec2? procCenter = null;
            Vec2? procRadii = null;
            float? procSoftness = null;
            Scene3DAssetRef? weightMask = null;
            bool? histUseCurve = null;
            bool? centerTarget = null;

            Scene3DHdrpExposureCurvePoint[]? curveMap = null;
            Scene3DHdrpExposureCurvePoint[]? limitMinCurveMap = null;
            Scene3DHdrpExposureCurvePoint[]? limitMaxCurveMap = null;

            if (reader.Position < end)
            {
                try
                {
                    curveMap = ReadBinaryAnimationCurveParam(reader, end);
                    limitMinCurveMap = ReadBinaryAnimationCurveParam(reader, end);
                    limitMaxCurveMap = ReadBinaryAnimationCurveParam(reader, end);

                    if (end - reader.Position >= 124)
                    {
                        adaptationMode = ReadBinaryIntParam(reader, end);
                        speedD2L = ReadBinaryFloatParam(reader, end);
                        speedL2D = ReadBinaryFloatParam(reader, end);
                        weightMask = ReadBinaryTextureRefParam(expFile, reader, end);
                        var histPct = ReadBinaryVec2Param(reader, end);
                        if (histPct is { } hp)
                        {
                            histLow = hp.X;
                            histHigh = hp.Y;
                        }
                        histUseCurve = ReadBinaryBoolParam(reader, end);
                        targetMidGray = ReadBinaryIntParam(reader, end);
                        centerTarget = ReadBinaryBoolParam(reader, end);
                        procCenter = ReadBinaryVec2Param(reader, end);
                        procRadii = ReadBinaryVec2Param(reader, end);
                        SkipBytes(reader, end, 8 + 8); // maskMinIntensity, maskMaxIntensity
                        procSoftness = ReadBinaryFloatParam(reader, end);
                    }
                }
                catch (InvalidDataException) { }
            }

            var ov = new Scene3DHdrpExposureOverride(
                mode, fixedExp, compVal, limitMin, limitMax,
                meteringMode, adaptationMode, speedD2L, speedL2D,
                histLow, histHigh, targetMidGray, procCenter, procRadii, procSoftness)
            {
                CurveMap = curveMap,
                LimitMinCurveMap = limitMinCurveMap,
                LimitMaxCurveMap = limitMaxCurveMap,
                WeightTextureMask = weightMask,
                LuminanceSource = lumSource,
                HistogramUseCurveRemapping = histUseCurve,
                CenterAroundExposureTarget = centerTarget
            };
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpTonemappingOverride? ReadTonemapping(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var mode = ReadEnumOverride<Scene3DHdrpTonemappingMode>(fields, "mode");
            float? toeStr = ReadOptionalFloatOverride(fields, "toeStrength");
            float? toeLen = ReadOptionalFloatOverride(fields, "toeLength");
            float? shStr = ReadOptionalFloatOverride(fields, "shoulderStrength");
            float? shLen = ReadOptionalFloatOverride(fields, "shoulderLength");
            float? shAng = ReadOptionalFloatOverride(fields, "shoulderAngle");
            float? gamma = ReadOptionalFloatOverride(fields, "gamma");
            var lutTex = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "lutTexture");
            float? lutContrib = ReadOptionalFloatOverride(fields, "lutContribution");
            bool hasCustom = toeStr.HasValue || toeLen.HasValue || shStr.HasValue || shLen.HasValue
                || shAng.HasValue || gamma.HasValue || lutTex.HasValue || lutContrib.HasValue;
            Scene3DTonemappingCustomParams? custom = hasCustom
                ? new Scene3DTonemappingCustomParams(
                    toeStr ?? 0f,
                    toeLen ?? 0.5f,
                    shStr ?? 0f,
                    shLen ?? 0.5f,
                    shAng ?? 0f,
                    gamma ?? 1f,
                    lutTex ?? Scene3DAssetRef.Empty,
                    lutContrib ?? 1f)
                {
                    LutTextureOverride = lutTex
                }
                : null;
            var ov = new Scene3DHdrpTonemappingOverride(mode) { CustomParams = custom };
            return ov.HasAnyOverride ? ov : null;
        }

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && (HasLayout(comp, TonemappingHash8) || IsLegacyHdrp7To9VolumeAsset(comp));
        bool hasKnownModern = HasLayout(comp, TonemappingHash14) || HasLayout(comp, TonemappingHash13) || HasLayout(comp, TonemappingHash12);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 12 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpTonemappingOverride?)null;
            long afterActive = reader.Position;

            if (isHdrp8 && !hasKnownModern)
            {
                if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn)
                    && TryReadTmModeAt(reader, afterDn, end, out var dnOv))
                    return dnOv;
                if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOpt)
                    && TryReadTmModeAt(reader, afterOpt, end, out var optOv))
                    return optOv;
                return TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    && TryReadTmModeAt(reader, afterActive + 4, end, out var advOv)
                    ? advOv : null;
            }

            if (isHdrp10 && (HasLayout(comp, TonemappingHash8) || bodyLen >= 136))
            {
                if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    && TryReadTmModeAt(reader, afterActive + 4, end, out var adv10Ov))
                    return adv10Ov;
            }

            if (hasKnownModern)
                return TryReadTmModeAt(reader, afterActive, end, out var exactOv) ? exactOv : null;

            if (TryReadTmModeAt(reader, afterActive, end, out var directOv))
            {
                if (directOv != null || !TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    || !TryReadTmModeAt(reader, afterActive + 4, end, out var advFallbackOv)
                    || advFallbackOv == null)
                    return directOv;
                return advFallbackOv;
            }
            return TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                && TryReadTmModeAt(reader, afterActive + 4, end, out var finalAdvOv)
                ? finalAdvOv : null;
        });

        static bool TryReadTmModeAt(ObjectReader r, long offset, long end, out Scene3DHdrpTonemappingOverride? ov)
        {
            ov = null;
            if (end - offset < 8) return false;
            r.Position = offset;
            if (!TryReadSafeEnumParam<Scene3DHdrpTonemappingMode>(r, end, out var mode))
                return false;
            if (end - r.Position >= 4)
            {
                int nextFlag = r.ReadInt32();
                if (nextFlag is not (0 or 1))
                    return false;
            }
            var candidate = new Scene3DHdrpTonemappingOverride(mode);
            ov = candidate.HasAnyOverride ? candidate : null;
            return true;
        }
    }

    private static Scene3DHdrpFrameSettings ResolveCameraFrameSettings(
        HdrpFrameSettings defaults,
        IDictionary? cameraFields,
        string cameraName)
    {
        try
        {
            return defaults.ForCamera(cameraFields);
        }
        catch (NotSupportedException ex)
        {
            Logger.Warning($"HDRP camera '{cameraName}' uses unsupported frame settings ({ex.Message}); degrading to camera defaults.");
            return defaults.ForCamera(null);
        }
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

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && (HasLayout(comp, ColorAdjustmentsHash8) || IsLegacyHdrp7To9VolumeAsset(comp));
        bool hasKnownModern = HasLayout(comp, ColorAdjustmentsHash14) || HasLayout(comp, ColorAdjustmentsHash13) || HasLayout(comp, ColorAdjustmentsHash12);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 56 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpColorAdjustmentsOverride?)null;
            long afterActive = reader.Position;

            if (isHdrp8 || (isHdrp10 && bodyLen >= 96))
            {
                long start = afterActive;
                if (isHdrp10)
                {
                    if (!TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)) return null;
                    start = afterActive + 4;
                }
                else if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn))
                {
                    start = afterDn;
                }
                else if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && end - (afterActive + 4) >= 88)
                {
                    start = afterActive + 4;
                }
                else if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOpt))
                {
                    start = afterOpt;
                }
                return TryReadColorAdj8At(reader, start, end);
            }

            if (hasKnownModern)
                return TryReadColorAdjModernAt(reader, afterActive, end);

            if (bodyLen >= 92 && TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                && TryReadColorAdj8At(reader, afterActive + 4, end) is { } advOv)
                return advOv;
            return TryReadColorAdjModernAt(reader, afterActive, end);
        });

        static Scene3DHdrpColorAdjustmentsOverride? TryReadColorAdj8At(ObjectReader r, long offset, long end)
        {
            if (end - offset < 88) return null;
            r.Position = offset;
            try
            {
                float? postExp8 = ReadBinaryFloatParam(r, end);
                float? contrast8 = ReadBinaryClampedFloatParam8(r, end);
                Vec3? filter8 = ReadBinaryColorRgbParam8(r, end);
                float? hue8 = ReadBinaryClampedFloatParam8(r, end);
                float? sat8 = ReadBinaryClampedFloatParam8(r, end);
                var ov8 = new Scene3DHdrpColorAdjustmentsOverride(postExp8, contrast8, filter8, hue8, sat8);
                return ov8.HasAnyOverride ? ov8 : null;
            }
            catch (InvalidDataException) { return null; }
        }

        static Scene3DHdrpColorAdjustmentsOverride? TryReadColorAdjModernAt(ObjectReader r, long offset, long end)
        {
            if (end - offset < 52) return null;
            r.Position = offset;
            try
            {
                float? postExp = ReadBinaryFloatParam(r, end);
                float? contrast = ReadBinaryFloatParam(r, end);
                Vec3? filter = ReadBinaryColorRgbParam(r, end);
                float? hue = ReadBinaryFloatParam(r, end);
                float? sat = ReadBinaryFloatParam(r, end);
                var ov = new Scene3DHdrpColorAdjustmentsOverride(postExp, contrast, filter, hue, sat);
                return ov.HasAnyOverride ? ov : null;
            }
            catch (InvalidDataException) { return null; }
        }
    }

    private Scene3DHdrpShadowSettingsOverride? ReadShadowSettings(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            bool? interBorders = fields.Contains("interCascadeBorders") ? Flag(fields, "interCascadeBorders") : null;
            var ov = new Scene3DHdrpShadowSettingsOverride(
                interBorders,
                ReadOptionalFloatOverride(fields, "maxShadowDistance"),
                ReadOptionalFloatOverride(fields, "directionalTransmissionMultiplier"),
                ReadOptionalIntOverride(fields, "cascadeShadowSplitCount"),
                ReadOptionalFloatOverride(fields, "cascadeShadowSplit0"),
                ReadOptionalFloatOverride(fields, "cascadeShadowSplit1"),
                ReadOptionalFloatOverride(fields, "cascadeShadowSplit2"),
                ReadOptionalFloatOverride(fields, "cascadeShadowBorder0"),
                ReadOptionalFloatOverride(fields, "cascadeShadowBorder1"),
                ReadOptionalFloatOverride(fields, "cascadeShadowBorder2"),
                ReadOptionalFloatOverride(fields, "cascadeShadowBorder3"));
            return ov.HasAnyOverride ? ov : null;
        }

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && (HasLayout(comp, ShadowSettingsHash8) || IsLegacyHdrp7To9VolumeAsset(comp));
        bool isHdrp13 = HasLayout(comp, ShadowSettingsHash13);
        bool hasKnownModern = isHdrp13 || HasLayout(comp, ShadowSettingsHash14) || HasLayout(comp, ShadowSettingsHash12);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 84 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpShadowSettingsOverride?)null;
            long afterActive = reader.Position;

            if (isHdrp8 || (isHdrp10 && bodyLen >= 108))
            {
                long start = afterActive;
                if (isHdrp10)
                {
                    if (!TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)) return null;
                    start = afterActive + 4;
                }
                else if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn))
                {
                    start = afterDn;
                }
                else if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && end - (afterActive + 4) >= 100)
                {
                    start = afterActive + 4;
                }
                else if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOpt))
                {
                    start = afterOpt;
                }
                return TryReadShadowSettings8At(reader, start, end);
            }

            if (hasKnownModern)
                return TryReadShadowSettingsModernAt(reader, afterActive, end, hasInterCascadeBorders: !isHdrp13);

            if (isHdrp10)
                return TryReadShadowSettingsModernAt(reader, afterActive, end, hasInterCascadeBorders: false);

            // Unseen TypeHash across HDRP 12-18+: prefer 88B+ with interCascadeBorders when valid, else 84B+ without it.
            if (TryReadShadowSettingsModernAt(reader, afterActive, end, hasInterCascadeBorders: true) is { } withBorders)
                return withBorders;
            return TryReadShadowSettingsModernAt(reader, afterActive, end, hasInterCascadeBorders: false);
        });

        static Scene3DHdrpShadowSettingsOverride? TryReadShadowSettings8At(ObjectReader r, long offset, long end)
        {
            if (end - offset < 100) return null;
            r.Position = offset;
            try
            {
                float? maxDist8 = ReadBinaryMinFloatParam8(r, end);
                float? transMul8 = ReadBinaryClampedFloatParam8(r, end);
                int? splitCount8 = ReadBinaryClampedIntParam8(r, end);
                float? split08 = ReadBinaryFloatParam(r, end);
                float? split18 = ReadBinaryFloatParam(r, end);
                float? split28 = ReadBinaryFloatParam(r, end);
                float? border08 = ReadBinaryFloatParam(r, end);
                float? border18 = ReadBinaryFloatParam(r, end);
                float? border28 = ReadBinaryFloatParam(r, end);
                float? border38 = ReadBinaryFloatParam(r, end);
                var ov8 = new Scene3DHdrpShadowSettingsOverride(
                    null, maxDist8, transMul8, splitCount8, split08, split18, split28,
                    border08, border18, border28, border38);
                return ov8.HasAnyOverride ? ov8 : null;
            }
            catch (InvalidDataException) { return null; }
        }

        static Scene3DHdrpShadowSettingsOverride? TryReadShadowSettingsModernAt(ObjectReader r, long offset, long end, bool hasInterCascadeBorders)
        {
            int required = hasInterCascadeBorders ? 84 : 80;
            if (end - offset < required) return null;
            r.Position = offset;
            try
            {
                bool? interBorders = hasInterCascadeBorders ? ReadAlignedBool(r, end) : null;
                float? maxDist = ReadBinaryFloatParam(r, end);
                float? transMul = ReadBinaryFloatParam(r, end);
                int? splitCount = ReadBinaryIntParam(r, end);
                float? split0 = ReadBinaryFloatParam(r, end);
                float? split1 = ReadBinaryFloatParam(r, end);
                float? split2 = ReadBinaryFloatParam(r, end);
                float? border0 = ReadBinaryFloatParam(r, end);
                float? border1 = ReadBinaryFloatParam(r, end);
                float? border2 = ReadBinaryFloatParam(r, end);
                float? border3 = ReadBinaryFloatParam(r, end);
                var ov = new Scene3DHdrpShadowSettingsOverride(
                    interBorders, maxDist, transMul, splitCount, split0, split1, split2,
                    border0, border1, border2, border3);
                return ov.HasAnyOverride ? ov : null;
            }
            catch (InvalidDataException) { return null; }
        }
    }

    private static float? ReadFogDistance(IDictionary fields, string name)
    {
        if (fields[name] is not IDictionary parameter || !Flag(parameter, "m_OverrideState"))
            return null;
        if (parameter["m_Value"] is float distance && float.IsFinite(distance) && distance > 0f)
            return distance;
        throw new InvalidDataException($"Invalid fog distance '{name}'.");
    }

    private static float? ReadBinaryFogDistance(ObjectReader reader, long end, bool hasMinimum = false)
    {
        RequireBytes(reader, end, hasMinimum ? 12 : 8);
        bool overridden = ReadAlignedBool(reader, end);
        float distance = reader.ReadSingle();
        if (hasMinimum) _ = reader.ReadSingle();
        if (!overridden) return null;
        if (float.IsFinite(distance) && distance > 0f) return distance;
        throw new InvalidDataException("Invalid fog distance in volume component.");
    }

    private Scene3DHdrpFogOverride? ReadFog(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpFogOverride(
                Enabled: ReadOptionalBoolOverride(fields, "enabled"),
                ColorMode: ReadOptionalIntOverride(fields, "colorMode"),
                ColorLinear: ReadColorRgbHdrOverride(fields, "color"),
                TintLinear: ReadColorRgbHdrOverride(fields, "tint"),
                MaxFogDistance: ReadOptionalFloatOverride(fields, "maxFogDistance"),
                MipFogMaxMip: ReadOptionalFloatOverride(fields, "mipFogMaxMip"),
                MipFogNear: ReadOptionalFloatOverride(fields, "mipFogNear"),
                MipFogFar: ReadOptionalFloatOverride(fields, "mipFogFar"),
                BaseHeight: ReadOptionalFloatOverride(fields, "baseHeight"),
                MaximumHeight: ReadOptionalFloatOverride(fields, "maximumHeight"),
                MeanFreePath: ReadFogDistance(fields, "meanFreePath"),
                EnableVolumetricFog: ReadOptionalBoolOverride(fields, "enableVolumetricFog"))
            {
                AlbedoLinear = ReadColorRgbSrgbToLinearOverride(fields, "albedo"),
                Anisotropy = ReadOptionalFloatOverride(fields, "anisotropy"),
                DepthExtent = ReadFogDistance(fields, "depthExtent"),
                SliceDistributionUniformity = ReadOptionalFloatOverride(fields, "sliceDistributionUniformity"),
                GlobalLightProbeDimmer = ReadOptionalFloatOverride(fields, "globalLightProbeDimmer"),
                FogControlMode = ReadOptionalIntOverride(fields, fields.Contains("m_FogControlMode") ? "m_FogControlMode" : "fogControlMode"),
                ScreenResolutionPercentage = ReadOptionalFloatOverride(fields, "screenResolutionPercentage"),
                VolumeSliceCount = ReadOptionalIntOverride(fields, "volumeSliceCount"),
                VolumetricFogBudget = ReadOptionalFloatOverride(fields, fields.Contains("m_VolumetricFogBudget") ? "m_VolumetricFogBudget" : "volumetricFogBudget"),
                ResolutionDepthRatio = ReadOptionalFloatOverride(fields, fields.Contains("m_ResolutionDepthRatio") ? "m_ResolutionDepthRatio" : "resolutionDepthRatio"),
                DirectionalLightsOnly = ReadOptionalBoolOverride(fields, "directionalLightsOnly")
            };
            return ov.HasAnyOverride ? ov : null;
        }

        if (IsHdrp10Asset(comp))
        {
            return ReadBinaryBody(comp, static (reader, end) =>
            {
                long bodyLen = end - reader.Position;
                if (!ReadAlignedBool(reader, end)) return null;
                if (bodyLen >= 188)
                {
                    _ = ReadAlignedBool(reader, end); // m_AdvancedMode (real Unity 2020.3 = 372B)
                    RequireBytes(reader, end, 180);
                    SkipBytes(reader, end, 8); // quality
                    bool? enabled10 = ReadBinaryBoolParam(reader, end);
                    int? colorMode10 = ReadBinaryIntParam(reader, end);
                    Vec3? colorLinear10 = ReadBinaryColorRgbParam8(reader, end);
                    Vec3? tintLinear10 = ReadBinaryColorRgbParam8(reader, end);
                    float? maxFogDist10 = ReadBinaryMinFloatParam8(reader, end);
                    float? mipMax10 = ReadBinaryClampedFloatParam8(reader, end);
                    float? mipNear10 = ReadBinaryMinFloatParam8(reader, end);
                    float? mipFar10 = ReadBinaryMinFloatParam8(reader, end);
                    float? baseH10 = ReadBinaryFloatParam(reader, end);
                    float? maxH10 = ReadBinaryFloatParam(reader, end);
                    float? mfp10 = ReadBinaryFogDistance(reader, end, hasMinimum: true);
                    bool? volFog10 = ReadBinaryBoolParam(reader, end);
                    Vec3? albedo10 = null;
                    float? probeDim10 = null, depthExt10 = null, sliceUnif10 = null, aniso10 = null;
                    if (end - reader.Position >= 92)
                    {
                        long volPos = reader.Position;
                        try
                        {
                            var candAlbedo = ReadBinaryColorRgbSrgbToLinearParam8(reader, end);
                            var candProbeDim = ReadBinaryClampedFloatParam8(reader, end);
                            var candDepthExt = ReadBinaryMinFloatParam8(reader, end);
                            var candSliceUnif = ReadBinaryClampedFloatParam8(reader, end);
                            var candAniso = ReadBinaryClampedFloatParam8(reader, end);
                            bool ok = (!candAlbedo.HasValue || (candAlbedo.Value.X >= 0f && candAlbedo.Value.Y >= 0f && candAlbedo.Value.Z >= 0f))
                                && (!candProbeDim.HasValue || (candProbeDim.Value >= 0f && float.IsFinite(candProbeDim.Value)))
                                && (!candDepthExt.HasValue || (candDepthExt.Value > 0f && float.IsFinite(candDepthExt.Value)))
                                && (!candSliceUnif.HasValue || (candSliceUnif.Value is >= 0f and <= 1f))
                                && (!candAniso.HasValue || (candAniso.Value is >= -1f and <= 1f));
                            if (ok)
                            {
                                albedo10 = candAlbedo;
                                probeDim10 = candProbeDim;
                                depthExt10 = candDepthExt;
                                sliceUnif10 = candSliceUnif;
                                aniso10 = candAniso;
                            }
                            else
                            {
                                reader.Position = volPos;
                            }
                        }
                        catch (InvalidDataException)
                        {
                            reader.Position = volPos;
                        }
                    }
                    var ov10 = new Scene3DHdrpFogOverride(
                        enabled10, colorMode10, colorLinear10, tintLinear10,
                        maxFogDist10, mipMax10, mipNear10, mipFar10,
                        baseH10, maxH10, mfp10, volFog10)
                    {
                        AlbedoLinear = albedo10,
                        GlobalLightProbeDimmer = probeDim10,
                        DepthExtent = depthExt10,
                        SliceDistributionUniformity = sliceUnif10,
                        Anisotropy = aniso10
                    };
                    return ov10.HasAnyOverride ? ov10 : null;
                }
                RequireBytes(reader, end, 128);
                SkipBytes(reader, end, 8); // quality
                bool? enabled = ReadBinaryBoolParam(reader, end);
                int? colorMode = ReadBinaryIntParam(reader, end);
                Vec3? colorLinear = ReadBinaryColorRgbParam(reader, end);
                Vec3? tintLinear = ReadBinaryColorRgbParam(reader, end);
                float? maxFogDist = ReadBinaryFloatParam(reader, end);
                float? mipMax = ReadBinaryFloatParam(reader, end);
                float? mipNear = ReadBinaryFloatParam(reader, end);
                float? mipFar = ReadBinaryFloatParam(reader, end);
                float? baseH = ReadBinaryFloatParam(reader, end);
                float? maxH = ReadBinaryFloatParam(reader, end);
                float? mfp = ReadBinaryFogDistance(reader, end);
                bool? volFog = ReadBinaryBoolParam(reader, end);
                Vec3? albedoC = null;
                float? probeDimC = null, depthExtC = null, sliceUnifC = null, anisoC = null;
                if (end - reader.Position >= 52 && TryReadValidatedVolumetricFogTail(reader, end, out var tailC))
                {
                    (albedoC, probeDimC, depthExtC, sliceUnifC, anisoC) = tailC;
                }
                var ov = new Scene3DHdrpFogOverride(
                    enabled, colorMode, colorLinear, tintLinear,
                    maxFogDist, mipMax, mipNear, mipFar,
                    baseH, maxH, mfp, volFog)
                {
                    AlbedoLinear = albedoC,
                    GlobalLightProbeDimmer = probeDimC,
                    DepthExtent = depthExtC,
                    SliceDistributionUniformity = sliceUnifC,
                    Anisotropy = anisoC
                };
                return ov.HasAnyOverride ? ov : null;
            });
        }

        if (HasLayout(comp, FogHash8) || IsLegacyHdrp7To9VolumeAsset(comp))
        {
            return ReadBinaryBody(comp, static (reader, end) =>
            {
                if (!ReadAlignedBool(reader, end)) return null;
                SkipBinaryString(reader, end); // displayName
                RequireBytes(reader, end, 200);
                bool? enabled = ReadBinaryBoolParam(reader, end);
                int? colorMode = ReadBinaryIntParam(reader, end);
                Vec3? colorLinear = ReadBinaryColorRgbParam8(reader, end);
                Vec3? tintLinear = ReadBinaryColorRgbParam8(reader, end);
                float? maxFogDist = ReadBinaryMinFloatParam8(reader, end);
                float? mipMax = ReadBinaryClampedFloatParam8(reader, end);
                float? mipNear = ReadBinaryMinFloatParam8(reader, end);
                float? mipFar = ReadBinaryMinFloatParam8(reader, end);
                float? baseH = ReadBinaryFloatParam(reader, end);
                float? maxH = ReadBinaryFloatParam(reader, end);
                Vec3? albedo8 = ReadBinaryColorRgbSrgbToLinearParam8(reader, end);
                float? mfp = ReadBinaryFogDistance(reader, end, hasMinimum: true);
                bool? volFog = ReadBinaryBoolParam(reader, end);
                var ov = new Scene3DHdrpFogOverride(
                    enabled, colorMode, colorLinear, tintLinear,
                    maxFogDist, mipMax, mipNear, mipFar,
                    baseH, maxH, mfp, volFog)
                {
                    AlbedoLinear = albedo8
                };
                return ov.HasAnyOverride ? ov : null;
            });
        }

        bool hasScattering = HasLayout(comp, FogHash17) || HasLayout(comp, FogHash17Point5)
            || comp.assetsFile.version is [>= 6000, ..];
        return ReadBinaryBody(comp, (reader, end) =>
        {
            if (end - reader.Position < 132 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpFogOverride?)null;
            SkipBytes(reader, end, 8); // quality
            bool? enabled = ReadBinaryBoolParam(reader, end);
            int? colorMode = ReadBinaryIntParam(reader, end);
            Vec3? colorLinear = ReadBinaryColorRgbParam(reader, end);
            Vec3? tintLinear = ReadBinaryColorRgbParam(reader, end);
            float? maxFogDist = ReadBinaryFloatParam(reader, end);
            float? mipMax = ReadBinaryFloatParam(reader, end);
            float? mipNear = ReadBinaryFloatParam(reader, end);
            float? mipFar = ReadBinaryFloatParam(reader, end);
            float? baseH = ReadBinaryFloatParam(reader, end);
            float? maxH = ReadBinaryFloatParam(reader, end);
            float? mfp = ReadBinaryFogDistance(reader, end);
            bool? volFog = ReadBinaryBoolParam(reader, end);
            Vec3? albedo = null;
            float? probeDim = null, depthExt = null, sliceUnif = null, aniso = null;
            int? controlMode = null, slices = null;
            float? screenPercent = null, budget = null, ratio = null;
            bool? directionalOnly = null;
            if (end - reader.Position >= (hasScattering ? 116 : 108))
            {
                albedo = ReadBinaryColorRgbSrgbToLinearParam(reader, end);
                probeDim = ReadBinaryFloatParam(reader, end);
                depthExt = ReadBinaryFogDistance(reader, end);
                _ = ReadBinaryIntParam(reader, end); // denoisingMode
                aniso = ReadBinaryFloatParam(reader, end);
                sliceUnif = ReadBinaryFloatParam(reader, end);
                if (hasScattering) _ = ReadBinaryFloatParam(reader, end);
                controlMode = ReadBinaryIntParam(reader, end);
                screenPercent = ReadBinaryFloatParam(reader, end);
                slices = ReadBinaryIntParam(reader, end);
                budget = ReadBinaryFloatParam(reader, end);
                ratio = ReadBinaryFloatParam(reader, end);
                directionalOnly = ReadBinaryBoolParam(reader, end);
            }
            else if (end - reader.Position == 52 && TryReadValidatedVolumetricFogTail(reader, end, out var tail))
            {
                (albedo, probeDim, depthExt, sliceUnif, aniso) = tail;
            }
            var ov = new Scene3DHdrpFogOverride(
                enabled, colorMode, colorLinear, tintLinear,
                maxFogDist, mipMax, mipNear, mipFar,
                baseH, maxH, mfp, volFog)
            {
                AlbedoLinear = albedo,
                GlobalLightProbeDimmer = probeDim,
                DepthExtent = depthExt,
                SliceDistributionUniformity = sliceUnif,
                Anisotropy = aniso,
                FogControlMode = controlMode,
                ScreenResolutionPercentage = screenPercent,
                VolumeSliceCount = slices,
                VolumetricFogBudget = budget,
                ResolutionDepthRatio = ratio,
                DirectionalLightsOnly = directionalOnly
            };
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpBloomOverride? ReadBloom(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpBloomOverride(
                Threshold: ReadOptionalFloatOverride(fields, "threshold"),
                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                Scatter: ReadOptionalFloatOverride(fields, "scatter"),
                TintLinear: ReadColorRgbSrgbToLinearOverride(fields, "tint"),
                DirtIntensity: ReadOptionalFloatOverride(fields, "dirtIntensity"))
            {
                DirtTexture = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "dirtTexture"),
                HighQualityFiltering = ReadOptionalBoolOverride(fields, "highQualityFiltering"),
                SoftKnee = ReadOptionalFloatOverride(fields, "softKnee"),
                Diffusion = ReadOptionalFloatOverride(fields, "diffusion"),
                AnamorphicRatio = ReadOptionalFloatOverride(fields, "anamorphicRatio")
            };
            return ov.HasAnyOverride ? ov : null;
        }

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && (HasLayout(comp, BloomHash8) || IsLegacyHdrp7To9VolumeAsset(comp));
        var bloomFile = comp.assetsFile;
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 80 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpBloomOverride?)null;
            long afterActive = reader.Position;
            if (isHdrp8 || (isHdrp10 && bodyLen >= 120))
            {
                long start = afterActive;
                if (isHdrp10)
                {
                    if (!TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)) return null;
                    start = afterActive + 4;
                }
                else if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn))
                {
                    start = afterDn;
                }
                else if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && end - (afterActive + 4) >= 112)
                {
                    start = afterActive + 4;
                }
                else if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOpt))
                {
                    start = afterOpt;
                }
                if (end - start < 112) return null;
                reader.Position = start;
                SkipBytes(reader, end, 8); // quality
                float? threshold8 = ReadBinaryMinFloatParam8(reader, end);
                float? intensity8 = ReadBinaryClampedFloatParam8(reader, end);
                float? scatter8 = ReadBinaryClampedFloatParam8(reader, end);
                Vec3? tintLinear8 = ReadBinaryColorRgbSrgbToLinearParam8(reader, end);
                var dirtTex8 = ReadBinaryTextureRefParam(bloomFile, reader, end);
                float? dirtIntensity8 = ReadBinaryMinFloatParam8(reader, end);
                var ov8 = new Scene3DHdrpBloomOverride(threshold8, intensity8, scatter8, tintLinear8, dirtIntensity8)
                {
                    DirtTexture = dirtTex8
                };
                return ov8.HasAnyOverride ? ov8 : null;
            }
            reader.Position = afterActive;
            SkipBytes(reader, end, 8); // quality
            float? threshold = ReadBinaryFloatParam(reader, end);
            float? intensity = ReadBinaryFloatParam(reader, end);
            float? scatter = ReadBinaryFloatParam(reader, end);
            Vec3? tintLinear = ReadBinaryColorRgbSrgbToLinearParam(reader, end);
            var dirtTex = ReadBinaryTextureRefParam(bloomFile, reader, end);
            float? dirtIntensity = ReadBinaryFloatParam(reader, end);
            var ov = new Scene3DHdrpBloomOverride(threshold, intensity, scatter, tintLinear, dirtIntensity)
            {
                DirtTexture = dirtTex
            };
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpVignetteOverride? ReadVignette(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpVignetteOverride(
                Mode: ReadOptionalIntOverride(fields, "mode"),
                ColorLinear: ReadColorRgbSrgbToLinearOverride(fields, "color"),
                Center: ReadOptionalVec2Override(fields, "center"),
                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                Smoothness: ReadOptionalFloatOverride(fields, "smoothness"),
                Roundness: ReadOptionalFloatOverride(fields, "roundness"),
                Rounded: ReadOptionalBoolOverride(fields, "rounded"),
                Opacity: ReadOptionalFloatOverride(fields, "opacity"))
            {
                MaskTexture = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "mask")
            };
            return ov.HasAnyOverride ? ov : null;
        }

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && (HasLayout(comp, VignetteHash8) || IsLegacyHdrp7To9VolumeAsset(comp));
        var vigFile = comp.assetsFile;
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 100 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpVignetteOverride?)null;
            long afterActive = reader.Position;
            if (isHdrp8 || (isHdrp10 && bodyLen >= 148))
            {
                long start = afterActive;
                if (isHdrp10)
                {
                    if (!TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)) return null;
                    start = afterActive + 4;
                }
                else if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn))
                {
                    start = afterDn;
                }
                else if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && end - (afterActive + 4) >= 140)
                {
                    start = afterActive + 4;
                }
                else if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOpt))
                {
                    start = afterOpt;
                }
                if (end - start < 140) return null;
                reader.Position = start;
                int? mode8 = ReadBinaryIntParam(reader, end);
                Vec3? colorLinear8 = ReadBinaryColorRgbSrgbToLinearParam8(reader, end);
                Vec2? center8 = ReadBinaryVec2Param(reader, end);
                float? intensity8 = ReadBinaryClampedFloatParam8(reader, end);
                float? smoothness8 = ReadBinaryClampedFloatParam8(reader, end);
                float? roundness8 = ReadBinaryClampedFloatParam8(reader, end);
                bool? rounded8 = ReadBinaryBoolParam(reader, end);
                var mask8 = ReadBinaryTextureRefParam(vigFile, reader, end);
                float? opacity8 = ReadBinaryClampedFloatParam8(reader, end);
                var ov8 = new Scene3DHdrpVignetteOverride(mode8, colorLinear8, center8, intensity8, smoothness8, roundness8, rounded8, opacity8)
                {
                    MaskTexture = mask8
                };
                return ov8.HasAnyOverride ? ov8 : null;
            }
            reader.Position = afterActive;
            int? mode = ReadBinaryIntParam(reader, end);
            Vec3? colorLinear = ReadBinaryColorRgbSrgbToLinearParam(reader, end);
            Vec2? center = ReadBinaryVec2Param(reader, end);
            float? intensity = ReadBinaryFloatParam(reader, end);
            float? smoothness = ReadBinaryFloatParam(reader, end);
            float? roundness = ReadBinaryFloatParam(reader, end);
            bool? rounded = ReadBinaryBoolParam(reader, end);
            var mask = ReadBinaryTextureRefParam(vigFile, reader, end);
            float? opacity = ReadBinaryFloatParam(reader, end);
            var ov = new Scene3DHdrpVignetteOverride(mode, colorLinear, center, intensity, smoothness, roundness, rounded, opacity)
            {
                MaskTexture = mask
            };
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpAoOverride? ReadAmbientOcclusion(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpAoOverride(
                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                DirectLightingStrength: ReadOptionalFloatOverride(fields, "directLightingStrength"),
                Radius: ReadOptionalFloatOverride(fields, "radius"),
                SpecularOcclusion: ReadOptionalFloatOverride(fields, "specularOcclusion"),
                StepCount: ReadOptionalIntOverride(fields, "m_StepCount"),
                MaximumRadiusInPixels: ReadOptionalIntOverride(fields, "m_MaximumRadiusInPixels"));
            return ov.HasAnyOverride ? ov : null;
        }

        if (IsHdrp10Asset(comp))
        {
            return ReadBinaryBody(comp, static (reader, end) =>
            {
                long bodyLen = end - reader.Position;
                if (!ReadAlignedBool(reader, end)) return null;
                if (bodyLen >= 176)
                {
                    _ = ReadAlignedBool(reader, end); // m_AdvancedMode (real Unity 2020.3 = 252B)
                    RequireBytes(reader, end, 168);
                    SkipBytes(reader, end, 8 + 8); // quality, rayTracing
                    float? intensity10 = ReadBinaryClampedFloatParam8(reader, end);
                    float? directStrength10 = ReadBinaryClampedFloatParam8(reader, end);
                    float? radius10 = ReadBinaryClampedFloatParam8(reader, end);
                    SkipBytes(reader, end, 16 + 8 + 16 + 16 + 8); // spatialBilateral..layerMask
                    int? stepCount10 = ReadBinaryClampedIntParam8(reader, end);
                    SkipBytes(reader, end, 8); // m_FullResolution
                    int? maxRadiusPx10 = ReadBinaryClampedIntParam8(reader, end);
                    var ov10 = new Scene3DHdrpAoOverride(intensity10, directStrength10, radius10, null, stepCount10, maxRadiusPx10);
                    return ov10.HasAnyOverride ? ov10 : null;
                }
                RequireBytes(reader, end, 104);
                SkipBytes(reader, end, 8 + 8); // quality, rayTracing
                float? intensity = ReadBinaryFloatParam(reader, end);
                float? directStrength = ReadBinaryFloatParam(reader, end);
                float? radius = ReadBinaryFloatParam(reader, end);
                SkipBytes(reader, end, 5 * 8); // spatialBilateral..layerMask
                int? stepCount = ReadBinaryIntParam(reader, end);
                SkipBytes(reader, end, 8); // m_FullResolution
                int? maxRadiusPx = ReadBinaryIntParam(reader, end);
                var ov = new Scene3DHdrpAoOverride(intensity, directStrength, radius, null, stepCount, maxRadiusPx);
                return ov.HasAnyOverride ? ov : null;
            });
        }

        if (HasLayout(comp, AoHash8) || IsLegacyHdrp7To9VolumeAsset(comp))
        {
            return ReadBinaryBody(comp, static (reader, end) =>
            {
                if (!ReadAlignedBool(reader, end)) return null;
                SkipBinaryString(reader, end); // displayName
                RequireBytes(reader, end, 64);
                SkipBytes(reader, end, 8 + 8); // quality, rayTracing
                float? intensity = ReadBinaryClampedFloatParam8(reader, end);
                float? directStrength = ReadBinaryClampedFloatParam8(reader, end);
                float? radius = ReadBinaryClampedFloatParam8(reader, end);
                int? stepCount = null;
                int? maxRadiusPx = null;
                if (end - reader.Position >= 144)
                {
                    SkipBytes(reader, end, 104); // temporalAccumulation..raytracing fields before m_StepCount
                    stepCount = ReadBinaryClampedIntParam8(reader, end);
                    SkipBytes(reader, end, 8); // m_FullResolution
                    maxRadiusPx = ReadBinaryClampedIntParam8(reader, end);
                }
                var ov = new Scene3DHdrpAoOverride(intensity, directStrength, radius, null, stepCount, maxRadiusPx);
                return ov.HasAnyOverride ? ov : null;
            });
        }

        return ReadBinaryBody(comp, static (reader, end) =>
        {
            if (end - reader.Position < 132 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpAoOverride?)null;
            SkipBytes(reader, end, 8 + 8); // quality, rayTracing
            float? intensity = ReadBinaryFloatParam(reader, end);
            float? directStrength = ReadBinaryFloatParam(reader, end);
            float? radius = ReadBinaryFloatParam(reader, end);
            SkipBytes(reader, end, 5 * 8); // spatialBilateralAggressiveness, temporalAccumulation, ghostingReduction, blurSharpness, layerMask
            float? specOcc = ReadBinaryFloatParam(reader, end);
            SkipBytes(reader, end, 2 * 8); // occluderMotionRejection, receiverMotionRejection
            int? stepCount = ReadBinaryIntParam(reader, end);
            SkipBytes(reader, end, 8); // m_FullResolution
            int? maxRadiusPx = ReadBinaryIntParam(reader, end);
            var ov = new Scene3DHdrpAoOverride(intensity, directStrength, radius, specOcc, stepCount, maxRadiusPx);
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpContactShadowsOverride? ReadContactShadows(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpContactShadowsOverride(
                Enable: ReadOptionalBoolOverride(fields, "enable"),
                Length: ReadOptionalFloatOverride(fields, "length"),
                Opacity: ReadOptionalFloatOverride(fields, "opacity"),
                DistanceScaleFactor: ReadOptionalFloatOverride(fields, "distanceScaleFactor"),
                MaxDistance: ReadOptionalFloatOverride(fields, "maxDistance"),
                MinDistance: ReadOptionalFloatOverride(fields, "minDistance"),
                FadeDistance: ReadOptionalFloatOverride(fields, "fadeDistance"),
                FadeInDistance: ReadOptionalFloatOverride(fields, "fadeInDistance"),
                RayBias: ReadOptionalFloatOverride(fields, "rayBias"),
                ThicknessScale: ReadOptionalFloatOverride(fields, "thicknessScale"),
                SampleCount: ReadOptionalIntOverride(fields, "m_SampleCount"));
            return ov.HasAnyOverride ? ov : null;
        }

        if (IsHdrp10Asset(comp))
        {
            return ReadBinaryBody(comp, static (reader, end) =>
            {
                long bodyLen = end - reader.Position;
                if (!ReadAlignedBool(reader, end)) return null;
                if (bodyLen >= 168)
                {
                    _ = ReadAlignedBool(reader, end); // m_AdvancedMode (real Unity 2020.3 = 168B)
                    RequireBytes(reader, end, 160);
                    SkipBytes(reader, end, 8); // quality
                    bool? enable10 = ReadBinaryBoolParam(reader, end);
                    float? length10 = ReadBinaryClampedFloatParam8(reader, end);
                    float? opacity10 = ReadBinaryClampedFloatParam8(reader, end);
                    float? distScale10 = ReadBinaryClampedFloatParam8(reader, end);
                    float? maxDist10 = ReadBinaryMinFloatParam8(reader, end);
                    float? minDist10 = ReadBinaryMinFloatParam8(reader, end);
                    float? fadeDist10 = ReadBinaryMinFloatParam8(reader, end);
                    float? fadeInDist10 = ReadBinaryMinFloatParam8(reader, end);
                    float? rayBias10 = ReadBinaryClampedFloatParam8(reader, end);
                    float? thickness10 = ReadBinaryClampedFloatParam8(reader, end);
                    int? sampleCount10 = ReadBinaryClampedIntParam8(reader, end);
                    var ov10 = new Scene3DHdrpContactShadowsOverride(
                        enable10, length10, opacity10, distScale10, maxDist10, minDist10,
                        fadeDist10, fadeInDist10, rayBias10, thickness10, sampleCount10);
                    return ov10.HasAnyOverride ? ov10 : null;
                }
                RequireBytes(reader, end, 96);
                SkipBytes(reader, end, 8); // quality
                bool? enable = ReadBinaryBoolParam(reader, end);
                float? length = ReadBinaryFloatParam(reader, end);
                float? opacity = ReadBinaryFloatParam(reader, end);
                float? distScale = ReadBinaryFloatParam(reader, end);
                float? maxDist = ReadBinaryFloatParam(reader, end);
                float? minDist = ReadBinaryFloatParam(reader, end);
                float? fadeDist = ReadBinaryFloatParam(reader, end);
                float? fadeInDist = ReadBinaryFloatParam(reader, end);
                float? rayBias = ReadBinaryFloatParam(reader, end);
                float? thickness = ReadBinaryFloatParam(reader, end);
                int? sampleCount = ReadBinaryIntParam(reader, end);
                var ov = new Scene3DHdrpContactShadowsOverride(
                    enable, length, opacity, distScale, maxDist, minDist, fadeDist, fadeInDist, rayBias, thickness, sampleCount);
                return ov.HasAnyOverride ? ov : null;
            });
        }

        if (HasLayout(comp, ContactShadowsHash8) || IsLegacyHdrp7To9VolumeAsset(comp))
        {
            return ReadBinaryBody(comp, static (reader, end) =>
            {
                if (!ReadAlignedBool(reader, end)) return null;
                SkipBinaryString(reader, end); // displayName
                RequireBytes(reader, end, 128);
                SkipBytes(reader, end, 8); // quality
                bool? enable = ReadBinaryBoolParam(reader, end);
                float? length = ReadBinaryClampedFloatParam8(reader, end);
                float? opacity = ReadBinaryClampedFloatParam8(reader, end);
                float? distScale = ReadBinaryClampedFloatParam8(reader, end);
                float? maxDist = ReadBinaryMinFloatParam8(reader, end);
                float? minDist = ReadBinaryMinFloatParam8(reader, end);
                float? fadeDist = ReadBinaryMinFloatParam8(reader, end);
                float? fadeInDist = ReadBinaryMinFloatParam8(reader, end);
                int? sampleCount = ReadBinaryClampedIntParam8(reader, end);
                var ov = new Scene3DHdrpContactShadowsOverride(
                    enable, length, opacity, distScale, maxDist, minDist,
                    fadeDist, fadeInDist, null, null, sampleCount);
                return ov.HasAnyOverride ? ov : null;
            });
        }

        bool known17Point5 = HasLayout(comp, ContactShadowsHash17Point5);
        bool known13Or14 = HasLayout(comp, ContactShadowsHash14) || HasLayout(comp, ContactShadowsHash13);
        bool prefer17Point5 = known17Point5 || (IsHdrp17Point5OrNewer(comp) && !known13Or14);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 100 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpContactShadowsOverride?)null;
            long afterActive = reader.Position;

            if (known17Point5)
                return TryReadContactShadowsModernAt(reader, afterActive, end, has17Point5Fields: true);
            if (known13Or14)
                return TryReadContactShadowsModernAt(reader, afterActive, end, has17Point5Fields: false);

            // Unseen hash on HDRP 12-18+ (incl. 6000.5/6000.7/7000.0): probe both layouts structurally rather than forcing 17.5.
            if (prefer17Point5)
            {
                if (TryReadContactShadowsModernAt(reader, afterActive, end, has17Point5Fields: true) is { } v175)
                    return v175;
                return TryReadContactShadowsModernAt(reader, afterActive, end, has17Point5Fields: false);
            }
            if (TryReadContactShadowsModernAt(reader, afterActive, end, has17Point5Fields: false) is { } vStd)
                return vStd;
            return TryReadContactShadowsModernAt(reader, afterActive, end, has17Point5Fields: true);
        });

        static Scene3DHdrpContactShadowsOverride? TryReadContactShadowsModernAt(ObjectReader r, long offset, long end, bool has17Point5Fields)
        {
            int required = has17Point5Fields ? 112 : 96;
            if (end - offset < required) return null;
            r.Position = offset;
            if (!TryReadSafeAlignedBool(r, end, out _)) return null; // quality override
            _ = r.ReadInt32(); // quality value
            if (!TryReadSafeBoolParam(r, end, out bool? enable)) return null;
            if (has17Point5Fields)
            {
                if (!TryReadSafeBoolParam(r, end, out _) || !TryReadSafeBoolParam(r, end, out _))
                    return null;
            }
            if (!TryReadSafeFloatParam(r, end, out float? length)
                || !TryReadSafeFloatParam(r, end, out float? opacity)
                || !TryReadSafeFloatParam(r, end, out float? distScale)
                || !TryReadSafeFloatParam(r, end, out float? maxDist)
                || !TryReadSafeFloatParam(r, end, out float? minDist)
                || !TryReadSafeFloatParam(r, end, out float? fadeDist)
                || !TryReadSafeFloatParam(r, end, out float? fadeInDist)
                || !TryReadSafeFloatParam(r, end, out float? rayBias)
                || !TryReadSafeFloatParam(r, end, out float? thickness))
            {
                return null;
            }
            if (!TryReadSafeAlignedBool(r, end, out bool scOv)) return null;
            int scVal = r.ReadInt32();
            if (scVal < 0) return null;
            int? sampleCount = scOv ? scVal : null;
            var ov = new Scene3DHdrpContactShadowsOverride(
                enable, length, opacity, distScale, maxDist, minDist, fadeDist, fadeInDist, rayBias, thickness, sampleCount);
            return ov.HasAnyOverride ? ov : null;
        }
    }

    private void ReadDiffusionProfileList(
        MonoBehaviour comp,
        MonoScript script,
        Action<SerializedFile, PPtr<MonoBehaviour>> collectPtr)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return;
            if (!fields.Contains("diffusionProfiles") || fields["diffusionProfiles"] is not IDictionary param || !Flag(param, "m_OverrideState"))
                return;
            if (param["m_Value"] is not IList list) return;
            for (int i = 0; i < list.Count; i++)
                collectPtr(comp.assetsFile, Pointer<MonoBehaviour>(list[i], comp.assetsFile));
            return;
        }

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isLegacy7To9 = !isHdrp10 && IsLegacyHdrp7To9VolumeAsset(comp);
        bool knownHash = HasLayout(comp, DiffusionProfileListHash);
        var ptrs = ReadBinaryBody(comp, (reader, end) =>
        {
            if (end - reader.Position < 12 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return Array.Empty<PPtr<MonoBehaviour>>();
            long afterActive = reader.Position;
            if (knownHash)
                return TryReadDpListAt(reader, afterActive, end, requireStrictPtrs: false, out var knownPtrs) ? knownPtrs : Array.Empty<PPtr<MonoBehaviour>>();

            if (isLegacy7To9)
            {
                if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn)
                    && TryReadDpListAt(reader, afterDn, end, requireStrictPtrs: true, out var dnPtrs))
                    return dnPtrs;
                if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOpt)
                    && TryReadDpListAt(reader, afterOpt, end, requireStrictPtrs: true, out var optPtrs))
                    return optPtrs;
                return TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    && TryReadDpListAt(reader, afterActive + 4, end, requireStrictPtrs: true, out var advPtrs)
                    ? advPtrs : Array.Empty<PPtr<MonoBehaviour>>();
            }

            if (isHdrp10 && TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                && TryReadDpListAt(reader, afterActive + 4, end, requireStrictPtrs: true, out var adv10Ptrs))
                return adv10Ptrs;

            if (TryReadDpListAt(reader, afterActive, end, requireStrictPtrs: true, out var stdPtrs))
                return stdPtrs;
            return TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                && TryReadDpListAt(reader, afterActive + 4, end, requireStrictPtrs: true, out var fbPtrs)
                ? fbPtrs : Array.Empty<PPtr<MonoBehaviour>>();
        });
        for (int i = 0; i < ptrs.Length; i++)
            collectPtr(comp.assetsFile, ptrs[i]);

        static bool TryReadDpListAt(ObjectReader r, long offset, long end, bool requireStrictPtrs, out PPtr<MonoBehaviour>[] ptrs)
        {
            ptrs = Array.Empty<PPtr<MonoBehaviour>>();
            if (end - offset < 8) return false;
            r.Position = offset;
            if (!TryReadSafeAlignedBool(r, end, out bool ov)) return false;
            int count = r.ReadInt32();
            if (count < 0 || (long)count * 12 > end - r.Position) return false;
            if (!ov) return true;
            var arr = new PPtr<MonoBehaviour>[count];
            for (int i = 0; i < count; i++)
            {
                var p = new PPtr<MonoBehaviour>(r);
                if (requireStrictPtrs && !IsValidPPtr(r.assetsFile, p))
                    return false;
                arr[i] = p;
            }
            ptrs = arr;
            return true;
        }
    }

    private Scene3DHdrpDiffusionProfile? ReadDiffusionProfile(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!fields.Contains("profile") || fields["profile"] is not IDictionary profile)
                return null;
            uint hash = profile.Contains("hash")
                ? profile["hash"] switch { uint u => u, int si => unchecked((uint)si), _ => 0u }
                : 0u;
            if (hash == 0u) return null;
            var sd = ReadColorRgbDirect(profile, "scatteringDistance", new Vec3(0.5f, 0.5f, 0.5f));
            float sdMul = ReadOptionalFloat(profile, "scatteringDistanceMultiplier", 1f);
            var tint = ReadColorRgbDirect(profile, "transmissionTint", Vec3.One);
            var thickness = ReadVec2(profile, "thicknessRemap", new Vec2(0f, 5f));
            float worldScale = MathF.Max(0.001f, ReadOptionalFloat(profile, "worldScale", 1f));
            float ior = Math.Clamp(ReadOptionalFloat(profile, "ior", 1.4f), 1f, 2f);
            uint texMode = profile.Contains("texturingMode")
                ? profile["texturingMode"] switch { uint u => u, int si => unchecked((uint)si), _ => 0u }
                : 0u;
            uint transMode = profile.Contains("transmissionMode")
                ? profile["transmissionMode"] switch { uint u => u, int si => unchecked((uint)si), _ => 1u }
                : 1u;
            float smA = 1f, smB = 1f;
            if (profile.Contains("smoothnessMultipliers") && profile["smoothnessMultipliers"] is IDictionary sm)
            {
                if (sm["x"] is float fx && float.IsFinite(fx)) smA = fx;
                if (sm["y"] is float fy && float.IsFinite(fy)) smB = fy;
            }
            float lobeMix = ReadOptionalFloat(profile, "lobeMix", 0.5f);
            float diffuseShadingPower = ReadOptionalFloat(profile, "diffuseShadingPower", 1f);
            var borderAtten = ReadColorRgbDirect(profile, "borderAttenuationColor", Vec3.One);
            return new Scene3DHdrpDiffusionProfile(hash, sd, MathF.Max(0f, sdMul), tint, thickness, worldScale, ior, transMode, texMode)
            {
                SmoothnessMultiplierA = smA,
                SmoothnessMultiplierB = smB,
                LobeMix = lobeMix,
                DiffuseShadingPower = diffuseShadingPower,
                BorderAttenuationColor = borderAtten
            };
        }

        bool is7To9 = HasLayout(comp, DiffusionProfileHash8) || IsLegacyHdrp7To9VolumeAsset(comp);
        bool is10 = !is7To9 && IsHdrp10Asset(comp);
        bool is12 = HasLayout(comp, DiffusionProfileHash12);
        bool is14 = HasLayout(comp, DiffusionProfileHash14) || HasLayout(comp, DiffusionProfileHash13);
        bool is17 = HasLayout(comp, DiffusionProfileHash17);
        bool is17Point3OrNewer = HasLayout(comp, DiffusionProfileHash17Point3) || (!is17 && IsHdrp17Point3OrNewer(comp));
        bool knownHash = HasLayout(comp, DiffusionProfileHash8) || is12 || is14 || is17 || HasLayout(comp, DiffusionProfileHash17Point3);

        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long remaining = end - bodyStart;
            if (remaining < 60)
                return (Scene3DHdrpDiffusionProfile?)null;

            if (knownHash)
            {
                return TryReadDiffusionProfileVariant(
                    reader, bodyStart, end,
                    skipVersion: is17Point3OrNewer || is17 || (is7To9 && remaining >= 64),
                    hasSdMultiplier: !(is7To9 || is10 || is12),
                    hasHdrp17Fields: is17 || is17Point3OrNewer,
                    hasBorderAtten: is17Point3OrNewer,
                    validateInvariants: false);
            }

            // Unseen TypeHash across HDRP 7-18+: probe structurally by body size with invariant validation.
            (bool SkipVer, bool HasMul, bool Has17, bool HasBorder)[] candidates = remaining >= 100
                ? [(true, true, true, true), (true, true, true, false), (false, true, false, false)]
                : remaining >= 84
                    ? [(true, true, true, false), (false, true, false, false)]
                    : remaining >= 64
                        ? [(false, true, false, false), (true, false, false, false), (false, false, false, false)]
                        : [(false, false, false, false)];
            foreach (var c in candidates)
            {
                if (TryReadDiffusionProfileVariant(reader, bodyStart, end, c.SkipVer, c.HasMul, c.Has17, c.HasBorder, validateInvariants: true) is { } dp)
                    return dp;
            }
            return null;
        });

        static Scene3DHdrpDiffusionProfile? TryReadDiffusionProfileVariant(
            ObjectReader reader,
            long start,
            long end,
            bool skipVersion,
            bool hasSdMultiplier,
            bool hasHdrp17Fields,
            bool hasBorderAtten,
            bool validateInvariants)
        {
            int required = 60 + (skipVersion ? 4 : 0) + (hasSdMultiplier ? 4 : 0) + (hasHdrp17Fields ? 16 : 0) + (hasBorderAtten ? 16 : 0);
            if (end - start < required) return null;
            reader.Position = start;
            if (skipVersion) SkipBytes(reader, end, sizeof(int));
            var sd = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            _ = reader.ReadSingle(); // a
            float sdMul = hasSdMultiplier ? reader.ReadSingle() : 1f;
            var tint = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            _ = reader.ReadSingle(); // a
            uint texMode = reader.ReadUInt32();
            float smA = 1f, smB = 1f, lobeMix = 0.5f, diffuseShadingPower = 1f;
            var borderAtten = Vec3.One;
            if (hasHdrp17Fields)
            {
                float rawSmA = reader.ReadSingle();
                float rawSmB = reader.ReadSingle();
                float rawLobe = reader.ReadSingle();
                float rawPower = reader.ReadSingle();
                if (validateInvariants && (!float.IsFinite(rawSmA) || !float.IsFinite(rawSmB) || !float.IsFinite(rawLobe) || !float.IsFinite(rawPower)))
                    return null;
                if (float.IsFinite(rawSmA)) smA = rawSmA;
                if (float.IsFinite(rawSmB)) smB = rawSmB;
                if (float.IsFinite(rawLobe)) lobeMix = rawLobe;
                if (float.IsFinite(rawPower)) diffuseShadingPower = rawPower;
            }
            if (hasBorderAtten)
            {
                float br = reader.ReadSingle();
                float bg = reader.ReadSingle();
                float bb = reader.ReadSingle();
                _ = reader.ReadSingle(); // a
                if (validateInvariants && (!float.IsFinite(br) || !float.IsFinite(bg) || !float.IsFinite(bb)))
                    return null;
                if (float.IsFinite(br) && float.IsFinite(bg) && float.IsFinite(bb))
                    borderAtten = new Vec3(br, bg, bb);
            }
            uint transMode = reader.ReadUInt32();
            var thickness = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            float rawWorldScale = reader.ReadSingle();
            float rawIor = reader.ReadSingle();
            uint hash = reader.ReadUInt32();
            if (hash == 0u) return null;
            if (validateInvariants)
            {
                if (!float.IsFinite(sd.X) || !float.IsFinite(sd.Y) || !float.IsFinite(sd.Z)
                    || !float.IsFinite(sdMul) || sdMul < 0f
                    || !float.IsFinite(tint.X) || !float.IsFinite(tint.Y) || !float.IsFinite(tint.Z)
                    || !float.IsFinite(thickness.X) || !float.IsFinite(thickness.Y)
                    || !float.IsFinite(rawWorldScale) || rawWorldScale <= 0f
                    || !float.IsFinite(rawIor) || rawIor is < 0.99f or > 2.01f
                    || texMode > 1u || transMode > 1u)
                {
                    return null;
                }
            }
            float worldScale = MathF.Max(0.001f, rawWorldScale);
            float ior = Math.Clamp(rawIor, 1f, 2f);
            return new Scene3DHdrpDiffusionProfile(hash, sd, MathF.Max(0f, sdMul), tint, thickness, worldScale, ior, transMode, texMode)
            {
                SmoothnessMultiplierA = smA,
                SmoothnessMultiplierB = smB,
                LobeMix = lobeMix,
                DiffuseShadingPower = diffuseShadingPower,
                BorderAttenuationColor = borderAtten
            };
        }
    }

    private Scene3DUrpWhiteBalanceOverride? ReadWhiteBalance(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DUrpWhiteBalanceOverride(
                Temperature: ReadOptionalFloatOverride(fields, "temperature"),
                Tint: ReadOptionalFloatOverride(fields, "tint"));
            return ov.HasAnyOverride ? ov : null;
        }
        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && IsLegacyHdrp7To9VolumeAsset(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 20 || !ReadAlignedBool(reader, end)) return null;
            if (isHdrp8 || (isHdrp10 && bodyLen >= 40))
            {
                if (isHdrp10) _ = ReadAlignedBool(reader, end);
                else SkipBinaryString(reader, end);
                if (end - reader.Position < 32) return null;
                var ov8 = new Scene3DUrpWhiteBalanceOverride(
                    ReadBinaryClampedFloatParam8(reader, end),
                    ReadBinaryClampedFloatParam8(reader, end));
                return ov8.HasAnyOverride ? ov8 : null;
            }
            if (end - reader.Position < 16) return null;
            var ov = new Scene3DUrpWhiteBalanceOverride(
                ReadBinaryFloatParam(reader, end),
                ReadBinaryFloatParam(reader, end));
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DUrpLiftGammaGainOverride? ReadLiftGammaGain(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DUrpLiftGammaGainOverride(
                Lift: ReadOptionalVec4Override(fields, "lift"),
                Gamma: ReadOptionalVec4Override(fields, "gamma"),
                Gain: ReadOptionalVec4Override(fields, "gain"));
            return ov.HasAnyOverride ? ov : null;
        }
        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && IsLegacyHdrp7To9VolumeAsset(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 64 || !ReadAlignedBool(reader, end)) return null;
            if (isHdrp8 || (isHdrp10 && bodyLen >= 68))
            {
                if (isHdrp10) _ = ReadAlignedBool(reader, end);
                else SkipBinaryString(reader, end);
            }
            if (end - reader.Position < 60) return null;
            var ov = new Scene3DUrpLiftGammaGainOverride(
                ReadBinaryVec4Param(reader, end),
                ReadBinaryVec4Param(reader, end),
                ReadBinaryVec4Param(reader, end));
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DUrpShadowsMidtonesHighlightsOverride? ReadShadowsMidtonesHighlights(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                Shadows: ReadOptionalVec4Override(fields, "shadows"),
                Midtones: ReadOptionalVec4Override(fields, "midtones"),
                Highlights: ReadOptionalVec4Override(fields, "highlights"),
                ShadowsStart: ReadOptionalFloatOverride(fields, "shadowsStart"),
                ShadowsEnd: ReadOptionalFloatOverride(fields, "shadowsEnd"),
                HighlightsStart: ReadOptionalFloatOverride(fields, "highlightsStart"),
                HighlightsEnd: ReadOptionalFloatOverride(fields, "highlightsEnd"));
            return ov.HasAnyOverride ? ov : null;
        }
        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && IsLegacyHdrp7To9VolumeAsset(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 96 || !ReadAlignedBool(reader, end)) return null;
            if (isHdrp8 || (isHdrp10 && bodyLen >= 116))
            {
                if (isHdrp10) _ = ReadAlignedBool(reader, end);
                else SkipBinaryString(reader, end);
                if (end - reader.Position < 108) return null;
                var ov8 = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                    ReadBinaryVec4Param(reader, end),
                    ReadBinaryVec4Param(reader, end),
                    ReadBinaryVec4Param(reader, end),
                    ReadBinaryMinFloatParam8(reader, end),
                    ReadBinaryMinFloatParam8(reader, end),
                    ReadBinaryMinFloatParam8(reader, end),
                    ReadBinaryMinFloatParam8(reader, end));
                return ov8.HasAnyOverride ? ov8 : null;
            }
            if (end - reader.Position < 92) return null;
            var ov = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                ReadBinaryVec4Param(reader, end),
                ReadBinaryVec4Param(reader, end),
                ReadBinaryVec4Param(reader, end),
                ReadBinaryFloatParam(reader, end),
                ReadBinaryFloatParam(reader, end),
                ReadBinaryFloatParam(reader, end),
                ReadBinaryFloatParam(reader, end));
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpSsrOverride? ReadScreenSpaceReflection(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpSsrOverride(
                Enabled: ReadOptionalBoolOverride(fields, "enabled"),
                Algorithm: ReadOptionalIntOverride(fields, "usedAlgorithm") ?? ReadOptionalIntOverride(fields, "tracing"),
                MinSmoothness: ReadOptionalFloatOverride(fields, "minSmoothness"),
                SmoothnessFadeStart: ReadOptionalFloatOverride(fields, "smoothnessFadeStart"),
                MaxRaySteps: ReadOptionalIntOverride(fields, "m_RayMaxIterations") ?? ReadOptionalIntOverride(fields, "rayMaxIterations") ?? ReadOptionalIntOverride(fields, "m_MaxMixedRaySteps"),
                ScreenFadeDistance: ReadOptionalFloatOverride(fields, "screenFadeDistance"),
                ObjectThickness: ReadOptionalFloatOverride(fields, "depthBufferThickness") ?? ReadOptionalFloatOverride(fields, "objectThickness"));
            return ov.HasAnyOverride ? ov : null;
        }

        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && IsLegacyHdrp7To9VolumeAsset(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 44 || !TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return (Scene3DHdrpSsrOverride?)null;
            long afterActive = reader.Position;
            if (isHdrp8)
            {
                if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDn)) reader.Position = afterDn;
                else if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && end - (afterActive + 4) >= 40) reader.Position = afterActive + 4;
                else reader.Position = afterActive;
                if (end - reader.Position < 40) return null;
                try
                {
                    if (!TryReadSafeAlignedBool(reader, end, out _)) return null; // quality ov
                    int qualityVal8 = reader.ReadInt32();
                    if (qualityVal8 is < 0 or > 3) return null;
                    bool? en8 = ReadBinaryBoolParam(reader, end);
                    float? minSm8 = ReadBinaryClampedFloatParam8(reader, end);
                    float? fadeSm8 = ReadBinaryClampedFloatParam8(reader, end);
                    if ((minSm8 is < 0f or > 1f) || (fadeSm8 is < 0f or > 1f)) return null;
                    var ov8 = new Scene3DHdrpSsrOverride(en8, null, minSm8, fadeSm8, null, null, null);
                    return ov8.HasAnyOverride ? ov8 : null;
                }
                catch (InvalidDataException) { return null; }
            }

            // HDRP 12-17 layout: active(4), quality(8), enabled(8), enabledTransparent(8), tracing(8), minSmoothness(8), smoothnessFadeStart(8), reflectSky(8) = 60B.
            // Only parse trailing thickness/maxSteps/screenFade on exact compact 84B layout to avoid shifted reads.
            long probe = afterActive;
            if (isHdrp10 && TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)) probe = afterActive + 4;
            reader.Position = probe;
            if (end - reader.Position < 56) return null;
            try
            {
                if (!TryReadSafeAlignedBool(reader, end, out _)) return null; // quality ov
                int qualityVal = reader.ReadInt32();
                if (qualityVal is < 0 or > 3) return null;
                if (!TryReadSafeBoolParamStrict(reader, end, out bool? enabled)) return null;
                if (!TryReadSafeBoolParamStrict(reader, end, out _)) return null; // enabledTransparent
                if (!TryReadSafeAlignedBool(reader, end, out bool tracingOv)) return null;
                int tracingVal = reader.ReadInt32();
                if (tracingVal is < 0 or > 2) return null;
                int? algorithm = tracingOv ? tracingVal : null;
                if (!TryReadSafeUnitFloatParam(reader, end, out float? minSmooth)) return null;
                if (!TryReadSafeUnitFloatParam(reader, end, out float? fadeSmooth)) return null;
                if (!TryReadSafeBoolParamStrict(reader, end, out _)) return null; // reflectSky

                float? thickness = null;
                int? maxSteps = null;
                float? screenFade = null;
                if (end - reader.Position == 24)
                {
                    thickness = ReadBinaryFloatParam(reader, end);
                    maxSteps = ReadBinaryIntParam(reader, end);
                    screenFade = ReadBinaryFloatParam(reader, end);
                    if (thickness is < 0f || maxSteps is < 0 || screenFade is < 0f or > 1f) return null;
                }
                var ov = new Scene3DHdrpSsrOverride(enabled, algorithm, minSmooth, fadeSmooth, maxSteps, screenFade, thickness);
                return ov.HasAnyOverride ? ov : null;
            }
            catch (InvalidDataException) { return null; }
        });
    }

    private static bool TryReadValidatedVolumetricFogTail(
        ObjectReader reader,
        long end,
        out (Vec3? Albedo, float? ProbeDimmer, float? DepthExtent, float? SliceUniformity, float? Anisotropy) result)
    {
        result = default;
        long saved = reader.Position;
        if (end - saved < 52) return false;
        try
        {
            if (!TryReadSafeAlignedBool(reader, end, out bool albOv)) { reader.Position = saved; return false; }
            float ar = reader.ReadSingle(), ag = reader.ReadSingle(), ab = reader.ReadSingle();
            _ = reader.ReadSingle(); // a
            if (!float.IsFinite(ar) || !float.IsFinite(ag) || !float.IsFinite(ab) || ar < 0f || ag < 0f || ab < 0f)
            {
                reader.Position = saved;
                return false;
            }
            Vec3? albedo = albOv ? new Vec3(SrgbToLinearChannel(ar), SrgbToLinearChannel(ag), SrgbToLinearChannel(ab)) : null;

            if (!TryReadSafeAlignedBool(reader, end, out bool dimOv)) { reader.Position = saved; return false; }
            float dim = reader.ReadSingle();
            if (!float.IsFinite(dim) || dim < 0f) { reader.Position = saved; return false; }
            float? probeDim = dimOv ? dim : null;

            if (!TryReadSafeAlignedBool(reader, end, out bool extOv)) { reader.Position = saved; return false; }
            float ext = reader.ReadSingle();
            if (!float.IsFinite(ext) || ext <= 0f) { reader.Position = saved; return false; }
            float? depthExt = extOv ? ext : null;

            if (!TryReadSafeAlignedBool(reader, end, out bool uniOv)) { reader.Position = saved; return false; }
            float uni = reader.ReadSingle();
            if (!float.IsFinite(uni) || uni is < 0f or > 1f) { reader.Position = saved; return false; }
            float? sliceUnif = uniOv ? uni : null;

            if (!TryReadSafeAlignedBool(reader, end, out bool anisoOv)) { reader.Position = saved; return false; }
            float aniso = reader.ReadSingle();
            if (!float.IsFinite(aniso) || aniso is < -1f or > 1f) { reader.Position = saved; return false; }
            float? anisotropy = anisoOv ? aniso : null;

            result = (albedo, probeDim, depthExt, sliceUnif, anisotropy);
            return true;
        }
        catch (InvalidDataException)
        {
            reader.Position = saved;
            return false;
        }
    }

    private static bool TryReadSafeBoolParamStrict(ObjectReader reader, long end, out bool? value)
    {
        value = null;
        if (end - reader.Position < 8) return false;
        if (!TryReadSafeAlignedBool(reader, end, out bool ov)) return false;
        if (!TryReadSafeAlignedBool(reader, end, out bool val)) return false;
        value = ov ? val : null;
        return true;
    }

    private static bool TryReadSafeUnitFloatParam(ObjectReader reader, long end, out float? value)
    {
        value = null;
        if (end - reader.Position < 8) return false;
        if (!TryReadSafeAlignedBool(reader, end, out bool ov)) return false;
        float val = reader.ReadSingle();
        if (!float.IsFinite(val) || val is < 0f or > 1f) return false;
        value = ov ? val : null;
        return true;
    }

    private Scene3DColorCurvesOverride? ReadHdrpColorCurves(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        var ov = new Scene3DColorCurvesOverride(
            Master: ReadTextureCurveOverride(fields, "master", loop: false, zeroValue: 0f),
            Red: ReadTextureCurveOverride(fields, "red", loop: false, zeroValue: 0f),
            Green: ReadTextureCurveOverride(fields, "green", loop: false, zeroValue: 0f),
            Blue: ReadTextureCurveOverride(fields, "blue", loop: false, zeroValue: 0f),
            HueVsHue: ReadTextureCurveOverride(fields, "hueVsHue", loop: true, zeroValue: 0.5f),
            HueVsSat: ReadTextureCurveOverride(fields, "hueVsSat", loop: true, zeroValue: 0.5f),
            SatVsSat: ReadTextureCurveOverride(fields, "satVsSat", loop: false, zeroValue: 0.5f),
            LumVsSat: ReadTextureCurveOverride(fields, "lumVsSat", loop: false, zeroValue: 0.5f));
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DChannelMixerOverride? ReadHdrpChannelMixer(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        float? Scale(float? pct) => pct.HasValue ? pct.Value * 0.01f : null;
        var ov = new Scene3DChannelMixerOverride(
            Scale(ReadOptionalFloatOverride(fields, "redOutRedIn")),
            Scale(ReadOptionalFloatOverride(fields, "redOutGreenIn")),
            Scale(ReadOptionalFloatOverride(fields, "redOutBlueIn")),
            Scale(ReadOptionalFloatOverride(fields, "greenOutRedIn")),
            Scale(ReadOptionalFloatOverride(fields, "greenOutGreenIn")),
            Scale(ReadOptionalFloatOverride(fields, "greenOutBlueIn")),
            Scale(ReadOptionalFloatOverride(fields, "blueOutRedIn")),
            Scale(ReadOptionalFloatOverride(fields, "blueOutGreenIn")),
            Scale(ReadOptionalFloatOverride(fields, "blueOutBlueIn")));
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DColorLookupOverride? ReadHdrpColorLookup(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        var tex = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "texture");
        var ov = new Scene3DColorLookupOverride(tex, ReadOptionalFloatOverride(fields, "contribution"), IsLogHdr: true, Is3D: false);
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DSplitToningOverride? ReadHdrpSplitToning(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        var ov = new Scene3DSplitToningOverride(
            ReadColorRgbOverride(fields, "shadows"),
            ReadColorRgbOverride(fields, "highlights"),
            ReadOptionalFloatOverride(fields, "balance"));
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DPaniniProjectionOverride? ReadHdrpPaniniProjection(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        var ov = new Scene3DPaniniProjectionOverride(
            ReadOptionalFloatOverride(fields, "distance"),
            ReadOptionalFloatOverride(fields, "cropToFit"));
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DDofOverride? ReadHdrpDepthOfField(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        int? focusMode = ReadOptionalIntOverride(fields, "focusMode");
        int? mappedMode = focusMode.HasValue ? focusMode.Value switch { 1 => 2, 2 => 3, _ => 0 } : null;
        var ov = new Scene3DDofOverride(
            Mode: mappedMode,
            FocusDistance: ReadOptionalFloatOverride(fields, "focusDistance"),
            FocalLength: ReadOptionalFloatOverride(fields, "focalLength"),
            Aperture: ReadOptionalFloatOverride(fields, "aperture"),
            NearFocusStart: ReadOptionalFloatOverride(fields, "nearFocusStart"),
            NearFocusEnd: ReadOptionalFloatOverride(fields, "nearFocusEnd"),
            FarFocusStart: ReadOptionalFloatOverride(fields, "farFocusStart"),
            FarFocusEnd: ReadOptionalFloatOverride(fields, "farFocusEnd"),
            NearMaxBlur: ReadOptionalFloatOverride(fields, "nearMaxBlur"),
            FarMaxBlur: ReadOptionalFloatOverride(fields, "farMaxBlur"),
            BladeCount: ReadOptionalIntOverride(fields, "bladeCount"),
            BladeCurvature: ReadOptionalFloatOverride(fields, "bladeCurvature"),
            BladeRotation: ReadOptionalFloatOverride(fields, "bladeRotation"),
            HighQualitySampling: ReadOptionalBoolOverride(fields, "highQualitySampling"));
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DMotionBlurOverride? ReadHdrpMotionBlur(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        var ov = new Scene3DMotionBlurOverride(
            Intensity: ReadOptionalFloatOverride(fields, "intensity"),
            Clamp: ReadOptionalFloatOverride(fields, "cameraRotationVelocityClamp"),
            MinimumVelocity: ReadOptionalFloatOverride(fields, "minimumVelocity"),
            MaximumVelocity: ReadOptionalFloatOverride(fields, "maximumVelocity"),
            ShutterAngle: ReadOptionalFloatOverride(fields, "shutterAngle"),
            Quality: ReadOptionalIntOverride(fields, "quality"));
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DChromaticAberrationOverride? ReadHdrpChromaticAberration(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        var ov = new Scene3DChromaticAberrationOverride(
            Intensity: ReadOptionalFloatOverride(fields, "intensity"),
            SpectralLut: ReadOptionalTextureRefOverride(comp.assetsFile, fields, "spectralLut"),
            MaxSamples: ReadOptionalIntOverride(fields, "maxSamples"));
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DLensDistortionOverride? ReadHdrpLensDistortion(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        var ov = new Scene3DLensDistortionOverride(
            Intensity: ReadOptionalFloatOverride(fields, "intensity"),
            XMultiplier: ReadOptionalFloatOverride(fields, "xMultiplier"),
            YMultiplier: ReadOptionalFloatOverride(fields, "yMultiplier"),
            Center: ReadOptionalVec2Override(fields, "center"),
            Scale: ReadOptionalFloatOverride(fields, "scale"));
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DFilmGrainOverride? ReadHdrpFilmGrain(MonoBehaviour comp, MonoScript script)
    {
        if (!TryReadFields(comp, script, out var fields) || fields == null || !Flag(fields, "active")) return null;
        var ov = new Scene3DFilmGrainOverride(
            LookupType: ReadOptionalIntOverride(fields, "type"),
            Intensity: ReadOptionalFloatOverride(fields, "intensity"),
            Response: ReadOptionalFloatOverride(fields, "response"),
            CustomTexture: ReadOptionalTextureRefOverride(comp.assetsFile, fields, "texture"));
        return ov.HasAnyOverride ? ov : null;
    }

    private Scene3DPlanarProbeInfo[] ReadHdrpPlanarReflectionProbes(List<(MonoBehaviour Component, MonoScript Script)> components)
    {
        var list = new List<Scene3DPlanarProbeInfo>(components.Count);
        foreach (var (comp, compScript) in components)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!TryReadFields(comp, compScript, out var fields) || fields == null) continue;
                var owner = Resolve(comp.assetsFile, comp.m_GameObject);
                var tr = TransformOf(owner);
                var worldUnity = World(tr);
                var posUnity = worldUnity.Translation;
                var rotUnity = WorldRotation(tr);
                if (AdvancedSceneEffectsReader.TryReadPlanarReflectionProbeFromFields(owner.m_Name, posUnity, rotUnity, fields, out var p) && p != null)
                {
                    list.Add(new Scene3DPlanarProbeInfo(
                        p.Name, p.PlaneOriginUnity, p.PlaneNormalUnity, p.PlaneRightUnity, p.PlaneForwardUnity,
                        p.HalfExtents, p.PlaneThickness, p.ClipPlaneOffset, p.Resolution, p.Intensity, p.Weight,
                        p.BlendDistance, p.LightLayerMask, p.IsEnabled,
                        Scene3DSceneBuilder.NormalizeSceneFileName(comp.assetsFile.fileName),
                        owner.m_PathID));
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"HDRP PlanarReflectionProbe '{comp.assetsFile.fileName}#{comp.m_PathID}' skipped: {ex.Message}");
            }
        }
        return list.ToArray();
    }

    private Scene3DLocalVolumetricFogInfo[] ReadHdrpLocalVolumetricFogs(List<(MonoBehaviour Component, MonoScript Script)> components)
    {
        var list = new List<Scene3DLocalVolumetricFogInfo>(components.Count);
        foreach (var (comp, compScript) in components)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (!TryReadFields(comp, compScript, out var fields) || fields == null) continue;
                var owner = Resolve(comp.assetsFile, comp.m_GameObject);
                var tr = TransformOf(owner);
                var worldUnity = World(tr);
                var posUnity = worldUnity.Translation;
                var rotUnity = WorldRotation(tr);
                if (AdvancedSceneEffectsReader.TryReadLocalVolumetricFogFromFields(
                    owner.m_Name,
                    Scene3DSceneBuilder.NormalizeSceneFileName(comp.assetsFile.fileName),
                    owner.m_PathID,
                    posUnity,
                    rotUnity,
                    fields,
                    raw => ResolveTextureRef(comp.assetsFile, Pointer<Texture>(raw, comp.assetsFile)),
                    out var fogInfo) && fogInfo != null)
                {
                    list.Add(fogInfo);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"HDRP LocalVolumetricFog '{comp.assetsFile.fileName}#{comp.m_PathID}' skipped: {ex.Message}");
            }
        }
        return list.ToArray();
    }

    private Scene3DAssetRef? ReadOptionalTextureRefOverride(SerializedFile ownerFile, IDictionary fields, string name)
    {
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue) || rawValue == null)
            return null;
        var ptr = Pointer<Texture>(rawValue, ownerFile);
        return ptr.IsNull ? Scene3DAssetRef.Empty : ResolveTextureRef(ownerFile, ptr);
    }

    private Scene3DAssetRef? ReadBinaryTextureRefParam(SerializedFile ownerFile, ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 16);
        bool ov = ReadAlignedBool(reader, end);
        var ptr = new PPtr<Texture>(reader);
        if (!ov) return null;
        return ptr.IsNull ? Scene3DAssetRef.Empty : ResolveTextureRef(ownerFile, ptr);
    }

    private static Scene3DColorCurve? ReadTextureCurveOverride(IDictionary fields, string name, bool loop, float zeroValue)
    {
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue) || rawValue is not IDictionary curveContainer)
            return null;
        IDictionary? animCurve = curveContainer.Contains("m_Curve") && curveContainer["m_Curve"] is IList
            ? curveContainer
            : curveContainer.Contains("curve") && curveContainer["curve"] is IDictionary inner
                ? inner
                : null;
        if (animCurve == null || !animCurve.Contains("m_Curve") || animCurve["m_Curve"] is not IList keys)
            return null;
        var pts = new List<Scene3DColorCurvePoint>(keys.Count);
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i] is not IDictionary kf) continue;
            float t = kf.Contains("time") && kf["time"] is float tf && float.IsFinite(tf) ? tf : 0f;
            float v = kf.Contains("value") && kf["value"] is float vf && float.IsFinite(vf) ? vf : zeroValue;
            float inT = kf.Contains("inSlope") && kf["inSlope"] is float ins && float.IsFinite(ins) ? ins : 0f;
            float outT = kf.Contains("outSlope") && kf["outSlope"] is float outs && float.IsFinite(outs) ? outs : 0f;
            pts.Add(new Scene3DColorCurvePoint(t, v, inT, outT));
        }
        return pts.Count > 0 ? new Scene3DColorCurve(pts.ToArray(), loop, zeroValue) : null;
    }

    private Scene3DHdrpMicroShadowsOverride? ReadMicroShadows(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpMicroShadowsOverride(
                Enable: ReadOptionalBoolOverride(fields, "enable"),
                Opacity: ReadOptionalFloatOverride(fields, "opacity"));
            return ov.HasAnyOverride ? ov : null;
        }
        bool isHdrp10 = IsHdrp10Asset(comp);
        bool isHdrp8 = !isHdrp10 && IsLegacyHdrp7To9VolumeAsset(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyLen = end - reader.Position;
            if (bodyLen < 20 || !ReadAlignedBool(reader, end)) return (Scene3DHdrpMicroShadowsOverride?)null;
            if (isHdrp8 || (isHdrp10 && bodyLen >= 32))
            {
                if (isHdrp10) _ = ReadAlignedBool(reader, end);
                else SkipBinaryString(reader, end);
                if (end - reader.Position < 24) return null;
                var ov8 = new Scene3DHdrpMicroShadowsOverride(
                    ReadBinaryBoolParam(reader, end),
                    ReadBinaryClampedFloatParam8(reader, end));
                return ov8.HasAnyOverride ? ov8 : null;
            }
            if (end - reader.Position < 16) return null;
            var ov = new Scene3DHdrpMicroShadowsOverride(
                ReadBinaryBoolParam(reader, end),
                ReadBinaryFloatParam(reader, end));
            return ov.HasAnyOverride ? ov : null;
        });
    }

    private Scene3DHdrpGlobalIlluminationOverride? ReadGlobalIllumination(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DHdrpGlobalIlluminationOverride(
                Enable: ReadOptionalBoolOverride(fields, "enable"),
                RaySteps: ReadOptionalIntOverride(fields, "m_MaxRaySteps") ?? ReadOptionalIntOverride(fields, "maxRaySteps"),
                MaxRayDistance: ReadOptionalFloatOverride(fields, "maxRayDistance") ?? ReadOptionalFloatOverride(fields, "rayLength"),
                DepthBufferThickness: ReadOptionalFloatOverride(fields, "depthBufferThickness"),
                FullResolution: ReadOptionalBoolOverride(fields, "m_FullResolution") ?? ReadOptionalBoolOverride(fields, "fullResolution"));
            return ov.HasAnyOverride ? ov : null;
        }
        return null;
    }

    internal static IReadOnlyList<Scene3DHdrpCustomPassDescriptor> ReadHdrpCustomPasses(
        SerializedFile[] files,
        Func<string, string?>? resolveDiskPath,
        TypeTreeStore? typeTrees,
        System.Threading.CancellationToken token,
        Func<SerializedFile?, int, long, Scene3DAssetRef>? resolveAssetRef = null,
        Scene3DEphemeralBundleScope? alreadyOpenScope = null)
    {
        if (files == null || files.Length == 0)
            return Array.Empty<Scene3DHdrpCustomPassDescriptor>();

        var resolvedTypeTrees = typeTrees ?? files[0].assetsManager.TypeTreeStore;
        using var reader = new SceneCameraReader(resolveDiskPath, resolvedTypeTrees, token, resolveAssetRef,
            alreadyOpenScope: alreadyOpenScope, alreadyOpenFiles: files);
        var discovered = new List<Scene3DHdrpCustomPassDescriptor>();
        int registrationBase = 0;

        foreach (var file in files)
        {
            if (file?.m_Objects == null) continue;
            var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
            foreach (var info in file.m_Objects)
            {
                if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
                token.ThrowIfCancellationRequested();
                var script = reader.ComponentScript(file, info, scriptsByType, out var component);
                if (script is not { m_ClassName: "CustomPassVolume" } || !IsHdrpNamespace(script.m_Namespace))
                    continue;

                component ??= reader.ObjectAt<MonoBehaviour>(file, info.m_PathID);
                if (!component.m_GameObject.IsNull)
                {
                    var owner = reader.Resolve(file, component.m_GameObject);
                    if (!reader.IsActive(owner))
                        continue;
                }

                bool volumeEnabled = component.m_Enabled != 0;
                IReadOnlyList<SrpCustomPassDescriptor> rawPasses;
                if (reader.TryReadFields(component, script, out var fields) && fields != null)
                {
                    if (!fields.IsReadOnly && !fields.Contains("m_Enabled"))
                        fields["m_Enabled"] = volumeEnabled;
                    rawPasses = SrpCustomPassReader.ReadHdrpCustomPassVolume(fields, registrationBase);
                }
                else
                {
                    byte[] body = ReadBinaryBody(component, static (r, end) =>
                    {
                        int rem = checked((int)(end - r.Position));
                        return rem > 0 ? r.ReadBytes(rem) : Array.Empty<byte>();
                    });
                    if (!SrpCustomPassReader.TryReadHdrpCustomPassVolume(body, registrationBase, out rawPasses, volumeEnabled: volumeEnabled))
                    {
                        Logger.Warning($"HDRP CustomPassVolume '{file.fileName}#{component.m_PathID}' could not be decoded from stripped binary.");
                        continue;
                    }
                }

                registrationBase += rawPasses.Count;
                for (int i = 0; i < rawPasses.Count; i++)
                {
                    var raw = rawPasses[i];
                    var matRef = !raw.OverrideMaterial.IsNull
                        ? reader.ResolveTextureRef(file, new PPtr<Texture>(raw.OverrideMaterial.FileId, raw.OverrideMaterial.PathId, file))
                        : Scene3DAssetRef.Empty;
                    bool isActive = volumeEnabled && raw.Enabled;
                    Scene3DRendererFeatureSupportKind supportKind;
                    string detail;
                    if (!isActive)
                    {
                        supportKind = Scene3DRendererFeatureSupportKind.Disabled;
                        detail = "Custom pass is disabled.";
                    }
                    else if (raw.ScriptClassName is "FullScreenCustomPass" or "UnityEngine.Rendering.HighDefinition.FullScreenCustomPass")
                    {
                        if (matRef.IsValid)
                        {
                            supportKind = Scene3DRendererFeatureSupportKind.Supported;
                            string passLabel = !string.IsNullOrEmpty(raw.MaterialPassName)
                                ? $"pass '{raw.MaterialPassName}'"
                                : $"pass {raw.FullScreenPassIndex}";
                            detail = $"FullScreenCustomPass executes material '{matRef.EffectiveUniqueId}' {passLabel} at {raw.InjectionPointName}.";
                        }
                        else
                        {
                            supportKind = Scene3DRendererFeatureSupportKind.MissingResource;
                            detail = $"FullScreenCustomPass '{raw.Name}' has no assigned fullscreenPassMaterial.";
                        }
                    }
                    else if (raw.ScriptClassName is "DrawRenderersCustomPass" or "UnityEngine.Rendering.HighDefinition.DrawRenderersCustomPass")
                    {
                        supportKind = Scene3DRendererFeatureSupportKind.Supported;
                        detail = $"DrawRenderersCustomPass renders layerMask 0x{raw.LayerMask:X8} at {raw.InjectionPointName}.";
                    }
                    else
                    {
                        supportKind = Scene3DRendererFeatureSupportKind.UnavailableCustomLogic;
                        detail = $"Custom C# HDRP pass '{raw.ScriptClassName}' (assembly '{raw.AssemblyName}') requires compiled game code and cannot execute in the viewer.";
                    }

                    discovered.Add(new Scene3DHdrpCustomPassDescriptor(
                        Name: raw.Name,
                        ClassName: raw.ScriptClassName,
                        AssemblyName: raw.AssemblyName,
                        InjectionPoint: raw.InjectionOrder,
                        OrderIndex: raw.RegistrationIndex,
                        IsActive: isActive,
                        SupportKind: supportKind,
                        Detail: detail,
                        FullScreenMaterial: matRef,
                        FullScreenPassIndex: raw.FullScreenPassIndex,
                        LayerMask: raw.LayerMask,
                        ClearFlags: (int)raw.ClearFlags,
                        FadeRadius: raw.FadeRadius)
                    {
                        MaterialPassName = raw.MaterialPassName
                    });
                }
            }
        }

        if (discovered.Count > 1)
        {
            discovered.Sort(static (a, b) =>
            {
                int inj = SrpCustomPassReader.GetHdrpInjectionFrameRank(a.InjectionPoint)
                    .CompareTo(SrpCustomPassReader.GetHdrpInjectionFrameRank(b.InjectionPoint));
                if (inj != 0) return inj;
                int ord = a.OrderIndex.CompareTo(b.OrderIndex);
                return ord != 0 ? ord : string.Compare(a.Name, b.Name, StringComparison.Ordinal);
            });
        }
        return discovered.Count > 0 ? discovered : Array.Empty<Scene3DHdrpCustomPassDescriptor>();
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
                && TryReadRenderingLayerMask(fields["m_DecalLayerMask"], out uint parsedDecalMask)
                ? parsedDecalMask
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

        bool is7 = HasLayout(component, DecalProjectorHash7);
        bool is10 = !is7 && (HasLayout(component, DecalProjectorHash10) || IsHdrp10Asset(component) || IsLegacyHdrp7To9VolumeAsset(component));
        bool is17 = HasLayout(component, DecalProjectorHash17) || IsHdrp17Point3OrNewer(component);
        bool isKnown12To14 = HasLayout(component, DecalProjectorHash14) || HasLayout(component, DecalProjectorHash13) || HasLayout(component, DecalProjectorHash12);
        bool allowModernFallback = !is7 && !is10 && !is17 && !isKnown12To14 && IsHdrp12OrNewer(component);
        if (!is7 && !is10 && !is17 && !isKnown12To14 && !allowModernFallback)
            return false;

        bool known10Hash = HasLayout(component, DecalProjectorHash10);
        parsed = ReadBinaryBody(component, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long remaining = end - bodyStart;
            // Real Unity 2019.4 HDRP 7.7.1 DecalProjector (72B, hash 996BAE7400CE00EE0F2D6A28614C9BC1):
            // m_Version(4), m_Material(12), m_DrawDistance(4), m_FadeScale(4), m_UVScale(8), m_UVBias(8),
            // m_AffectsTransparency(4), m_Offset(12), m_Size(12), m_FadeFactor(4) — omits start/endAngleFade, decalLayerMask, scaleMode.
            if (is7 || (is10 && !known10Hash && remaining == 72))
            {
                RequireBytes(reader, end, 72);
                _ = reader.ReadInt32(); // m_Version
                var matPtr7 = new PPtr<Material>(reader);
                float drawDistance7 = reader.ReadSingle();
                float fadeScale7 = reader.ReadSingle();
                var uvScale7 = new Vec2(reader.ReadSingle(), reader.ReadSingle());
                var uvBias7 = new Vec2(reader.ReadSingle(), reader.ReadSingle());
                bool affectsTransparency7 = ReadAlignedBool(reader, end);
                var offset7 = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                var size7 = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                float fadeFactor7 = reader.ReadSingle();
                return new ParsedDecalProjectorData(
                    matPtr7,
                    drawDistance7,
                    fadeScale7,
                    StartAngleFade: 180f,
                    EndAngleFade: 180f,
                    uvScale7,
                    uvBias7,
                    affectsTransparency7,
                    DecalLayerMask: 1u,
                    ScaleMode: 0,
                    offset7,
                    size7,
                    fadeFactor7);
            }

            if (allowModernFallback)
            {
                if (remaining >= 100 && TryReadModernHdrpDecalAt(reader, bodyStart, end, is17Layout: true, is10Layout: false, hasLeadingVersion: true, out var dec17))
                    return dec17;
                if (remaining >= 88 && TryReadModernHdrpDecalAt(reader, bodyStart, end, is17Layout: false, is10Layout: false, hasLeadingVersion: false, out var dec14))
                    return dec14;
                throw new InvalidDataException("Unrecognized HDRP DecalProjector binary layout.");
            }

            bool hasLeadingVersion10 = is10 && (known10Hash || remaining >= 84);
            RequireBytes(reader, end, is17 ? 100 : (hasLeadingVersion10 ? 84 : (is10 ? 80 : 88)));
            if (is17 || hasLeadingVersion10) _ = reader.ReadInt32(); // m_Version
            var matPtr = new PPtr<Material>(reader);
            float drawDistance = reader.ReadSingle();
            float fadeScale = reader.ReadSingle();
            float startAngleFade = reader.ReadSingle();
            float endAngleFade = reader.ReadSingle();
            var uvScale = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            var uvBias = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            bool affectsTransparency = ReadAlignedBool(reader, end);
            if (is17) SkipBytes(reader, end, 12); // m_TransparentTextureResolution (m_Override, m_UseOverride, m_Level)
            uint decalLayerMask = unchecked((uint)reader.ReadInt32());
            int scaleMode = is10 ? 0 : reader.ReadInt32(); // m_ScaleMode added in HDRP 12
            var offset = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var size = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            float fadeFactor = reader.ReadSingle();
            if (!is17 && !is10 && end - reader.Position >= 4) _ = reader.ReadInt32(); // m_Version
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

        static bool TryReadModernHdrpDecalAt(
            ObjectReader reader,
            long start,
            long end,
            bool is17Layout,
            bool is10Layout,
            bool hasLeadingVersion,
            out ParsedDecalProjectorData result)
        {
            result = default;
            int minBytes = (is17Layout ? 100 : (is10Layout ? 80 : 88)) + (hasLeadingVersion && !is17Layout ? 4 : 0);
            if (end - start < minBytes) return false;
            reader.Position = start;
            if (hasLeadingVersion) _ = reader.ReadInt32();
            var matPtr = new PPtr<Material>(reader);
            if (!IsValidPPtr(reader.assetsFile, matPtr)) return false;
            float drawDistance = reader.ReadSingle();
            float fadeScale = reader.ReadSingle();
            float startAngleFade = reader.ReadSingle();
            float endAngleFade = reader.ReadSingle();
            var uvScale = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            var uvBias = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            if (!TryReadSafeAlignedBool(reader, end, out bool affectsTransparency)) return false;
            if (is17Layout) reader.Position += 12;
            uint decalLayerMask = unchecked((uint)reader.ReadInt32());
            int scaleMode = is10Layout ? 0 : reader.ReadInt32();
            if (scaleMode is < 0 or > 1) return false;
            var offset = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var size = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            float fadeFactor = reader.ReadSingle();
            if (!float.IsFinite(drawDistance) || drawDistance < 0f
                || !float.IsFinite(fadeScale) || !float.IsFinite(startAngleFade) || !float.IsFinite(endAngleFade)
                || !float.IsFinite(uvScale.X) || !float.IsFinite(uvScale.Y)
                || !float.IsFinite(uvBias.X) || !float.IsFinite(uvBias.Y)
                || !float.IsFinite(offset.X) || !float.IsFinite(offset.Y) || !float.IsFinite(offset.Z)
                || !float.IsFinite(size.X) || !float.IsFinite(size.Y) || !float.IsFinite(size.Z)
                || !float.IsFinite(fadeFactor))
            {
                return false;
            }
            result = new ParsedDecalProjectorData(
                matPtr, drawDistance, fadeScale, startAngleFade, endAngleFade,
                uvScale, uvBias, affectsTransparency, decalLayerMask, scaleMode, offset, size, fadeFactor);
            return true;
        }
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
            && ownerFile.assetsManager.TryFindIndexedAssetForReference(ownerFile.originalPath, originalPath, sourceFile, pathId, out int arenaIndex, out _, out _, out var origin))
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

    private readonly record struct HdrpPhysicalCameraExposure(int Iso, float ShutterSpeed, float Aperture);

    private Scene3DPhysicalLens? EnrichPhysicalLensExposure(
        Scene3DPhysicalLens? existingLens,
        GameObject owner,
        HdrpPhysicalCameraExposure? hdPhysical)
    {
        int iso = 0;
        float shutter = 0f;
        float aperture = 0f;
        bool hasExposure = false;

        foreach (var ptr in owner.m_Components)
        {
            if (ptr.m_FileID != 0 || !owner.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info)
                || info.classID != (int)ClassIDType.Camera)
                continue;
            var camObj = ObjectAt<Camera>(owner.assetsFile, ptr.m_PathID);
            if (camObj.HasSerializedPhysicalExposure
                && camObj.m_Iso > 0
                && float.IsFinite(camObj.m_ShutterSpeed) && camObj.m_ShutterSpeed > 0f
                && float.IsFinite(camObj.m_Aperture) && camObj.m_Aperture > 0f)
            {
                iso = camObj.m_Iso;
                shutter = camObj.m_ShutterSpeed;
                aperture = camObj.m_Aperture;
                hasExposure = true;
            }
            break;
        }

        if (!hasExposure && hdPhysical is { } hd
            && hd.Iso > 0
            && float.IsFinite(hd.ShutterSpeed) && hd.ShutterSpeed > 0f
            && float.IsFinite(hd.Aperture) && hd.Aperture > 0f)
        {
            iso = hd.Iso;
            shutter = hd.ShutterSpeed;
            aperture = hd.Aperture;
            hasExposure = true;
        }

        if (!hasExposure)
            return existingLens;

        if (existingLens != null)
        {
            return existingLens with
            {
                Iso = iso,
                ShutterSpeed = shutter,
                Aperture = aperture,
                HasPhysicalExposure = true
            };
        }

        return new Scene3DPhysicalLens(0f, Vec2.Zero, Vec2.Zero, 1)
        {
            Iso = iso,
            ShutterSpeed = shutter,
            Aperture = aperture,
            HasPhysicalExposure = true
        };
    }

    private (IDictionary? Fields, Scene3DHdrpCameraData? CameraData) ReadHdrpCameraData(GameObject camera, Transform transform)
    {
        var (fields, data, _) = ReadHdrpCameraDataWithPhysical(camera, transform);
        return (fields, data);
    }

    private (IDictionary? Fields, Scene3DHdrpCameraData? CameraData, HdrpPhysicalCameraExposure? Physical) ReadHdrpCameraDataWithPhysical(
        GameObject camera,
        Transform transform)
    {
        foreach (var ptr in camera.m_Components)
        {
            if (ptr.m_FileID != 0 || !camera.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info)
                || info.classID != (int)ClassIDType.MonoBehaviour) continue;
            var component = ObjectAt<MonoBehaviour>(camera.assetsFile, ptr.m_PathID);
            if (component.m_Enabled == 0 || component.m_Script.IsNull || Script(component) is not
                { m_ClassName: "HDAdditionalCameraData" } script || !IsHdrpNamespace(script.m_Namespace))
                continue;

            if (TryReadFields(component, script, out var fields) && fields != null)
            {
                var clearMode = fields["clearColorMode"] is int cm && Enum.IsDefined((Scene3DHdrpClearColorMode)cm)
                    ? (Scene3DHdrpClearColorMode)cm
                    : Scene3DHdrpClearColorMode.Sky;
                var bgColor = ReadColorRgba(fields, "backgroundColorHDR", new Vec4(0.025f, 0.07f, 0.19f, 0f));
                bool clearDepth = ReadOptionalFlag(fields, "clearDepth", true);
                uint volumeMask = ReadBitField(fields, "volumeLayerMask", 1u);
                uint probeMask = ReadBitField(fields, "probeLayerMask", uint.MaxValue);
                Vec3? anchorUnity = null;
                if (fields.Contains("volumeAnchorOverride"))
                {
                    var anchorPtr = Pointer<Transform>(fields["volumeAnchorOverride"], camera.assetsFile);
                    anchorUnity = ResolveVolumeAnchorUnity(camera.assetsFile, anchorPtr, transform);
                }
                int aaMode = fields.Contains("antialiasing") && fields["antialiasing"] is int aa ? aa : 0;
                bool dithering = ReadOptionalFlag(fields, "dithering", false);
                bool stopNaNs = ReadOptionalFlag(fields, "stopNaNs", false);
                bool customRenderingSettings = fields.Contains("customRenderingSettings")
                    && ReadOptionalFlag(fields, "customRenderingSettings", false);
                int cameraLitShaderMode = -1;
                if (customRenderingSettings
                    && fields.Contains("m_RenderingPathCustomFrameSettings")
                    && fields["m_RenderingPathCustomFrameSettings"] is IDictionary customFs
                    && customFs.Contains("litShaderMode")
                    && customFs["litShaderMode"] is int lsm
                    && lsm is >= 0 and <= 2)
                {
                    cameraLitShaderMode = lsm;
                }
                HdrpPhysicalCameraExposure? physical = null;
                if (fields.Contains("physicalParameters") && fields["physicalParameters"] is IDictionary pp)
                {
                    int iso = pp.Contains("m_Iso") && pp["m_Iso"] is int i1 ? i1 : (pp.Contains("iso") && pp["iso"] is int i2 ? i2 : 0);
                    float shutter = ReadOptionalFloat(pp, "m_ShutterSpeed", ReadOptionalFloat(pp, "shutterSpeed", 0f));
                    float aperture = ReadOptionalFloat(pp, "m_Aperture", ReadOptionalFloat(pp, "aperture", 0f));
                    if (iso > 0 && shutter > 0f && aperture > 0f)
                        physical = new HdrpPhysicalCameraExposure(iso, shutter, aperture);
                }
                return (fields, new Scene3DHdrpCameraData(
                    clearMode,
                    bgColor,
                    volumeMask,
                    anchorUnity,
                    probeMask,
                    SubsurfaceSampleBudget: 0,
                    SupportedLitShaderMode: 2,
                    Provenance: SettingProvenance.SerializedProven,
                    CameraLitShaderMode: cameraLitShaderMode,
                    CustomRenderingSettings: customRenderingSettings)
                {
                    StopNaNs = stopNaNs,
                    AntialiasingMode = aaMode,
                    Dithering = dithering,
                    ClearDepth = clearDepth
                }, physical);
            }

            bool isCam10 = HasLayout(component, HdrpCameraDataHash10) || IsHdrp10Asset(component);
            bool isCam7To9 = !isCam10 && (HasLayout(component, HdrpCameraDataHash8) || IsLegacyHdrp7To9VolumeAsset(component));
            bool isCam17 = HasLayout(component, HdrpCameraDataHash17) || IsHdrp17Point3OrNewer(component);
            bool isCam12To14 = HasLayout(component, HdrpCameraDataHash14) || HasLayout(component, HdrpCameraDataHash13) || HasLayout(component, HdrpCameraDataHash12)
                || (!isCam7To9 && !isCam10 && !isCam17 && IsHdrp12OrNewer(component));
            if (isCam7To9 || isCam10 || isCam17 || isCam12To14)
            {
                bool knownCam10Hash = HasLayout(component, HdrpCameraDataHash10);
                var (overrideFields, parsed, physical) = ReadBinaryBody(component, (reader, end) =>
                {
                    long bodyStart = reader.Position;
                    long bodySize = end - bodyStart;
                    int versionHeader = 0;
                    bool hasMigrationHeader10 = isCam10 && (knownCam10Hash || (bodySize >= 400 && reader.ReadInt32() is >= 1 and <= 12));
                    reader.Position = bodyStart;
                    if (isCam7To9 || isCam17 || hasMigrationHeader10)
                    {
                        RequireBytes(reader, end, 4 + 4 + 172);
                        versionHeader = reader.ReadInt32(); // m_Version
                        SkipBytes(reader, end, 4 + 172); // m_ObsoleteRenderingPath + m_ObsoleteFrameSettings
                    }
                    RequireBytes(reader, end, 40);
                    int cm = reader.ReadInt32();
                    var clearMode = Enum.IsDefined((Scene3DHdrpClearColorMode)cm)
                        ? (Scene3DHdrpClearColorMode)cm
                        : Scene3DHdrpClearColorMode.Sky;
                    var bgColor = new Vec4(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
                    bool clearDepth = ReadAlignedBool(reader, end);
                    uint volumeMask = reader.ReadUInt32();
                    var anchorPtr = new PPtr<Transform>(reader);
                    uint probeMask = uint.MaxValue;
                    bool customRenderingSettings = false;
                    int cameraLitShaderMode = -1;
                    int aaMode = 0;
                    bool dithering = false;
                    bool stopNaNs = false;
                    HdrpPhysicalCameraExposure? parsedPhysical = null;
                    IDictionary? camOverrideDict = null;
                    bool isCam9 = isCam7To9 && IsHdrp7Or9Asset(component) && versionHeader >= 8;
                    int skipToProbe = isCam9 ? 96 : (isCam7To9 ? 76 : (isCam17 ? 116 : (isCam10 ? 96 : 108)));
                    long afterAnchorPos = reader.Position;
                    if (end - afterAnchorPos >= skipToProbe + 4)
                    {
                        if (skipToProbe >= 16)
                        {
                            int rawAa = reader.ReadInt32();
                            _ = reader.ReadInt32(); // SMAAQuality
                            byte rawDither = reader.ReadByte();
                            reader.AlignStream();
                            byte rawStopNaN = reader.ReadByte();
                            reader.AlignStream();
                            if (rawAa is >= 0 and <= 4 && rawDither <= 1 && rawStopNaN <= 1)
                            {
                                aaMode = rawAa;
                                dithering = rawDither != 0;
                                stopNaNs = rawStopNaN != 0;
                            }
                            // In verified HDRP 14 layout (skipToProbe == 108), physicalParameters sits at +48 after volumeAnchorOverride.
                            if (HasLayout(component, HdrpCameraDataHash14) && skipToProbe == 108)
                            {
                                reader.Position = afterAnchorPos + 48;
                                int iso = reader.ReadInt32();
                                float shutter = reader.ReadSingle();
                                float aperture = reader.ReadSingle();
                                if (iso is > 0 and <= 1_000_000 && float.IsFinite(shutter) && shutter is > 0f and <= 1000f
                                    && float.IsFinite(aperture) && aperture is >= 0.5f and <= 128f)
                                {
                                    parsedPhysical = new HdrpPhysicalCameraExposure(iso, shutter, aperture);
                                }
                            }
                            reader.Position = afterAnchorPos + skipToProbe - 8;
                            customRenderingSettings = ReadAlignedBool(reader, end);
                            SkipBytes(reader, end, 4); // invertFaceCulling
                        }
                        else
                        {
                            SkipBytes(reader, end, skipToProbe);
                        }
                        probeMask = reader.ReadUInt32();

                        // Decode trailing custom FrameSettings + override mask + defaultFrameSettings across verified HDRP layouts.
                        long afterProbePos = reader.Position;
                        long remainingTail = end - afterProbePos;
                        bool isCam14Hash = HasLayout(component, HdrpCameraDataHash14);
                        bool isCam12Or13Hash = HasLayout(component, HdrpCameraDataHash12) || HasLayout(component, HdrpCameraDataHash13);
                        (int FsBytes, int MaskBytes)[] tailSpecs =
                            isCam17 ? [(64, 16)] :
                            isCam14Hash ? [(64, 16)] :
                            isCam12Or13Hash ? [(60, 16), (64, 16)] :
                            isCam10 ? [(56, 16)] :
                            isCam9 ? [(60, 16), (44, 12)] :
                            [(44, 16), (44, 12)];

                        foreach (var (fsBytes, maskBytes) in tailSpecs)
                        {
                            int totalTail = fsBytes + maskBytes + sizeof(int);
                            if (remainingTail < totalTail) continue;
                            // Full camera bodies in HDRP 10 (16B pre-tail) and HDRP 17 (112B pre-tail) place custom FrameSettings at exact end.
                            if (isCam10 && remainingTail != 16 + totalTail) continue;
                            if (isCam17 && remainingTail != 112 + totalTail) continue;
                            if ((isCam12To14 || isCam7To9) && remainingTail != totalTail) continue;

                            reader.Position = end - totalTail;
                            ulong customD1 = reader.ReadUInt64();
                            ulong customD2 = fsBytes >= 16 ? reader.ReadUInt64() : reader.ReadUInt32();
                            reader.Position = end - maskBytes - sizeof(int);
                            ulong mask1 = reader.ReadUInt64();
                            ulong mask2 = maskBytes >= 16 ? reader.ReadUInt64() : reader.ReadUInt32();
                            int defaultFs = reader.ReadInt32();
                            if (defaultFs is >= 0 and <= 2)
                            {
                                camOverrideDict = new Dictionary<string, object>(StringComparer.Ordinal)
                                {
                                    ["defaultFrameSettings"] = defaultFs,
                                    ["customRenderingSettings"] = customRenderingSettings,
                                    ["renderingPathCustomFrameSettingsOverrideMask"] = new Dictionary<string, object>(StringComparer.Ordinal)
                                    {
                                        ["mask"] = new Dictionary<string, object>(StringComparer.Ordinal)
                                        {
                                            ["data1"] = mask1,
                                            ["data2"] = mask2
                                        }
                                    },
                                    ["m_RenderingPathCustomFrameSettings"] = new Dictionary<string, object>(StringComparer.Ordinal)
                                    {
                                        ["bitDatas"] = new Dictionary<string, object>(StringComparer.Ordinal)
                                        {
                                            ["data1"] = customD1,
                                            ["data2"] = customD2
                                        }
                                    }
                                };
                                break;
                            }
                        }
                    }
                    var anchorUnity = ResolveVolumeAnchorUnity(camera.assetsFile, anchorPtr, transform);
                    return (camOverrideDict, new Scene3DHdrpCameraData(
                        clearMode,
                        bgColor,
                        volumeMask,
                        anchorUnity,
                        probeMask,
                        SubsurfaceSampleBudget: 0,
                        SupportedLitShaderMode: 2,
                        Provenance: SettingProvenance.SerializedProven,
                        CameraLitShaderMode: cameraLitShaderMode,
                        CustomRenderingSettings: customRenderingSettings)
                    {
                        StopNaNs = stopNaNs,
                        AntialiasingMode = aaMode,
                        Dithering = dithering,
                        ClearDepth = clearDepth
                    }, parsedPhysical);
                });
                return (overrideFields, parsed, physical);
            }

            return (null, null, null);
        }
        return (null, null, null);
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
                string normalizedFile = Scene3DSceneBuilder.NormalizeSceneFileName(file.fileName);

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
                float sphereBlendDistance = float.IsFinite(hd.SphereBlendLocal) ? MathF.Max(0f, hd.SphereBlendLocal) * maxScale : 0f;
                var boxSize = hd.IsSphere
                    ? new Vec3(sphereRadius * 2f)
                    : new Vec3(
                        float.IsFinite(hd.BoxSizeLocal.X) ? MathF.Abs(hd.BoxSizeLocal.X) * sx : 10f,
                        float.IsFinite(hd.BoxSizeLocal.Y) ? MathF.Abs(hd.BoxSizeLocal.Y) * sy : 10f,
                        float.IsFinite(hd.BoxSizeLocal.Z) ? MathF.Abs(hd.BoxSizeLocal.Z) * sz : 10f);

                var blendPos = new Vec3(
                    SanitizeNonNegative(hd.BoxBlendPosLocal.X) * sx,
                    SanitizeNonNegative(hd.BoxBlendPosLocal.Y) * sy,
                    SanitizeNonNegative(hd.BoxBlendPosLocal.Z) * sz);
                var blendNeg = new Vec3(
                    SanitizeNonNegative(hd.BoxBlendNegLocal.X) * sx,
                    SanitizeNonNegative(hd.BoxBlendNegLocal.Y) * sy,
                    SanitizeNonNegative(hd.BoxBlendNegLocal.Z) * sz);

                float blendDistance = hd.IsSphere
                    ? sphereBlendDistance
                    : (blendPos.X + blendNeg.X + blendPos.Y + blendNeg.Y + blendPos.Z + blendNeg.Z) / 6f;

                int effectiveProxyShape = hd.UseInfluenceAsProxy
                    ? (hd.IsSphere ? 1 : 0)
                    : Math.Clamp(hd.ProxyShape, 0, 2);
                var proxyBoxSize = hd.UseInfluenceAsProxy
                    ? boxSize
                    : new Vec3(
                        float.IsFinite(hd.ProxyBoxSizeLocal.X) ? MathF.Abs(hd.ProxyBoxSizeLocal.X) * sx : boxSize.X,
                        float.IsFinite(hd.ProxyBoxSizeLocal.Y) ? MathF.Abs(hd.ProxyBoxSizeLocal.Y) * sy : boxSize.Y,
                        float.IsFinite(hd.ProxyBoxSizeLocal.Z) ? MathF.Abs(hd.ProxyBoxSizeLocal.Z) * sz : boxSize.Z);
                float proxySphereRadius = hd.UseInfluenceAsProxy
                    ? sphereRadius
                    : (float.IsFinite(hd.ProxySphereRadiusLocal) ? MathF.Max(0f, hd.ProxySphereRadiusLocal) * maxScale : sphereRadius);
                var capturePosProxy = new Vec3(
                    float.IsFinite(hd.CapturePositionProxySpace.X) ? hd.CapturePositionProxySpace.X : 0f,
                    float.IsFinite(hd.CapturePositionProxySpace.Y) ? hd.CapturePositionProxySpace.Y : 0f,
                    float.IsFinite(hd.CapturePositionProxySpace.Z) ? hd.CapturePositionProxySpace.Z : 0f);
                bool boxProjection = effectiveProxyShape == 0;
                float minProjectionDistance = effectiveProxyShape == 2 ? 1e5f : 0f;

                float intensity = float.IsFinite(hd.Multiplier) ? MathF.Max(0f, hd.Multiplier) : 1f;
                float weight = float.IsFinite(hd.Weight) ? Math.Clamp(hd.Weight, 0f, 1f) : 1f;
                var bakedTex = ResolveTextureRef(file, hd.BakedTexture);
                var customTex = ResolveTextureRef(file, hd.CustomTexture);
                bool effectiveActive = IsActive(owner);
                bool hdEnabled = component.m_Enabled != 0 && effectiveActive;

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
                        Importance = hd.Importance ?? existing.Importance,
                        Mode = hd.Mode,
                        IsEnabled = existing.IsEnabled && hdEnabled,
                        BakedTexture = bakedTex,
                        CustomBakedTexture = customTex,
                        LightLayerMask = hd.LightLayerMask,
                        ProbeWeight = weight,
                        IsSphereInfluence = hd.IsSphere,
                        SphereRadius = sphereRadius,
                        IsHdrpProbe = true,
                        ProbeType = hd.Type,
                        BlendDistancePositive = blendPos,
                        BlendDistanceNegative = blendNeg,
                        SphereBlendDistance = sphereBlendDistance,
                        UseInfluenceVolumeAsProxyVolume = hd.UseInfluenceAsProxy,
                        ProxyShape = effectiveProxyShape,
                        ProxyBoxSize = proxyBoxSize,
                        ProxySphereRadius = proxySphereRadius,
                        CapturePositionProxySpace = capturePosProxy,
                        MinProjectionDistance = minProjectionDistance
                    };
                }
                else if (hd.Type == 0)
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
                        Importance: hd.Importance ?? siblingProbe?.m_Importance ?? 1,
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
                        GameObjectPathId = owner.m_PathID,
                        ProbeType = hd.Type,
                        BlendDistancePositive = blendPos,
                        BlendDistanceNegative = blendNeg,
                        SphereBlendDistance = sphereBlendDistance,
                        UseInfluenceVolumeAsProxyVolume = hd.UseInfluenceAsProxy,
                        ProxyShape = effectiveProxyShape,
                        ProxyBoxSize = proxyBoxSize,
                        ProxySphereRadius = proxySphereRadius,
                        CapturePositionProxySpace = capturePosProxy,
                        MinProjectionDistance = minProjectionDistance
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
            int? importance = lighting.Contains("importance") && lighting["importance"] is int imp ? imp : null;
            float multiplier = EffectPreviewAssets.Float(lighting, "multiplier");
            float weight = EffectPreviewAssets.Float(lighting, "weight");
            uint lightLayer = lighting.Contains("lightLayer")
                && TryReadRenderingLayerMask(lighting["lightLayer"], out uint parsedLightLayer)
                ? parsedLightLayer
                : uint.MaxValue;

            var influence = EffectPreviewAssets.Fields(probeSettings, "influence");
            int shape = influence["m_Shape"] is int s ? s : 0;
            var boxSize = ReadVec3(influence, "m_BoxSize", new Vec3(10f, 10f, 10f));
            var blendPos = ReadVec3(influence, "m_BoxBlendDistancePositive", Vec3.Zero);
            var blendNeg = ReadVec3(influence, "m_BoxBlendDistanceNegative", Vec3.Zero);
            float sphereRadius = influence["m_SphereRadius"] is float sr ? sr : 0f;
            float sphereBlend = influence["m_SphereBlendDistance"] is float sb ? sb : 0f;

            int proxyShape = 0;
            var proxyBoxSize = boxSize;
            float proxySphereRadius = sphereRadius;
            if (probeSettings.Contains("proxy") && probeSettings["proxy"] is IDictionary proxy)
            {
                if (proxy.Contains("m_Shape") && proxy["m_Shape"] is int ps)
                    proxyShape = ps;
                proxyBoxSize = ReadVec3(proxy, "m_BoxSize", boxSize);
                if (proxy.Contains("m_SphereRadius") && proxy["m_SphereRadius"] is float psr)
                    proxySphereRadius = psr;
            }
            bool useInfluenceAsProxy = true;
            var capturePosProxy = Vec3.Zero;
            if (probeSettings.Contains("proxySettings") && probeSettings["proxySettings"] is IDictionary proxySettings)
            {
                if (proxySettings.Contains("useInfluenceVolumeAsProxyVolume"))
                    useInfluenceAsProxy = Flag(proxySettings, "useInfluenceVolumeAsProxyVolume");
                capturePosProxy = ReadVec3(proxySettings, "capturePositionProxySpace", Vec3.Zero);
            }

            var bakedPtr = fields.Contains("m_BakedTexture")
                ? Pointer<Texture>(fields["m_BakedTexture"], component.assetsFile)
                : new PPtr<Texture>(0, 0, component.assetsFile);
            var customPtr = fields.Contains("m_CustomTexture")
                ? Pointer<Texture>(fields["m_CustomTexture"], component.assetsFile)
                : new PPtr<Texture>(0, 0, component.assetsFile);

            parsed = new ParsedHdrpReflectionData(
                type, mode, multiplier, weight, lightLayer, shape == 1,
                boxSize, blendPos, blendNeg, sphereRadius, sphereBlend,
                useInfluenceAsProxy, proxyShape, proxyBoxSize, proxySphereRadius, capturePosProxy, importance,
                bakedPtr, customPtr);
            return true;
        }

        bool knownRefl14 = HasLayout(component, HdrpReflectionDataHash14);
        var (ok, decoded) = ReadBinaryBody(component, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            if (bodySize < 848)
                return (false, default(ParsedHdrpReflectionData));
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
            var proxyBoxSize = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()); // +268
            float proxySphereRadius = reader.ReadSingle(); // +280
            reader.Position = bodyStart + 296;
            if (!TryReadSafeAlignedBool(reader, end, out bool useInfluenceAsProxy))
                return (false, default(ParsedHdrpReflectionData));
            var capturePosProxy = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle()); // +300

            reader.Position = bodyStart + 824;
            var bakedPtr = new PPtr<Texture>(reader);
            var customPtr = new PPtr<Texture>(reader);

            if (!knownRefl14)
            {
                if (type is < 0 or > 3 || mode is < 0 or > 3 || shape is < 0 or > 2 || proxyShape is < 0 or > 2
                    || !float.IsFinite(multiplier) || !float.IsFinite(weight)
                    || !float.IsFinite(boxSize.X) || !float.IsFinite(boxSize.Y) || !float.IsFinite(boxSize.Z)
                    || !float.IsFinite(sphereRadius) || !float.IsFinite(sphereBlend)
                    || !IsValidPPtr(reader.assetsFile, bakedPtr) || !IsValidPPtr(reader.assetsFile, customPtr))
                {
                    if (bodySize > 848)
                    {
                        reader.Position = end - 24;
                        bakedPtr = new PPtr<Texture>(reader);
                        customPtr = new PPtr<Texture>(reader);
                    }
                    if (type is < 0 or > 3 || mode is < 0 or > 3 || shape is < 0 or > 2 || proxyShape is < 0 or > 2
                        || !float.IsFinite(multiplier) || !float.IsFinite(weight)
                        || !IsValidPPtr(reader.assetsFile, bakedPtr) || !IsValidPPtr(reader.assetsFile, customPtr))
                    {
                        return (false, default(ParsedHdrpReflectionData));
                    }
                }
            }

            return (true, new ParsedHdrpReflectionData(
                type, mode, multiplier, weight, lightLayer, shape == 1,
                boxSize, blendPos, blendNeg, sphereRadius, sphereBlend,
                useInfluenceAsProxy, proxyShape, proxyBoxSize, proxySphereRadius, capturePosProxy, null,
                bakedPtr, customPtr));
        });
        if (!ok)
            return false;
        parsed = decoded;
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
        try
        {
            fields = Fields(behaviour, script);
            return true;
        }
        catch (Exception ex) when (HasNoTypeTreeSchema(behaviour) && ex is InvalidDataException or AssemblyResolutionException)
        {
            fields = null;
            return false;
        }
    }

    private static bool HasLayout(MonoBehaviour asset, string hash) =>
        asset.serializedType?.m_OldTypeHash is { } bytes && Convert.ToHexString(bytes) == hash;

    private static bool IsHdrp7Or9Asset(MonoBehaviour asset) =>
        asset.assetsFile?.version is { Length: >= 1 } v && v[0] > 0 && v[0] < 2020;

    private static bool IsHdrp8Asset(MonoBehaviour asset) =>
        asset.assetsFile?.version is { Length: >= 2 } v && v[0] == 2020 && v[1] < 2;

    private static bool IsLegacyHdrp7To9VolumeAsset(MonoBehaviour asset) =>
        IsHdrp7Or9Asset(asset) || IsHdrp8Asset(asset);

    private static bool IsHdrp10Asset(MonoBehaviour asset) =>
        asset.assetsFile?.version is { Length: >= 1 } v && v[0] == 2020 && (v.Length < 2 || v[1] >= 2);

    private static bool IsHdrp12OrNewer(MonoBehaviour asset) =>
        asset.assetsFile?.version is { Length: >= 1 } v && v[0] >= 2021;

    private static bool IsHdrp15Asset(MonoBehaviour asset) =>
        asset.assetsFile?.version is { Length: >= 1 } v && v[0] == 2023;

    private static bool IsHdrp17Point3OrNewer(MonoBehaviour asset) =>
        asset.assetsFile?.version is { Length: >= 2 } v && (v[0] > 6000 || (v[0] == 6000 && v[1] >= 3));

    private static bool IsHdrp17Point5OrNewer(MonoBehaviour asset) =>
        asset.assetsFile?.version is { Length: >= 2 } v && (v[0] > 6000 || (v[0] == 6000 && v[1] >= 5));

    private static bool IsHdrp17Point7OrNewer(MonoBehaviour asset) =>
        asset.assetsFile?.version is { Length: >= 2 } v && (v[0] > 6000 || (v[0] == 6000 && v[1] >= 7));

    private static bool IsHdrp18OrNewer(MonoBehaviour asset) =>
        asset.assetsFile?.version is { Length: >= 1 } v && v[0] >= 7000;

    private static int ResolveHdrp17MinorGeneration(MonoBehaviour asset)
    {
        if (IsHdrp17Point7OrNewer(asset)) return 7;
        if (IsHdrp17Point5OrNewer(asset)) return 5;
        if (IsHdrp17Point3OrNewer(asset)) return 3;
        return 0;
    }

    private static bool IsValidPPtr<T>(SerializedFile? file, PPtr<T> ptr, bool checkLocalObject = true) where T : AssetStudio.Object
    {
        int maxFileId = file?.m_Externals?.Count ?? 0;
        if (ptr.m_FileID < 0 || ptr.m_FileID > maxFileId) return false;
        if (ptr.m_FileID != 0 && ptr.m_PathID == 0) return false;
        if (checkLocalObject && ptr.m_FileID == 0 && ptr.m_PathID != 0 && file?.ObjectInfoDic != null
            && !file.ObjectInfoDic.ContainsKey(ptr.m_PathID))
            return false;
        return true;
    }

    private static bool TryReadSafeEnumParam<TEnum>(ObjectReader reader, long end, out TEnum? value) where TEnum : struct, Enum
    {
        value = null;
        if (end - reader.Position < 8 || !TryReadSafeAlignedBool(reader, end, out bool ov))
            return false;
        int raw = reader.ReadInt32();
        var candidate = (TEnum)(object)raw;
        if (!Enum.IsDefined(candidate))
            return false;
        value = ov ? candidate : null;
        return true;
    }

    private static bool TryReadRenderingLayerMask(object? raw, out uint mask)
    {
        switch (raw)
        {
            case int signed:
                mask = unchecked((uint)signed);
                return true;
            case uint unsigned:
                mask = unsigned;
                return true;
            case IDictionary dict:
                if (dict.Contains("m_Bits"))
                {
                    if (dict["m_Bits"] is uint bits) { mask = bits; return true; }
                    if (dict["m_Bits"] is int sbits) { mask = unchecked((uint)sbits); return true; }
                }
                if (dict.Contains("m_Mask"))
                {
                    if (dict["m_Mask"] is int sm) { mask = unchecked((uint)sm); return true; }
                    if (dict["m_Mask"] is uint um) { mask = um; return true; }
                }
                break;
        }
        mask = 0u;
        return false;
    }

    private static T ReadBinaryBody<T>(MonoBehaviour asset, Func<ObjectReader, long, T> read)
    {
        var file = asset.assetsFile;
        if (file?.reader == null)
        {
            throw new InvalidDataException($"Binary reader is unavailable for MonoBehaviour '{asset.m_Name}' (PathID {asset.m_PathID}).");
        }
        using var stream = file.reader.Clone();
        ObjectInfo info;
        if (file.ObjectInfoDic.TryGetValue(asset.m_PathID, out var found))
        {
            info = found;
        }
        else if (asset.reader != null)
        {
            info = new ObjectInfo
            {
                byteStart = asset.reader.byteStart,
                byteSize = asset.byteSize,
                classID = (int)asset.type,
                m_PathID = asset.m_PathID,
                serializedType = asset.serializedType
            };
        }
        else
        {
            throw new InvalidDataException($"Binary object metadata is unavailable for MonoBehaviour '{asset.m_Name}' (PathID {asset.m_PathID}).");
        }
        var reader = new ObjectReader(stream, file, info);
        reader.Reset();
        _ = new MonoBehaviour(reader);
        long end = reader.byteStart + reader.byteSize;
        if (reader.Position > end)
        {
            throw new InvalidDataException($"MonoBehaviour '{asset.m_Name}' (PathID {asset.m_PathID}) header exceeded serialized byte size.");
        }
        return read(reader, end);
    }

    private static Scene3DHdrpSkyBaseOverride ReadSkyBaseOverride(IDictionary fields) => new(
        Rotation: ReadOptionalFloatOverride(fields, "rotation"),
        IntensityMode: ReadEnumOverride<Scene3DHdrpSkyIntensityMode>(fields, "skyIntensityMode"),
        Exposure: ReadOptionalFloatOverride(fields, "exposure"),
        Multiplier: ReadOptionalFloatOverride(fields, "multiplier"),
        UpperHemisphereLuxValue: ReadOptionalFloatOverride(fields, "upperHemisphereLuxValue"),
        DesiredLuxValue: ReadOptionalFloatOverride(fields, "desiredLuxValue"));

    private static Scene3DHdrpSkyBaseOverride ReadBinarySkyBase8(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 108);
        float? rotation = ReadBinaryClampedFloatParam8(reader, end);
        var mode = ReadBinaryEnumParam<Scene3DHdrpSkyIntensityMode>(reader, end);
        float? exposure = ReadBinaryFloatParam(reader, end);
        float? multiplier = ReadBinaryMinFloatParam8(reader, end);
        float? upperLux = ReadBinaryMinFloatParam8(reader, end);
        SkipBytes(reader, end, 16); // upperHemisphereLuxColor (Vector3Parameter)
        float? desiredLux = ReadBinaryFloatParam(reader, end);
        SkipBytes(reader, end, 8 + 12 + 8); // updateMode(8), updatePeriod(MinFloat 12), includeSunInBaking(8)
        return new Scene3DHdrpSkyBaseOverride(rotation, mode, exposure, multiplier, upperLux, desiredLux);
    }

    private static void SkipBinaryString(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, sizeof(int));
        int len = reader.ReadInt32();
        if (len < 0)
            throw new InvalidDataException("Invalid HDRP binary string length.");
        SkipBytes(reader, end, len);
        reader.AlignStream();
    }

    private static float? ReadBinaryMinFloatParam8(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 12);
        bool ov = ReadAlignedBool(reader, end);
        float val = reader.ReadSingle();
        _ = reader.ReadSingle(); // min
        return ov && float.IsFinite(val) ? val : null;
    }

    private static float? ReadBinaryClampedFloatParam8(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 16);
        bool ov = ReadAlignedBool(reader, end);
        float val = reader.ReadSingle();
        _ = reader.ReadSingle(); // min
        _ = reader.ReadSingle(); // max
        return ov && float.IsFinite(val) ? val : null;
    }

    private static int? ReadBinaryClampedIntParam8(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 16);
        bool ov = ReadAlignedBool(reader, end);
        int val = reader.ReadInt32();
        _ = reader.ReadInt32(); // min
        _ = reader.ReadInt32(); // max
        return ov ? val : null;
    }

    private static Vec3? ReadBinaryColorRgbParam8(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 32);
        bool ov = ReadAlignedBool(reader, end);
        float r = reader.ReadSingle();
        float g = reader.ReadSingle();
        float b = reader.ReadSingle();
        _ = reader.ReadSingle(); // a
        SkipBytes(reader, end, 12); // hdr, showAlpha, showEyeDropper (aligned bools)
        return ov && float.IsFinite(r) && float.IsFinite(g) && float.IsFinite(b) ? new Vec3(r, g, b) : null;
    }

    private static Vec3? ReadBinaryColorRgbSrgbToLinearParam8(ObjectReader reader, long end)
    {
        var srgb = ReadBinaryColorRgbParam8(reader, end);
        return srgb is { } c
            ? new Vec3(SrgbToLinearChannel(c.X), SrgbToLinearChannel(c.Y), SrgbToLinearChannel(c.Z))
            : null;
    }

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

    private static bool TryGetParameterOverride(IDictionary fields, string name, out IDictionary? param, out object? value)
    {
        param = null;
        value = null;
        if (!fields.Contains(name) || fields[name] is not IDictionary dict)
            return false;
        string overrideKey = dict.Contains("m_OverrideState") ? "m_OverrideState"
            : dict.Contains("overrideState") ? "overrideState"
            : "m_OverrideState";
        if (!Flag(dict, overrideKey))
            return false;
        param = dict;
        if (dict.Contains("m_Value"))
        {
            value = dict["m_Value"];
            return true;
        }
        if (dict.Contains("value"))
        {
            value = dict["value"];
            return true;
        }
        return false;
    }

    private static float? ReadOptionalFloatOverride(IDictionary fields, string name)
    {
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue))
            return null;
        return rawValue is float value && float.IsFinite(value) ? value : null;
    }

    private static int? ReadOptionalIntOverride(IDictionary fields, string name)
    {
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue))
            return null;
        return rawValue is int value ? value : null;
    }

    private static bool? ReadOptionalBoolOverride(IDictionary fields, string name)
    {
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue))
            return null;
        return rawValue switch
        {
            bool b => b,
            byte bb when bb <= 1 => bb != 0,
            _ => null
        };
    }

    private static Vec2? ReadOptionalVec2Override(IDictionary fields, string name)
    {
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue) || rawValue is not IDictionary vec)
            return null;
        float x = vec["x"] is float fx && float.IsFinite(fx) ? fx : 0f;
        float y = vec["y"] is float fy && float.IsFinite(fy) ? fy : 0f;
        return new Vec2(x, y);
    }

    private static Scene3DHdrpExposureCurvePoint[]? ReadAnimationCurveOverride(IDictionary fields, string name)
    {
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue) || rawValue is not IDictionary curveObj)
            return null;
        if (!curveObj.Contains("m_Curve") || curveObj["m_Curve"] is not IList keys || keys.Count == 0)
            return null;
        var points = new List<Scene3DHdrpExposureCurvePoint>(keys.Count);
        for (int i = 0; i < keys.Count; i++)
        {
            if (keys[i] is not IDictionary kf) continue;
            float t = kf.Contains("time") && kf["time"] is float tf && float.IsFinite(tf) ? tf : 0f;
            float v = kf.Contains("value") && kf["value"] is float vf && float.IsFinite(vf) ? vf : 0f;
            points.Add(new Scene3DHdrpExposureCurvePoint(t, v));
        }
        return points.Count > 0 ? points.ToArray() : null;
    }

    private static Vec3? ReadColorRgbHdrOverride(IDictionary fields, string name)
    {
        if (!TryGetParameterOverride(fields, name, out var param, out var rawValue) || rawValue is not IDictionary color)
            return null;
        bool isHdr = param == null || !param.Contains("hdr") || ReadOptionalFlag(param, "hdr", true);
        float r = color["r"] is float fr && float.IsFinite(fr) ? (isHdr ? fr : SrgbToLinearChannel(fr)) : 0f;
        float g = color["g"] is float fg && float.IsFinite(fg) ? (isHdr ? fg : SrgbToLinearChannel(fg)) : 0f;
        float b = color["b"] is float fb && float.IsFinite(fb) ? (isHdr ? fb : SrgbToLinearChannel(fb)) : 0f;
        return new Vec3(r, g, b);
    }

    private static Vec3? ReadColorRgbSrgbToLinearOverride(IDictionary fields, string name)
    {
        if (!TryGetParameterOverride(fields, name, out var param, out var rawValue) || rawValue is not IDictionary color)
            return null;
        bool isHdr = param != null && param.Contains("hdr") && ReadOptionalFlag(param, "hdr", false);
        float r = color["r"] is float fr && float.IsFinite(fr) ? (isHdr ? fr : SrgbToLinearChannel(fr)) : 0f;
        float g = color["g"] is float fg && float.IsFinite(fg) ? (isHdr ? fg : SrgbToLinearChannel(fg)) : 0f;
        float b = color["b"] is float fb && float.IsFinite(fb) ? (isHdr ? fb : SrgbToLinearChannel(fb)) : 0f;
        return new Vec3(r, g, b);
    }

    private static Vec3 ReadColorRgbDirect(IDictionary fields, string name, Vec3 fallback)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary color)
            return fallback;
        float r = color["r"] is float fr && float.IsFinite(fr) ? fr : fallback.X;
        float g = color["g"] is float fg && float.IsFinite(fg) ? fg : fallback.Y;
        float b = color["b"] is float fb && float.IsFinite(fb) ? fb : fallback.Z;
        return new Vec3(r, g, b);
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

    private static int ReadOptionalInt(IDictionary fields, string name, int fallback)
    {
        if (!fields.Contains(name)) return fallback;
        return fields[name] switch
        {
            int i => i,
            byte b => b,
            sbyte sb => sb,
            short s => s,
            ushort us => us,
            uint ui when ui <= int.MaxValue => (int)ui,
            long l when l >= int.MinValue && l <= int.MaxValue => (int)l,
            float f when float.IsFinite(f) && f >= int.MinValue && f <= int.MaxValue => (int)f,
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
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue))
            return null;
        return TryReadRenderingLayerMask(rawValue, out uint mask) ? mask : null;
    }

    private static TEnum? ReadEnumOverride<TEnum>(IDictionary fields, string name) where TEnum : struct, Enum
    {
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue) || rawValue is not int raw)
            return null;
        var candidate = (TEnum)(object)raw;
        return Enum.IsDefined(candidate) ? candidate : null;
    }

    private static Vec3? ReadColorRgbOverride(IDictionary fields, string name)
    {
        if (!TryGetParameterOverride(fields, name, out _, out var rawValue) || rawValue is not IDictionary color)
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

    private static bool? ReadBinaryBoolParam(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 8);
        bool ov = ReadAlignedBool(reader, end);
        bool val = ReadAlignedBool(reader, end);
        return ov ? val : null;
    }

    private static Vec2? ReadBinaryVec2Param(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 12);
        bool ov = ReadAlignedBool(reader, end);
        float x = reader.ReadSingle();
        float y = reader.ReadSingle();
        return ov && float.IsFinite(x) && float.IsFinite(y) ? new Vec2(x, y) : null;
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

    private static Vec3? ReadBinaryColorRgbSrgbToLinearParam(ObjectReader reader, long end)
    {
        var srgb = ReadBinaryColorRgbParam(reader, end);
        return srgb is { } c
            ? new Vec3(SrgbToLinearChannel(c.X), SrgbToLinearChannel(c.Y), SrgbToLinearChannel(c.Z))
            : null;
    }

    private static Scene3DHdrpExposureCurvePoint[]? ReadBinaryAnimationCurveParam(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 8);
        bool ov = ReadAlignedBool(reader, end); // m_OverrideState
        int keyCount = reader.ReadInt32();
        if (keyCount < 0)
            throw new InvalidDataException("Invalid HDRP AnimationCurveParameter key count.");
        RequireBytes(reader, end, (long)keyCount * 28 + 12);
        Scene3DHdrpExposureCurvePoint[]? points = ov && keyCount > 0 ? new Scene3DHdrpExposureCurvePoint[keyCount] : null;
        for (int i = 0; i < keyCount; i++)
        {
            float time = reader.ReadSingle();
            float value = reader.ReadSingle();
            SkipBytes(reader, end, 20); // inSlope, outSlope, weightedMode, inWeight, outWeight
            if (points != null)
            {
                points[i] = new Scene3DHdrpExposureCurvePoint(
                    float.IsFinite(time) ? time : 0f,
                    float.IsFinite(value) ? value : 0f);
            }
        }
        SkipBytes(reader, end, 12); // m_PreInfinity, m_PostInfinity, m_RotationOrder
        return points;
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

    private IDictionary ReadHdrpLightFields(MonoBehaviour component, MonoScript script)
    {
        if (TryReadFields(component, script, out var fields) && fields != null)
            return fields;
        if (IsHdrp7Or9Asset(component))
            return ReadHdrpLightFieldsBinary7Or9(component);
        if (HasLayout(component, HdAdditionalLightDataHash8) || IsHdrp8Asset(component))
            return ReadHdrpLightFieldsBinary8(component);
        if (HasLayout(component, HdAdditionalLightDataHash12) || HasLayout(component, HdAdditionalLightDataHash13) || HasLayout(component, HdAdditionalLightDataHash14))
            return ReadHdrpLightFieldsBinary12Or14(component);
        if (HasLayout(component, HdAdditionalLightDataHash10) || IsHdrp10Asset(component))
            return ReadHdrpLightFieldsBinary10(component);
        if (HasLayout(component, HdAdditionalLightDataHash17Point5))
            return ReadHdrpLightFieldsBinary17Point3Or5(component, is17Point5: true);
        if (HasLayout(component, HdAdditionalLightDataHash17Point3))
            return ReadHdrpLightFieldsBinary17Point3Or5(component, is17Point5: false);
        if (HasLayout(component, HdAdditionalLightDataHash17))
            return ReadHdrpLightFieldsBinary17(component);
        if (IsHdrp17Point3OrNewer(component))
        {
            bool prefer17Point5 = IsHdrp17Point5OrNewer(component);
            foreach (bool try17Point5 in prefer17Point5 ? new[] { true, false } : new[] { false, true })
            {
                try
                {
                    return ReadHdrpLightFieldsBinary17Point3Or5(component, is17Point5: try17Point5);
                }
                catch (InvalidDataException)
                {
                }
            }
            return ReadHdrpLightFieldsBinary17(component);
        }
        if (IsHdrp15Asset(component) || IsHdrp12OrNewer(component))
        {
            try { return ReadHdrpLightFieldsBinary12Or14(component); }
            catch (InvalidDataException) { }
            try { return ReadHdrpLightFieldsBinary17(component); }
            catch (InvalidDataException) { }
        }
        return Fields(component, script);
    }

    private IDictionary ReadHdrpLightFieldsBinary7Or9(MonoBehaviour component) =>
        ReadBinaryBody(component, static (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            RequireBytes(reader, end, 392);
            int firstWord = reader.ReadInt32();
            bool hasMigrationHeader = firstWord is >= 1 and <= 12;

            // HDRP 9 (2019.4 preview) migrated light layout without 32B legacy prefix (matches HDRP 10 layout):
            if (!hasMigrationHeader)
            {
                reader.Position = bodyStart;
                return ReadHdrpLightFieldsBody10(reader, end);
            }

            // HDRP 9 (m_Version == 11) with 32B migration header + m_SpotIESCutoffPercent + m_VolumetricFadeDistance + m_IESPoint/Spot:
            if (firstWord >= 11 && bodySize >= 460)
            {
                reader.Position = bodyStart + 32;
                return ReadHdrpLightFieldsBody10(reader, end);
            }

            // HDRP 7 (Unity 2019.3-2019.4, m_Version <= 10): same layout as HDRP 8 with 24B or 28B obsolete tail before trailing 12B shapes (408B / 412B minimum).
            reader.Position = bodyStart;
            RequireBytes(reader, end, 408);
            SkipBytes(reader, end, 32); // m_Version + 28B obsolete/legacy header
            float hdIntensity = reader.ReadSingle();
            bool hdEnableSpotReflector = ReadAlignedBool(reader, end);
            float hdLuxAtDistance = reader.ReadSingle();
            float innerSpotPercent = reader.ReadSingle();
            float lightDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricDimmer
            int hdLightUnit = reader.ReadInt32();
            float fadeDistance = reader.ReadSingle();
            bool affectDiffuse = ReadAlignedBool(reader, end);
            bool affectSpecular = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_NonLightmappedOnly
            float shapeWidth = reader.ReadSingle();
            float shapeHeight = reader.ReadSingle();
            float aspectRatio = reader.ReadSingle();
            float shapeRadius = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_SoftnessScale
            bool useCustomSpotCone = ReadAlignedBool(reader, end);
            float customSpotCone = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_MaxSmoothness
            bool applyRangeAtten = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_DisplayAreaLightEmissiveMesh
            int areaCookieFileId = reader.ReadInt32();
            long areaCookiePathId = reader.ReadInt64();
            SkipBytes(reader, end, 8); // m_AreaLightShadowCone, m_UseScreenSpaceShadows
            bool hdInteractsWithSky = ReadAlignedBool(reader, end);
            float angularDiameter = reader.ReadSingle();
            SkipBytes(reader, end, 104); // remaining shadow fields through evsmBlurPasses
            int lightLayersMask = reader.ReadInt32();
            bool linkShadowLayers = ReadAlignedBool(reader, end);
            float shadowNearPlane = reader.ReadSingle();
            SkipBytes(reader, end, 24); // blocker..maxDepthBias
            int shadowResOverride = reader.ReadInt32();
            bool shadowResUseOverride = ReadAlignedBool(reader, end);
            int shadowResLevel = reader.ReadInt32();
            float shadowDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricShadowDimmer
            float shadowFadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 12 + 4); // m_UseContactShadow, m_RayTracedContactShadow
            float tintR = reader.ReadSingle();
            float tintG = reader.ReadSingle();
            float tintB = reader.ReadSingle();
            float tintA = reader.ReadSingle();
            bool penumbraTint = ReadAlignedBool(reader, end);
            float normalBias = reader.ReadSingle();
            float slopeBias = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_ShadowUpdateMode
            float barnDoorAngle = reader.ReadSingle();
            float barnDoorLength = reader.ReadSingle();
            RequireBytes(reader, end, 4);
            int ratioCount = reader.ReadInt32();
            if (ratioCount < 0) throw new InvalidDataException("Invalid HDRP shadow cascade ratio count.");
            SkipBytes(reader, end, (long)ratioCount * 4);
            RequireBytes(reader, end, 4);
            int borderCount = reader.ReadInt32();
            if (borderCount < 0) throw new InvalidDataException("Invalid HDRP shadow cascade border count.");
            SkipBytes(reader, end, (long)borderCount * 4);
            // Trailing obsolete block is 24B in early HDRP 7 and 28B in HDRP 7.3+/8; shape enums occupy the exact final 12B.
            RequireBytes(reader, end, 12);
            if (end - reader.Position <= 64)
                reader.Position = end - 12;
            else
                SkipBytes(reader, end, 28);
            int pointLightHdType = reader.ReadInt32();
            int spotLightShape = reader.ReadInt32();
            int areaLightShape = reader.ReadInt32();

            return BuildHdrpLightFieldDict(
                pointLightHdType, spotLightShape, areaLightShape,
                innerSpotPercent, 100f, lightDimmer, fadeDistance,
                affectDiffuse, affectSpecular, shapeWidth, shapeHeight, aspectRatio, shapeRadius,
                useCustomSpotCone, customSpotCone, applyRangeAtten, areaCookieFileId, areaCookiePathId,
                lightLayersMask, linkShadowLayers, shadowNearPlane,
                shadowResOverride, shadowResUseOverride, shadowResLevel,
                shadowDimmer, shadowFadeDistance, tintR, tintG, tintB, tintA,
                penumbraTint, normalBias, slopeBias, barnDoorAngle, barnDoorLength, angularDiameter,
                hdIntensity, hdEnableSpotReflector, hdLuxAtDistance, hdLightUnit, hdInteractsWithSky);
        });

    private IDictionary ReadHdrpLightFieldsBinary8(MonoBehaviour component) =>
        ReadBinaryBody(component, static (reader, end) =>
        {
            RequireBytes(reader, end, 440);
            SkipBytes(reader, end, 32); // m_Version + 28B obsolete/legacy header
            float hdIntensity = reader.ReadSingle();
            bool hdEnableSpotReflector = ReadAlignedBool(reader, end);
            float hdLuxAtDistance = reader.ReadSingle();
            float innerSpotPercent = reader.ReadSingle();
            float lightDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricDimmer
            int hdLightUnit = reader.ReadInt32();
            float fadeDistance = reader.ReadSingle();
            bool affectDiffuse = ReadAlignedBool(reader, end);
            bool affectSpecular = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_NonLightmappedOnly
            float shapeWidth = reader.ReadSingle();
            float shapeHeight = reader.ReadSingle();
            float aspectRatio = reader.ReadSingle();
            float shapeRadius = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_SoftnessScale
            bool useCustomSpotCone = ReadAlignedBool(reader, end);
            float customSpotCone = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_MaxSmoothness
            bool applyRangeAtten = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_DisplayAreaLightEmissiveMesh
            int areaCookieFileId = reader.ReadInt32();
            long areaCookiePathId = reader.ReadInt64();
            SkipBytes(reader, end, 8); // m_AreaLightShadowCone, m_UseScreenSpaceShadows
            bool hdInteractsWithSky = ReadAlignedBool(reader, end);
            float angularDiameter = reader.ReadSingle();
            SkipBytes(reader, end, 104); // remaining shadow fields through evsmBlurPasses
            int lightLayersMask = reader.ReadInt32();
            bool linkShadowLayers = ReadAlignedBool(reader, end);
            float shadowNearPlane = reader.ReadSingle();
            SkipBytes(reader, end, 24); // blocker..maxDepthBias
            int shadowResOverride = reader.ReadInt32();
            bool shadowResUseOverride = ReadAlignedBool(reader, end);
            int shadowResLevel = reader.ReadInt32();
            float shadowDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricShadowDimmer
            float shadowFadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 12 + 4); // m_UseContactShadow, m_RayTracedContactShadow
            float tintR = reader.ReadSingle();
            float tintG = reader.ReadSingle();
            float tintB = reader.ReadSingle();
            float tintA = reader.ReadSingle();
            bool penumbraTint = ReadAlignedBool(reader, end);
            float normalBias = reader.ReadSingle();
            float slopeBias = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_ShadowUpdateMode
            float barnDoorAngle = reader.ReadSingle();
            float barnDoorLength = reader.ReadSingle();
            RequireBytes(reader, end, 4);
            int ratioCount = reader.ReadInt32();
            if (ratioCount < 0) throw new InvalidDataException("Invalid HDRP shadow cascade ratio count.");
            SkipBytes(reader, end, (long)ratioCount * 4);
            RequireBytes(reader, end, 4);
            int borderCount = reader.ReadInt32();
            if (borderCount < 0) throw new InvalidDataException("Invalid HDRP shadow cascade border count.");
            SkipBytes(reader, end, (long)borderCount * 4);
            SkipBytes(reader, end, 28); // obsolete shadow/lightLayer fields
            RequireBytes(reader, end, 12);
            int pointLightHdType = reader.ReadInt32();
            int spotLightShape = reader.ReadInt32();
            int areaLightShape = reader.ReadInt32();

            return BuildHdrpLightFieldDict(
                pointLightHdType, spotLightShape, areaLightShape,
                innerSpotPercent, 100f, lightDimmer, fadeDistance,
                affectDiffuse, affectSpecular, shapeWidth, shapeHeight, aspectRatio, shapeRadius,
                useCustomSpotCone, customSpotCone, applyRangeAtten, areaCookieFileId, areaCookiePathId,
                lightLayersMask, linkShadowLayers, shadowNearPlane,
                shadowResOverride, shadowResUseOverride, shadowResLevel,
                shadowDimmer, shadowFadeDistance, tintR, tintG, tintB, tintA,
                penumbraTint, normalBias, slopeBias, barnDoorAngle, barnDoorLength, angularDiameter,
                hdIntensity, hdEnableSpotReflector, hdLuxAtDistance, hdLightUnit, hdInteractsWithSky);
        });

    private IDictionary ReadHdrpLightFieldsBinary10(MonoBehaviour component)
    {
        bool knownReal10Hash = HasLayout(component, HdAdditionalLightDataHash10);
        return ReadBinaryBody(component, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            int firstWord = bodySize >= 4 ? reader.ReadInt32() : -1;
            reader.Position = bodyStart;

            // Real Unity 2020.3 (HDRP 10.x) HDAdditionalLightData layout (500B):
            //   0..20: m_Version (4B, 1..12) + 4 obsolete fields (16B)
            //  20..32: m_PointlightHDType, m_SpotLightShape, m_AreaLightShape (12B)
            // 32..412: m_Intensity..m_BarnDoorLength (same body as ReadHdrpLightFieldsBody10)
            if (knownReal10Hash || (firstWord is >= 1 and <= 12 && bodySize >= 412))
            {
                try
                {
                    SkipBytes(reader, end, 20);
                    int pointLightHdType = reader.ReadInt32();
                    int spotLightShape = reader.ReadInt32();
                    int areaLightShape = reader.ReadInt32();
                    return ReadHdrpLightFieldsBody10WithShapes(reader, end, pointLightHdType, spotLightShape, areaLightShape);
                }
                catch (InvalidDataException) when (!knownReal10Hash)
                {
                    reader.Position = bodyStart;
                }
            }

            return ReadHdrpLightFieldsBody10(reader, end);
        });
    }

    private static IDictionary ReadHdrpLightFieldsBody10WithShapes(
        ObjectReader reader,
        long end,
        int pointLightHdType,
        int spotLightShape,
        int areaLightShape)
    {
        RequireBytes(reader, end, 380);
        float hdIntensity = reader.ReadSingle();
        bool hdEnableSpotReflector = ReadAlignedBool(reader, end);
        float hdLuxAtDistance = reader.ReadSingle();
        float innerSpotPercent = reader.ReadSingle();
        float spotIesCutoffPercent = reader.ReadSingle();
        float lightDimmer = reader.ReadSingle();
        SkipBytes(reader, end, 4); // m_VolumetricDimmer
        int hdLightUnit = reader.ReadInt32();
        float fadeDistance = reader.ReadSingle();
        SkipBytes(reader, end, 4); // m_VolumetricFadeDistance
        bool affectDiffuse = ReadAlignedBool(reader, end);
        bool affectSpecular = ReadAlignedBool(reader, end);
        SkipBytes(reader, end, 4); // m_NonLightmappedOnly
        float shapeWidth = reader.ReadSingle();
        float shapeHeight = reader.ReadSingle();
        float aspectRatio = reader.ReadSingle();
        float shapeRadius = reader.ReadSingle();
        SkipBytes(reader, end, 4); // m_SoftnessScale
        bool useCustomSpotCone = ReadAlignedBool(reader, end);
        float customSpotCone = reader.ReadSingle();
        SkipBytes(reader, end, 4); // m_MaxSmoothness
        bool applyRangeAtten = ReadAlignedBool(reader, end);
        SkipBytes(reader, end, 4); // m_DisplayAreaLightEmissiveMesh
        int areaCookieFileId = reader.ReadInt32();
        long areaCookiePathId = reader.ReadInt64();
        SkipBytes(reader, end, 24); // m_IESPoint, m_IESSpot
        SkipBytes(reader, end, 12); // m_IncludeForRayTracing, m_AreaLightShadowCone, m_UseScreenSpaceShadows
        bool hdInteractsWithSky = ReadAlignedBool(reader, end);
        float angularDiameter = reader.ReadSingle();
        SkipBytes(reader, end, 108); // remaining raytracing..evsmBlurPasses
        int lightLayersMask = reader.ReadInt32();
        bool linkShadowLayers = ReadAlignedBool(reader, end);
        float shadowNearPlane = reader.ReadSingle();
        SkipBytes(reader, end, 24); // blocker..maxDepthBias
        int shadowResOverride = reader.ReadInt32();
        bool shadowResUseOverride = ReadAlignedBool(reader, end);
        int shadowResLevel = reader.ReadInt32();
        float shadowDimmer = reader.ReadSingle();
        SkipBytes(reader, end, 4); // m_VolumetricShadowDimmer
        float shadowFadeDistance = reader.ReadSingle();
        SkipBytes(reader, end, 12 + 4); // m_UseContactShadow, m_RayTracedContactShadow
        float tintR = reader.ReadSingle();
        float tintG = reader.ReadSingle();
        float tintB = reader.ReadSingle();
        float tintA = reader.ReadSingle();
        bool penumbraTint = ReadAlignedBool(reader, end);
        float normalBias = reader.ReadSingle();
        float slopeBias = reader.ReadSingle();
        SkipBytes(reader, end, 20); // m_ShadowUpdateMode..m_CachedShadowAngularThreshold
        float barnDoorAngle = reader.ReadSingle();
        float barnDoorLength = reader.ReadSingle();

        return BuildHdrpLightFieldDict(
            pointLightHdType, spotLightShape, areaLightShape,
            innerSpotPercent, spotIesCutoffPercent, lightDimmer, fadeDistance,
            affectDiffuse, affectSpecular, shapeWidth, shapeHeight, aspectRatio, shapeRadius,
            useCustomSpotCone, customSpotCone, applyRangeAtten, areaCookieFileId, areaCookiePathId,
            lightLayersMask, linkShadowLayers, shadowNearPlane,
            shadowResOverride, shadowResUseOverride, shadowResLevel,
            shadowDimmer, shadowFadeDistance, tintR, tintG, tintB, tintA,
            penumbraTint, normalBias, slopeBias, barnDoorAngle, barnDoorLength, angularDiameter,
            hdIntensity, hdEnableSpotReflector, hdLuxAtDistance, hdLightUnit, hdInteractsWithSky);
    }

    private static IDictionary ReadHdrpLightFieldsBody10(ObjectReader reader, long end)
    {
            RequireBytes(reader, end, 392);
            float hdIntensity = reader.ReadSingle();
            bool hdEnableSpotReflector = ReadAlignedBool(reader, end);
            float hdLuxAtDistance = reader.ReadSingle();
            float innerSpotPercent = reader.ReadSingle();
            float spotIesCutoffPercent = reader.ReadSingle();
            float lightDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricDimmer
            int hdLightUnit = reader.ReadInt32();
            float fadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricFadeDistance
            bool affectDiffuse = ReadAlignedBool(reader, end);
            bool affectSpecular = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_NonLightmappedOnly
            float shapeWidth = reader.ReadSingle();
            float shapeHeight = reader.ReadSingle();
            float aspectRatio = reader.ReadSingle();
            float shapeRadius = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_SoftnessScale
            bool useCustomSpotCone = ReadAlignedBool(reader, end);
            float customSpotCone = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_MaxSmoothness
            bool applyRangeAtten = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_DisplayAreaLightEmissiveMesh
            int areaCookieFileId = reader.ReadInt32();
            long areaCookiePathId = reader.ReadInt64();
            SkipBytes(reader, end, 24); // m_IESPoint, m_IESSpot
            SkipBytes(reader, end, 12); // m_IncludeForRayTracing, m_AreaLightShadowCone, m_UseScreenSpaceShadows
            bool hdInteractsWithSky = ReadAlignedBool(reader, end);
            float angularDiameter = reader.ReadSingle();
            SkipBytes(reader, end, 108); // remaining raytracing..evsmBlurPasses
            int lightLayersMask = reader.ReadInt32();
            bool linkShadowLayers = ReadAlignedBool(reader, end);
            float shadowNearPlane = reader.ReadSingle();
            SkipBytes(reader, end, 24); // blocker..maxDepthBias
            int shadowResOverride = reader.ReadInt32();
            bool shadowResUseOverride = ReadAlignedBool(reader, end);
            int shadowResLevel = reader.ReadInt32();
            float shadowDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricShadowDimmer
            float shadowFadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 12 + 4); // m_UseContactShadow, m_RayTracedContactShadow
            float tintR = reader.ReadSingle();
            float tintG = reader.ReadSingle();
            float tintB = reader.ReadSingle();
            float tintA = reader.ReadSingle();
            bool penumbraTint = ReadAlignedBool(reader, end);
            float normalBias = reader.ReadSingle();
            float slopeBias = reader.ReadSingle();
            SkipBytes(reader, end, 20); // m_ShadowUpdateMode..m_CachedShadowAngularThreshold
            float barnDoorAngle = reader.ReadSingle();
            float barnDoorLength = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_preserveCachedShadow (no m_OnDemandShadowRenderOnPlacement in HDRP 10)
            RequireBytes(reader, end, 4);
            int ratioCount = reader.ReadInt32();
            if (ratioCount < 0) throw new InvalidDataException("Invalid HDRP shadow cascade ratio count.");
            SkipBytes(reader, end, (long)ratioCount * 4);
            RequireBytes(reader, end, 4);
            int borderCount = reader.ReadInt32();
            if (borderCount < 0) throw new InvalidDataException("Invalid HDRP shadow cascade border count.");
            SkipBytes(reader, end, (long)borderCount * 4);
            SkipBytes(reader, end, 36 + 24); // m_ShadowAlgorithm..m_ObsoleteContactShadows (incl. m_LightLayers in HDRP 10)
            RequireBytes(reader, end, 12);
            int pointLightHdType = reader.ReadInt32();
            int spotLightShape = reader.ReadInt32();
            int areaLightShape = reader.ReadInt32();

            return BuildHdrpLightFieldDict(
                pointLightHdType, spotLightShape, areaLightShape,
                innerSpotPercent, spotIesCutoffPercent, lightDimmer, fadeDistance,
                affectDiffuse, affectSpecular, shapeWidth, shapeHeight, aspectRatio, shapeRadius,
                useCustomSpotCone, customSpotCone, applyRangeAtten, areaCookieFileId, areaCookiePathId,
                lightLayersMask, linkShadowLayers, shadowNearPlane,
                shadowResOverride, shadowResUseOverride, shadowResLevel,
                shadowDimmer, shadowFadeDistance, tintR, tintG, tintB, tintA,
                penumbraTint, normalBias, slopeBias, barnDoorAngle, barnDoorLength, angularDiameter,
                hdIntensity, hdEnableSpotReflector, hdLuxAtDistance, hdLightUnit, hdInteractsWithSky);
    }

    private IDictionary ReadHdrpLightFieldsBinary17Point3Or5(MonoBehaviour component, bool is17Point5) =>
        ReadBinaryBody(component, (reader, end) =>
        {
            // HDRP 17.3 (6000.3) moved m_InnerSpotPercent, m_ShapeWidth, m_ShapeHeight, m_AspectRatio into Deprecated.cs (ahead of Migration.cs).
            // HDRP 17.5 (6000.5) also moved m_ShapeRadius into Deprecated.cs and removed m_LightShadowRadius (-4B in raytracing block).
            RequireBytes(reader, end, is17Point5 ? 516 : 520);
            int pointLightHdType = reader.ReadInt32();
            int spotLightShape = reader.ReadInt32();
            int areaLightShape = reader.ReadInt32();
            bool hdEnableSpotReflector = ReadAlignedBool(reader, end);
            int hdLightUnit = reader.ReadInt32();
            float hdLuxAtDistance = reader.ReadSingle();
            float hdIntensity = reader.ReadSingle();
            float innerSpotPercent = reader.ReadSingle();
            float shapeWidth = reader.ReadSingle();
            float shapeHeight = reader.ReadSingle();
            float aspectRatio = reader.ReadSingle();
            float shapeRadius = is17Point5 ? reader.ReadSingle() : -1f;
            SkipBytes(reader, end, 20); // Migration.cs: m_Version..m_ObsoleteContactShadows
            float spotIesCutoffPercent = reader.ReadSingle();
            float lightDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricDimmer
            float fadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricFadeDistance
            bool affectDiffuse = ReadAlignedBool(reader, end);
            bool affectSpecular = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_NonLightmappedOnly
            if (!is17Point5) shapeRadius = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_SoftnessScale
            bool useCustomSpotCone = ReadAlignedBool(reader, end);
            float customSpotCone = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_MaxSmoothness
            bool applyRangeAtten = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_DisplayAreaLightEmissiveMesh
            int areaCookieFileId = reader.ReadInt32();
            long areaCookiePathId = reader.ReadInt64();
            SkipBytes(reader, end, 24); // m_IESPoint, m_IESSpot
            SkipBytes(reader, end, 16); // m_IncludeForRayTracing, m_IncludeForPathTracing, m_AreaLightShadowCone, m_UseScreenSpaceShadows
            bool hdInteractsWithSky = ReadAlignedBool(reader, end);
            float angularDiameter = reader.ReadSingle();
            SkipBytes(reader, end, is17Point5 ? 168 : 172); // remaining raytracing..evsmBlurPasses (-4B in 6000.5 without m_LightShadowRadius)
            int lightLayersMask = reader.ReadInt32();
            bool linkShadowLayers = ReadAlignedBool(reader, end);
            float shadowNearPlane = reader.ReadSingle();
            SkipBytes(reader, end, 56); // blocker..maxDepthBias (incl. 8 DirLightPCSS fields)
            int shadowResOverride = reader.ReadInt32();
            bool shadowResUseOverride = ReadAlignedBool(reader, end);
            int shadowResLevel = reader.ReadInt32();
            float shadowDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricShadowDimmer
            float shadowFadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 12 + 4); // m_UseContactShadow, m_RayTracedContactShadow
            float tintR = reader.ReadSingle();
            float tintG = reader.ReadSingle();
            float tintB = reader.ReadSingle();
            float tintA = reader.ReadSingle();
            bool penumbraTint = ReadAlignedBool(reader, end);
            float normalBias = reader.ReadSingle();
            float slopeBias = reader.ReadSingle();
            SkipBytes(reader, end, 20); // m_ShadowUpdateMode..m_CachedShadowAngularThreshold
            float barnDoorAngle = reader.ReadSingle();
            float barnDoorLength = reader.ReadSingle();

            return BuildHdrpLightFieldDict(
                pointLightHdType, spotLightShape, areaLightShape,
                innerSpotPercent, spotIesCutoffPercent, lightDimmer, fadeDistance,
                affectDiffuse, affectSpecular, shapeWidth, shapeHeight, aspectRatio, shapeRadius,
                useCustomSpotCone, customSpotCone, applyRangeAtten, areaCookieFileId, areaCookiePathId,
                lightLayersMask, linkShadowLayers, shadowNearPlane,
                shadowResOverride, shadowResUseOverride, shadowResLevel,
                shadowDimmer, shadowFadeDistance, tintR, tintG, tintB, tintA,
                penumbraTint, normalBias, slopeBias, barnDoorAngle, barnDoorLength, angularDiameter,
                hdIntensity, hdEnableSpotReflector, hdLuxAtDistance, hdLightUnit, hdInteractsWithSky);
        });

    private IDictionary ReadHdrpLightFieldsBinary12Or14(MonoBehaviour component) =>
        ReadBinaryBody(component, static (reader, end) =>
        {
            RequireBytes(reader, end, 396);
            float hdIntensity = reader.ReadSingle();
            bool hdEnableSpotReflector = ReadAlignedBool(reader, end);
            float hdLuxAtDistance = reader.ReadSingle();
            float innerSpotPercent = reader.ReadSingle();
            float spotIesCutoffPercent = reader.ReadSingle();
            float lightDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricDimmer
            int hdLightUnit = reader.ReadInt32();
            float fadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricFadeDistance
            bool affectDiffuse = ReadAlignedBool(reader, end);
            bool affectSpecular = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_NonLightmappedOnly
            float shapeWidth = reader.ReadSingle();
            float shapeHeight = reader.ReadSingle();
            float aspectRatio = reader.ReadSingle();
            float shapeRadius = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_SoftnessScale
            bool useCustomSpotCone = ReadAlignedBool(reader, end);
            float customSpotCone = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_MaxSmoothness
            bool applyRangeAtten = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_DisplayAreaLightEmissiveMesh
            int areaCookieFileId = reader.ReadInt32();
            long areaCookiePathId = reader.ReadInt64();
            SkipBytes(reader, end, 24); // m_IESPoint, m_IESSpot
            SkipBytes(reader, end, 12); // m_IncludeForRayTracing, m_AreaLightShadowCone, m_UseScreenSpaceShadows
            bool hdInteractsWithSky = ReadAlignedBool(reader, end);
            float angularDiameter = reader.ReadSingle();
            SkipBytes(reader, end, 108); // remaining raytracing..evsmBlurPasses
            int lightLayersMask = reader.ReadInt32();
            bool linkShadowLayers = ReadAlignedBool(reader, end);
            float shadowNearPlane = reader.ReadSingle();
            SkipBytes(reader, end, 24); // blocker..maxDepthBias
            int shadowResOverride = reader.ReadInt32();
            bool shadowResUseOverride = ReadAlignedBool(reader, end);
            int shadowResLevel = reader.ReadInt32();
            float shadowDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricShadowDimmer
            float shadowFadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 12 + 4); // m_UseContactShadow, m_RayTracedContactShadow
            float tintR = reader.ReadSingle();
            float tintG = reader.ReadSingle();
            float tintB = reader.ReadSingle();
            float tintA = reader.ReadSingle();
            bool penumbraTint = ReadAlignedBool(reader, end);
            float normalBias = reader.ReadSingle();
            float slopeBias = reader.ReadSingle();
            SkipBytes(reader, end, 20); // m_ShadowUpdateMode..m_CachedShadowAngularThreshold
            float barnDoorAngle = reader.ReadSingle();
            float barnDoorLength = reader.ReadSingle();
            SkipBytes(reader, end, 8); // m_preserveCachedShadow, m_OnDemandShadowRenderOnPlacement
            RequireBytes(reader, end, 4);
            int ratioCount = reader.ReadInt32();
            if (ratioCount < 0) throw new InvalidDataException("Invalid HDRP shadow cascade ratio count.");
            SkipBytes(reader, end, (long)ratioCount * 4);
            RequireBytes(reader, end, 4);
            int borderCount = reader.ReadInt32();
            if (borderCount < 0) throw new InvalidDataException("Invalid HDRP shadow cascade border count.");
            SkipBytes(reader, end, (long)borderCount * 4);
            SkipBytes(reader, end, 36 + 20); // m_ShadowAlgorithm..m_ObsoleteContactShadows
            RequireBytes(reader, end, 12);
            int pointLightHdType = reader.ReadInt32();
            int spotLightShape = reader.ReadInt32();
            int areaLightShape = reader.ReadInt32();

            return BuildHdrpLightFieldDict(
                pointLightHdType, spotLightShape, areaLightShape,
                innerSpotPercent, spotIesCutoffPercent, lightDimmer, fadeDistance,
                affectDiffuse, affectSpecular, shapeWidth, shapeHeight, aspectRatio, shapeRadius,
                useCustomSpotCone, customSpotCone, applyRangeAtten, areaCookieFileId, areaCookiePathId,
                lightLayersMask, linkShadowLayers, shadowNearPlane,
                shadowResOverride, shadowResUseOverride, shadowResLevel,
                shadowDimmer, shadowFadeDistance, tintR, tintG, tintB, tintA,
                penumbraTint, normalBias, slopeBias, barnDoorAngle, barnDoorLength, angularDiameter,
                hdIntensity, hdEnableSpotReflector, hdLuxAtDistance, hdLightUnit, hdInteractsWithSky);
        });

    private IDictionary ReadHdrpLightFieldsBinary17(MonoBehaviour component) =>
        ReadBinaryBody(component, static (reader, end) =>
        {
            RequireBytes(reader, end, 528);
            int pointLightHdType = reader.ReadInt32();
            int spotLightShape = reader.ReadInt32();
            int areaLightShape = reader.ReadInt32();
            bool hdEnableSpotReflector = ReadAlignedBool(reader, end);
            int hdLightUnit = reader.ReadInt32();
            float hdLuxAtDistance = reader.ReadSingle();
            float hdIntensity = reader.ReadSingle();
            SkipBytes(reader, end, 20); // Migration.cs: m_Version..m_ObsoleteContactShadows
            float innerSpotPercent = reader.ReadSingle();
            float spotIesCutoffPercent = reader.ReadSingle();
            float lightDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricDimmer
            float fadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricFadeDistance
            bool affectDiffuse = ReadAlignedBool(reader, end);
            bool affectSpecular = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_NonLightmappedOnly
            float shapeWidth = reader.ReadSingle();
            float shapeHeight = reader.ReadSingle();
            float aspectRatio = reader.ReadSingle();
            float shapeRadius = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_SoftnessScale
            bool useCustomSpotCone = ReadAlignedBool(reader, end);
            float customSpotCone = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_MaxSmoothness
            bool applyRangeAtten = ReadAlignedBool(reader, end);
            SkipBytes(reader, end, 4); // m_DisplayAreaLightEmissiveMesh
            int areaCookieFileId = reader.ReadInt32();
            long areaCookiePathId = reader.ReadInt64();
            SkipBytes(reader, end, 24); // m_IESPoint, m_IESSpot
            SkipBytes(reader, end, 16); // m_IncludeForRayTracing, m_IncludeForPathTracing, m_AreaLightShadowCone, m_UseScreenSpaceShadows
            bool hdInteractsWithSky = ReadAlignedBool(reader, end);
            float angularDiameter = reader.ReadSingle();
            SkipBytes(reader, end, 172); // remaining raytracing..evsmBlurPasses
            int lightLayersMask = reader.ReadInt32();
            bool linkShadowLayers = ReadAlignedBool(reader, end);
            float shadowNearPlane = reader.ReadSingle();
            SkipBytes(reader, end, 56); // blocker..maxDepthBias (incl. 8 DirLightPCSS fields)
            int shadowResOverride = reader.ReadInt32();
            bool shadowResUseOverride = ReadAlignedBool(reader, end);
            int shadowResLevel = reader.ReadInt32();
            float shadowDimmer = reader.ReadSingle();
            SkipBytes(reader, end, 4); // m_VolumetricShadowDimmer
            float shadowFadeDistance = reader.ReadSingle();
            SkipBytes(reader, end, 12 + 4); // m_UseContactShadow, m_RayTracedContactShadow
            float tintR = reader.ReadSingle();
            float tintG = reader.ReadSingle();
            float tintB = reader.ReadSingle();
            float tintA = reader.ReadSingle();
            bool penumbraTint = ReadAlignedBool(reader, end);
            float normalBias = reader.ReadSingle();
            float slopeBias = reader.ReadSingle();
            SkipBytes(reader, end, 20); // m_ShadowUpdateMode..m_CachedShadowAngularThreshold
            float barnDoorAngle = reader.ReadSingle();
            float barnDoorLength = reader.ReadSingle();

            return BuildHdrpLightFieldDict(
                pointLightHdType, spotLightShape, areaLightShape,
                innerSpotPercent, spotIesCutoffPercent, lightDimmer, fadeDistance,
                affectDiffuse, affectSpecular, shapeWidth, shapeHeight, aspectRatio, shapeRadius,
                useCustomSpotCone, customSpotCone, applyRangeAtten, areaCookieFileId, areaCookiePathId,
                lightLayersMask, linkShadowLayers, shadowNearPlane,
                shadowResOverride, shadowResUseOverride, shadowResLevel,
                shadowDimmer, shadowFadeDistance, tintR, tintG, tintB, tintA,
                penumbraTint, normalBias, slopeBias, barnDoorAngle, barnDoorLength, angularDiameter,
                hdIntensity, hdEnableSpotReflector, hdLuxAtDistance, hdLightUnit, hdInteractsWithSky);
        });

    private static IDictionary BuildHdrpLightFieldDict(
        int pointLightHdType, int spotLightShape, int areaLightShape,
        float innerSpotPercent, float spotIesCutoffPercent, float lightDimmer, float fadeDistance,
        bool affectDiffuse, bool affectSpecular, float shapeWidth, float shapeHeight, float aspectRatio, float shapeRadius,
        bool useCustomSpotCone, float customSpotCone, bool applyRangeAtten, int areaCookieFileId, long areaCookiePathId,
        int lightLayersMask, bool linkShadowLayers, float shadowNearPlane,
        int shadowResOverride, bool shadowResUseOverride, int shadowResLevel,
        float shadowDimmer, float shadowFadeDistance, float tintR, float tintG, float tintB, float tintA,
        bool penumbraTint, float normalBias, float slopeBias, float barnDoorAngle, float barnDoorLength,
        float angularDiameter,
        float hdIntensity = -1f,
        bool hdEnableSpotReflector = false,
        float hdLuxAtDistance = 1f,
        int hdLightUnit = -1,
        bool hdInteractsWithSky = true) =>
        new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["m_PointlightHDType"] = pointLightHdType,
            ["m_SpotLightShape"] = spotLightShape,
            ["m_AreaLightShape"] = areaLightShape,
            ["m_Intensity"] = hdIntensity,
            ["m_EnableSpotReflector"] = hdEnableSpotReflector,
            ["m_LuxAtDistance"] = hdLuxAtDistance,
            ["m_LightUnit"] = hdLightUnit,
            ["m_InteractsWithSky"] = hdInteractsWithSky,
            ["m_InnerSpotPercent"] = innerSpotPercent,
            ["m_SpotIESCutoffPercent"] = spotIesCutoffPercent,
            ["m_LightDimmer"] = lightDimmer,
            ["m_FadeDistance"] = fadeDistance,
            ["m_AffectDiffuse"] = affectDiffuse,
            ["m_AffectSpecular"] = affectSpecular,
            ["m_ShapeWidth"] = shapeWidth,
            ["m_ShapeHeight"] = shapeHeight,
            ["m_AspectRatio"] = aspectRatio,
            ["m_ShapeRadius"] = shapeRadius,
            ["m_UseCustomSpotLightShadowCone"] = useCustomSpotCone,
            ["m_CustomSpotLightShadowCone"] = customSpotCone,
            ["m_ApplyRangeAttenuation"] = applyRangeAtten,
            ["m_AreaLightCookie"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["m_FileID"] = areaCookieFileId,
                ["m_PathID"] = areaCookiePathId
            },
            ["m_LightlayersMask"] = lightLayersMask,
            ["m_LinkShadowLayers"] = linkShadowLayers,
            ["m_ShadowNearPlane"] = shadowNearPlane,
            ["m_ShadowResolution"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["m_Override"] = shadowResOverride,
                ["m_UseOverride"] = shadowResUseOverride,
                ["m_Level"] = shadowResLevel
            },
            ["m_ShadowDimmer"] = shadowDimmer,
            ["m_ShadowFadeDistance"] = shadowFadeDistance,
            ["m_ShadowTint"] = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["r"] = tintR,
                ["g"] = tintG,
                ["b"] = tintB,
                ["a"] = tintA
            },
            ["m_PenumbraTint"] = penumbraTint,
            ["m_NormalBias"] = normalBias,
            ["m_SlopeBias"] = slopeBias,
            ["m_BarnDoorAngle"] = barnDoorAngle,
            ["m_BarnDoorLength"] = barnDoorLength,
            ["m_AngularDiameter"] = angularDiameter
        };

    internal static Scene3DLightInfo ReadHdrpLight(
        Scene3DLightInfo light,
        IDictionary fields,
        Scene3DHdrpFrameSettings frame = default,
        Vec3? rightLH = null,
        Vec3? upLH = null,
        Scene3DAssetRef? lightCookieRef = null,
        Func<PPtr<Texture>, Scene3DAssetRef>? resolveAreaCookie = null,
        SerializedFile? componentFile = null,
        float? directionalCookieWidth = null,
        float? directionalCookieHeight = null,
        Vec2? lightAreaSize = null,
        float? lightShapeRadius = null)
    {
        uint layers = Flag(fields, "m_LinkShadowLayers") ? light.RenderingLayerMask :
            (fields.Contains("m_LightlayersMask") && TryReadRenderingLayerMask(fields["m_LightlayersMask"], out uint parsedLayers)
                ? parsedLayers
                : throw new InvalidDataException("Invalid HDRP light layer mask."));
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

        int pointLightHdType = fields.Contains("m_PointlightHDType") && fields["m_PointlightHDType"] is int pt ? pt : 0;
        int spotShape = fields.Contains("m_SpotLightShape") && fields["m_SpotLightShape"] is int ss ? ss : 0;
        int areaShape = fields.Contains("m_AreaLightShape") && fields["m_AreaLightShape"] is int aShape ? aShape : 0;

        int kindInt = (int)light.Kind;
        int gpuLightType;
        switch (kindInt)
        {
            case 1: // Directional
                gpuLightType = 0;
                break;
            case 5: // Unity 6 Pyramid
                gpuLightType = 3;
                spotShape = 1;
                break;
            case 6: // Unity 6 Box
                gpuLightType = 4;
                spotShape = 2;
                break;
            case 7: // Unity 6 Tube
                gpuLightType = 5;
                break;
            case 4: // Disc
                gpuLightType = 7;
                break;
            case 3: // Area / Unity 6 Rectangle
                gpuLightType = areaShape switch { 1 => 5, 2 => 7, _ => 6 };
                break;
            case 0: // Spot
                gpuLightType = spotShape switch { 1 => 3, 2 => 4, _ => 2 };
                break;
            case 2: // Point (or HDRP 10/12/14 realtime Area Rect/Tube stored on Light.m_Type == Point!)
                gpuLightType = pointLightHdType == 1
                    ? areaShape switch { 1 => 5, 2 => 7, _ => 6 }
                    : 1;
                break;
            default:
                gpuLightType = 1;
                break;
        }

        // HDRP 17.3 (Unity 6000.3) migrated m_ShapeWidth/m_ShapeHeight/m_AspectRatio/m_InnerSpotPercent to native Light
        // and sets the deprecated HDAdditionalLightData fields to -1.0f; HDRP 17.5 (6000.5) also migrated m_ShapeRadius.
        bool isDisc = gpuLightType == 7;
        float rawShapeRadius = ReadOptionalFloat(fields, "m_ShapeRadius", -1f);
        float shapeRadius = rawShapeRadius >= 0f
            ? rawShapeRadius
            : (lightShapeRadius is >= 0f
                ? lightShapeRadius.Value
                : (isDisc && lightAreaSize is { X: > 0f } discRadius ? discRadius.X : 0.025f));

        float rawShapeWidth = ReadOptionalFloat(fields, "m_ShapeWidth", -1f);
        float rawShapeHeight = ReadOptionalFloat(fields, "m_ShapeHeight", -1f);
        float shapeWidth = isDisc
            ? (shapeRadius > 0f ? shapeRadius * 2f : (rawShapeWidth >= 0f ? rawShapeWidth : 0.5f))
            : (rawShapeWidth >= 0f
                ? rawShapeWidth
                : (lightAreaSize is { X: > 0f } areaW ? areaW.X : 0.5f));
        float shapeHeight = isDisc
            ? (shapeRadius > 0f ? shapeRadius * 2f : (rawShapeHeight >= 0f ? rawShapeHeight : 0.5f))
            : (rawShapeHeight >= 0f
                ? rawShapeHeight
                : (lightAreaSize is { Y: > 0f } areaH ? areaH.Y : 0.5f));
        if (gpuLightType == 0)
        {
            if (directionalCookieWidth is > 0f) shapeWidth = directionalCookieWidth.Value;
            if (directionalCookieHeight is > 0f) shapeHeight = directionalCookieHeight.Value;
        }

        float rawAspect = ReadOptionalFloat(fields, "m_AspectRatio", -1f);
        float aspectRatio;
        if (rawAspect > 0f)
        {
            aspectRatio = MathF.Max(1e-3f, rawAspect);
        }
        else if (gpuLightType == 3 && light.SpotAngle > 1e-3f && light.InnerSpotAngle > 1e-3f)
        {
            float denom = MathF.Tan(light.SpotAngle * MathF.PI / 360f);
            float derived = denom > 1e-5f ? MathF.Tan(light.InnerSpotAngle * MathF.PI / 360f) / denom : 1f;
            aspectRatio = float.IsFinite(derived) && derived > 1e-3f ? derived : 1f;
        }
        else
        {
            aspectRatio = 1f;
        }

        float rawInnerSpotPercent = ReadOptionalFloat(fields, "m_InnerSpotPercent", -1f);
        float innerSpotAngle = rawInnerSpotPercent >= 0f
            ? light.SpotAngle * rawInnerSpotPercent * 0.01f
            : light.InnerSpotAngle;

        float barnDoorAngle = Math.Clamp(ReadOptionalFloat(fields, "m_BarnDoorAngle", 90f), 0f, 90f);
        float barnDoorLength = MathF.Max(0f, ReadOptionalFloat(fields, "m_BarnDoorLength", 0.05f));
        float spotIesCutoffPercent = Math.Clamp(ReadOptionalFloat(fields, "m_SpotIESCutoffPercent", 100f), 1f, 100f);
        float angularDiameter = fields.Contains("m_AngularDiameter")
            ? EffectPreviewAssets.Float(fields, "m_AngularDiameter")
            : Scene3DHdrpLight.DefaultAngularDiameter;
        if (!float.IsFinite(angularDiameter) || angularDiameter is < 0f or > 90f)
            throw new InvalidDataException("HDRP angular diameter must be between 0 and 90 degrees.");

        var areaCookieRef = Scene3DAssetRef.Empty;
        if (resolveAreaCookie != null && componentFile != null
            && fields.Contains("m_AreaLightCookie") && fields["m_AreaLightCookie"] is IDictionary)
        {
            var areaCookiePtr = Pointer<Texture>(fields["m_AreaLightCookie"], componentFile);
            if (!areaCookiePtr.IsNull)
                areaCookieRef = resolveAreaCookie(areaCookiePtr);
        }

        var directCookieRef = lightCookieRef ?? Scene3DAssetRef.Empty;
        var resolvedCookieRef = gpuLightType is 5 or 6 or 7
            ? (areaCookieRef.IsValid ? areaCookieRef : directCookieRef)
            : (directCookieRef.IsValid ? directCookieRef : areaCookieRef);
        int cookieMode = !resolvedCookieRef.IsValid ? 0 : (gpuLightType == 0 ? 2 : 1);

        var (resolvedRightLH, resolvedUpLH) = ResolveLightBasisLH(light.EffectiveDirectionRH, rightLH, upLH);

        float hdIntensity = ReadOptionalFloat(fields, "m_Intensity", -1f);
        int hdLightUnit = fields.Contains("m_LightUnit") && fields["m_LightUnit"] is int lu ? lu : -1;
        float hdLuxAtDistance = ReadOptionalFloat(fields, "m_LuxAtDistance", 1f);
        if (!float.IsFinite(hdLuxAtDistance) || hdLuxAtDistance <= 0f) hdLuxAtDistance = 1f;
        bool hdEnableSpotReflector = ReadOptionalFlag(fields, "m_EnableSpotReflector", false);
        bool hdInteractsWithSky = ReadOptionalFlag(fields, "m_InteractsWithSky", true);

        int resolvedLightUnit = light.LightUnit;
        float resolvedLuxAtDistance = float.IsFinite(light.LuxAtDistance) && light.LuxAtDistance > 0f ? light.LuxAtDistance : 1f;
        bool resolvedSpotReflector = light.EnableSpotReflector;
        float physicalIntensity;

        if (light.LightUnit >= 0)
        {
            physicalIntensity = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
                light.Kind,
                light.Intensity,
                light.LightUnit,
                resolvedLuxAtDistance,
                light.SpotAngle,
                resolvedSpotReflector,
                shapeWidth,
                shapeHeight,
                shapeRadius,
                areaShape) * lightDimmer;
        }
        else if (light.Intensity <= 0f && hdIntensity > 0f && hdLightUnit is >= 0 and <= 4)
        {
            resolvedLightUnit = hdLightUnit;
            resolvedLuxAtDistance = hdLuxAtDistance;
            resolvedSpotReflector = hdEnableSpotReflector;
            physicalIntensity = Scene3DLightInfo.ConvertHdrpIntensityToPhysical(
                light.Kind,
                hdIntensity,
                hdLightUnit,
                hdLuxAtDistance,
                light.SpotAngle,
                hdEnableSpotReflector,
                shapeWidth,
                shapeHeight,
                shapeRadius,
                areaShape) * lightDimmer;
        }
        else
        {
            if (hdLightUnit is >= 0 and <= 4)
            {
                resolvedLightUnit = hdLightUnit;
                resolvedLuxAtDistance = hdLuxAtDistance;
                resolvedSpotReflector = hdEnableSpotReflector;
            }
            physicalIntensity = light.Intensity * lightDimmer;
        }

        return light with
        {
            RenderingLayerMask = layers,
            InnerSpotAngle = innerSpotAngle,
            Intensity = physicalIntensity,
            LightUnit = resolvedLightUnit,
            LuxAtDistance = resolvedLuxAtDistance,
            EnableSpotReflector = resolvedSpotReflector,
            InteractsWithSky = hdInteractsWithSky,
            Hdrp = new(
                Radius: shapeRadius,
                FadeDistance: EffectPreviewAssets.Float(fields, "m_FadeDistance"),
                ApplyRangeAttenuation: Flag(fields, "m_ApplyRangeAttenuation"),
                AffectDiffuse: Flag(fields, "m_AffectDiffuse"),
                AffectSpecular: Flag(fields, "m_AffectSpecular"),
                SpotShape: spotShape,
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
                CustomSpotShadowCone: customSpotShadowCone,
                GpuLightType: gpuLightType,
                RightLH: resolvedRightLH,
                UpLH: resolvedUpLH,
                ShapeWidth: shapeWidth,
                ShapeHeight: shapeHeight,
                AspectRatio: aspectRatio,
                BarnDoorAngle: barnDoorAngle,
                BarnDoorLength: barnDoorLength,
                SpotIesCutoffPercent: spotIesCutoffPercent,
                CookieTextureRef: resolvedCookieRef.IsValid ? resolvedCookieRef : null,
                CookieMode: cookieMode,
                AngularDiameter: angularDiameter)
        };
    }

    private static (Vec3 RightLH, Vec3 UpLH) ResolveLightBasisLH(Vec3 directionRH, Vec3? explicitRightLH, Vec3? explicitUpLH)
    {
        if (explicitRightLH is { } r && explicitUpLH is { } u
            && float.IsFinite(r.X) && float.IsFinite(r.Y) && float.IsFinite(r.Z) && r.LengthSquared() > 1e-8f
            && float.IsFinite(u.X) && float.IsFinite(u.Y) && float.IsFinite(u.Z) && u.LengthSquared() > 1e-8f)
        {
            return (Vec3.Normalize(r), Vec3.Normalize(u));
        }

        var fwdLH = new Vec3(-directionRH.X, directionRH.Y, directionRH.Z);
        fwdLH = fwdLH.LengthSquared() > 1e-8f ? Vec3.Normalize(fwdLH) : Vec3.UnitZ;
        var refUp = MathF.Abs(fwdLH.Y) < 0.99f ? Vec3.UnitY : Vec3.UnitX;
        var right = Vec3.Normalize(Vec3.Cross(refUp, fwdLH));
        var up = Vec3.Normalize(Vec3.Cross(fwdLH, right));
        return (right, up);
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
