using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Avalonia.Services.Pipelines;
using Mono.Cecil;
using Matrix = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec2 = System.Numerics.Vector2;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct UrpVolumeContext(Version Version, bool HdrGrading);

internal sealed record SceneCameraData(Scene3DCameraInfo[] Cameras, Scene3DCameraVolumeStack? Volumes,
    Scene3DNearestGroupSelector[] Selectors, Dictionary<string, Vec4> ShaderVectors, string? ShaderError = null,
    string DefaultRenderer = "", string? ActiveRenderPipeline = null, Scene3DHdrpFrameSettings? HdrpSettings = null,
    Scene3DHeightFog? HeightFog = null, Scene3DHdrpVolumeStack? HdrpVolumes = null,
    Scene3DHdrpDecalProjectorInfo[]? HdrpDecalProjectors = null,
    Scene3DUrpRendererSettings? UrpSettings = null,
    Scene3DHdrpDecalProjectorInfo[]? UrpDecalProjectors = null,
    RenderPipelineDescriptor? PipelineDescriptor = null,
    IReadOnlyDictionary<int, Scene3DUrpRendererSettings>? UrpRenderersByIndex = null,
    IReadOnlyDictionary<int, string>? RendererNamesByIndex = null,
    SettingProvenance EnvironmentProvenance = SettingProvenance.Default,
    IReadOnlyList<Scene3DRendererFeatureDescriptor>? RendererFeatures = null)
{
    internal IReadOnlyList<Scene3DHighlightEffectInfo> HighlightEffects { get; init; } = [];
    internal IReadOnlyList<Scene3DPlanarProbeInfo> PlanarReflectionProbes { get; init; } = Array.Empty<Scene3DPlanarProbeInfo>();
    internal IReadOnlyList<Scene3DLocalVolumetricFogInfo> LocalVolumetricFogs { get; init; } = Array.Empty<Scene3DLocalVolumetricFogInfo>();
}

/// <summary>Reads native viewpoints and dispatches the active player pipeline while its assets are open.</summary>
internal sealed partial class SceneCameraReader(Func<string, string?>? resolveDiskPath, TypeTreeStore typeTrees, CancellationToken token,
    Func<SerializedFile?, int, long, Scene3DAssetRef>? resolveAssetRef = null,
    Func<SerializedFile?, int, long, ResolvedHdrpMaterialMetadata>? resolveMaterialMeta = null,
    Scene3DEphemeralBundleScope? alreadyOpenScope = null,
    IEnumerable<SerializedFile?>? alreadyOpenFiles = null) : IDisposable
{
    private const string Universal = "UnityEngine.Rendering.Universal";
    private const string Rendering = "UnityEngine.Rendering";
    private const string PostProcessing = "UnityEngine.Rendering.PostProcessing";
    private const ushort MainCameraTag = 5;

    private readonly record struct PlayerSettingsMetadata(
        string ColorSpaceName,
        int ActiveQualityIndex,
        string ActiveQualityName,
        bool QualityOverrideActive,
        RenderPathKind BuiltInTierPath,
        BuildTarget Platform,
        bool SelectedFromQualitySettings,
        SettingProvenance Provenance);

    private readonly record struct AdditionalCameraMetadata(
        bool IsOverlay,
        Scene3DCameraGrading? Grading,
        bool HasData,
        int? RendererIndex,
        bool RenderPostProcessing = true,
        bool RenderShadows = true,
        int AntialiasingMode = 0,
        int AntialiasingQuality = 1,
        Scene3DAssetRef[]? OverlayStackCameras = null,
        SettingProvenance Provenance = SettingProvenance.Default,
        int RequiresDepthTextureOption = 2,
        int RequiresOpaqueTextureOption = 2,
        bool ClearDepth = true,
        bool StopNaN = false);

    private readonly record struct PipelineAssetCandidate(
        MonoBehaviour Asset,
        MonoScript Script,
        RenderPipelineFamily Family,
        string SourceFileName);

    private readonly record struct UrpRendererInspection(
        Scene3DUrpRendererSettings Settings,
        ResolvedRendererDescriptor Descriptor,
        string RendererName);

    private readonly Dictionary<string, Scene3DEphemeralBundleScope> scopes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Scene3DEphemeralBundleScope> preopenedScopes = BuildPreopenedScopes(alreadyOpenScope);
    private readonly List<SerializedFile> preopenedFiles = BuildPreopenedFiles(alreadyOpenScope, alreadyOpenFiles);
    private readonly List<AssetsManager> preopenedManagers = BuildPreopenedManagers(alreadyOpenScope, alreadyOpenFiles);
    private readonly Dictionary<SerializedFile, FileReader> readers = new();
    private readonly Dictionary<(SerializedFile, long), MonoScript> scripts = new();
    private readonly Dictionary<MonoScript, (Scene3DLightGroupLayout? Groups, Scene3DShaderVectorBinding[] Vectors)> layouts = new();
    private readonly Dictionary<Transform, bool> active = new();
    private readonly Dictionary<Transform, Matrix> matrices = new();
    private readonly HashSet<Transform> visiting = new();
    private readonly Dictionary<(SerializedFile, long), Scene3DGroupMembership> groupRoots = new();
    private readonly PlayerBehaviourFields behaviourFields = new(typeTrees);

    private sealed record CameraSource(GameObject Owner, Transform Transform, Scene3DCameraInfo Info);

    internal static SceneCameraData Read(
        IEnumerable<SerializedFile?> sceneFiles, Func<string, string?>? resolveDiskPath,
        TypeTreeStore? projectTypeTrees, List<Scene3DLightInfo> sceneLights, CancellationToken token,
        List<Scene3DReflectionProbeInfo>? reflectionProbes = null,
        Func<SerializedFile?, int, long, Scene3DAssetRef>? resolveAssetRef = null,
        Func<SerializedFile?, int, long, ResolvedHdrpMaterialMetadata>? resolveMaterialMeta = null,
        Scene3DEphemeralBundleScope? alreadyOpenScope = null,
        IEnumerable<SerializedFile?>? alreadyOpenFiles = null,
        UrpVolumeContext? urpVolumeContext = null)
    {
        var allSceneFiles = sceneFiles.OfType<SerializedFile>().Distinct().ToArray();
        var files = allSceneFiles
            .Where(f => f.m_Types?.Any(t => (ClassIDType)t.classID is ClassIDType.GameObject or ClassIDType.RenderSettings) == true).ToArray();
        if (files.Length == 0)
            return new([], null, [], []);
        var schemas = projectTypeTrees ?? files[0].assetsManager.TypeTreeStore;
        IEnumerable<SerializedFile?> combinedOpenFiles = alreadyOpenFiles != null
            ? allSceneFiles.Concat(alreadyOpenFiles)
            : allSceneFiles;
        using var reader = new SceneCameraReader(
            resolveDiskPath, schemas, token, resolveAssetRef, resolveMaterialMeta, alreadyOpenScope, combinedOpenFiles);
        var sources = reader.ReadCameras(files);
        var cameras = sources.Select(s => s.Info).ToArray();
        try
        {
            return reader.ReadSceneRendering(files, sources, cameras, sceneLights, reflectionProbes, urpVolumeContext);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or AssemblyResolutionException)
        {
            // The native viewpoints remain usable in inspection mode. Authored rendering requires all its settings.
            return new(cameras, null, [], [], ex.Message);
        }
    }

    private SceneCameraData ReadSceneRendering(SerializedFile[] files, List<CameraSource> sources,
        Scene3DCameraInfo[] cameras, List<Scene3DLightInfo> sceneLights, List<Scene3DReflectionProbeInfo>? reflectionProbes,
        UrpVolumeContext? urpVolumeContext)
    {
        // The player's active quality level selects the render pipeline even for an additive scene
        // without a camera. A camera component alone can also be left over from a different pipeline.
        var settings = FindPlayerSettings(files[0]);
        var playerMetadata = settings != null ? ReadPlayerSettingsMetadata(settings) : default;
        var conflicts = new List<ResolvedPipelineConflict>();
        var diagnostics = new List<string>();
        MonoBehaviour? pipelineAsset = null;
        MonoScript? pipelineScript = null;
        IDictionary? pipelineFields = null;
        PPtr<MonoBehaviour>[] renderers = [];
        int defaultIndex = 0;
        bool strippedUniversalPipeline = false;
        bool isLightweightPipeline = false;
        SettingProvenance envProvenance = settings != null ? SettingProvenance.SerializedProven : SettingProvenance.Default;
        string chosenSource = "Default";
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData = null;
        PlayerRenderPipelineSettings.StrippedLightweightPipelineData? strippedLwrpData = null;
        var rendererNames = new Dictionary<int, string>();
        var activePipelinePtr = settings != null
            ? PlayerRenderPipelineSettings.ReadActivePipeline(settings, typeTrees, playerMetadata.Platform)
            : null;
        if (settings != null && activePipelinePtr == null)
        {
            pipelineAsset = TryFindPipelineAssetFallback(files, sources, settings, out pipelineScript, out chosenSource, conflicts);
            if (pipelineAsset != null)
            {
                envProvenance = SettingProvenance.Inferred;
                diagnostics.Add($"Inferred active pipeline via {chosenSource}.");
            }
        }
        if (settings != null && activePipelinePtr is { } pipeline)
        {
            chosenSource = playerMetadata.SelectedFromQualitySettings ? "QualitySettings" : "GraphicsSettings";
            envProvenance = SettingProvenance.SerializedProven;
            if (pipeline.IsNull)
            {
                CollectCompetingPipelineConflicts(files, settings, null, RenderPipelineFamily.BuiltIn, chosenSource, conflicts);
                for (int i = 0; i < cameras.Length; i++)
                {
                    cameras[i] = cameras[i] with
                    {
                        RenderingPath = RenderPathKindMapping.ResolveBuiltInEffectivePath(
                            cameras[i].RawUnityRenderingPath,
                            playerMetadata.BuiltInTierPath)
                    };
                }
                var builtInPath = ResolvePrimaryBuiltInPath(cameras, playerMetadata.BuiltInTierPath);
                var builtInDescriptor = new RenderPipelineDescriptor
                {
                    Family = RenderPipelineFamily.BuiltIn,
                    DisplayName = "Built-in",
                    RenderingPath = builtInPath,
                    ColorSpace = playerMetadata.ColorSpaceName,
                    Platform = playerMetadata.Platform,
                    ActiveQualityLevelIndex = playerMetadata.ActiveQualityIndex,
                    ActiveQualityLevelName = playerMetadata.ActiveQualityName,
                    QualityOverrideActive = playerMetadata.QualityOverrideActive,
                    Conflicts = conflicts,
                    Diagnostics = diagnostics,
                    SignatureFiles = CollectSignatureFiles(files, settings)
                };
                var builtInStack = ReadBuiltInPostProcessStack(files, sources, cameras, out var builtInSelectors, out var builtInVectors, out var builtInHighlights);
                return new(cameras, builtInStack, builtInSelectors, builtInVectors, ActiveRenderPipeline: "Built-in",
                    PipelineDescriptor: builtInDescriptor,
                    EnvironmentProvenance: envProvenance)
                {
                    HighlightEffects = builtInHighlights
                };
            }
            pipelineAsset = Resolve(settings, pipeline);
            pipelineScript = Script(pipelineAsset);
            chosenSource = $"{chosenSource} -> {pipelineAsset.m_Name}";
            var resolvedFamily = ClassifyPipelineFamily(pipelineScript);
            CollectCompetingPipelineConflicts(files, settings, pipelineAsset, resolvedFamily, chosenSource, conflicts);
        }
        if (settings != null && pipelineAsset != null && pipelineScript != null)
        {
            if (PlayerRenderPipelineSettings.PipelineName(pipelineScript) == PlayerRenderPipelineSettings.HighDefinition)
                return ReadHdrpScene(files, sources, cameras, sceneLights, reflectionProbes, settings, pipelineAsset, pipelineScript,
                    envProvenance, conflicts, chosenSource, playerMetadata);
            isLightweightPipeline = pipelineScript is { m_ClassName: "LightweightRenderPipelineAsset" }
                && PlayerRenderPipelineSettings.IsLwrpNamespace(pipelineScript.m_Namespace);
            if (!isLightweightPipeline && pipelineScript is not { m_Namespace: Universal, m_ClassName: "UniversalRenderPipelineAsset" })
            {
                string customName = PlayerRenderPipelineSettings.PipelineName(pipelineScript);
                RenderPathKind customPath = RenderPathKind.Custom;
                IReadOnlyList<string> customFeatures = Array.Empty<string>();
                var customRenderers = new List<ResolvedRendererDescriptor>();
                if (PlayerRenderPipelineSettings.TryRecoverCustomSrpSummary(pipelineAsset, behaviourFields, pipelineScript, out var customSummary))
                {
                    customPath = customSummary.RenderingPath;
                    customFeatures = customSummary.RecoveredFeatures;
                    for (int rIdx = 0; rIdx < customSummary.RendererPointers.Count; rIdx++)
                    {
                        var rPtr = customSummary.RendererPointers[rIdx];
                        if (rPtr.IsNull) continue;
                        try
                        {
                            var rObj = Resolve(pipelineAsset.assetsFile, rPtr);
                            var rScript = Script(rObj);
                            customRenderers.Add(new ResolvedRendererDescriptor(
                                Index: rIdx,
                                Name: PlayerRenderPipelineSettings.RendererName(rScript),
                                ScriptClassName: string.IsNullOrWhiteSpace(rScript.m_Namespace) ? rScript.m_ClassName : $"{rScript.m_Namespace}.{rScript.m_ClassName}",
                                RenderingPath: customPath,
                                Is2D: false,
                                DecalsEnabled: false,
                                DecalTechnique: 0,
                                SsaoEnabled: false,
                                AccurateGbufferNormals: false,
                                IntermediateTextureMode: false,
                                FeatureClassNames: customFeatures,
                                Provenance: customSummary.Provenance));
                        }
                        catch (Exception ex) when (ex is InvalidDataException or IOException)
                        {
                        }
                    }
                }
                var customDescriptor = new RenderPipelineDescriptor
                {
                    Family = RenderPipelineFamily.CustomSrp,
                    DisplayName = customName,
                    RenderingPath = customPath,
                    ColorSpace = playerMetadata.ColorSpaceName,
                    Platform = playerMetadata.Platform,
                    ActiveQualityLevelIndex = playerMetadata.ActiveQualityIndex,
                    ActiveQualityLevelName = playerMetadata.ActiveQualityName,
                    QualityOverrideActive = playerMetadata.QualityOverrideActive,
                    PipelineAssetName = pipelineAsset.m_Name,
                    PipelineScriptClassName = pipelineScript.m_ClassName,
                    Renderers = customRenderers,
                    RecoveredCustomFeatures = customFeatures,
                    Conflicts = conflicts,
                    Diagnostics = diagnostics,
                    SignatureFiles = CollectSignatureFiles(files, settings, pipelineAsset.assetsFile)
                };
                return new(cameras, null, [], [], ActiveRenderPipeline: customName,
                    PipelineDescriptor: customDescriptor,
                    EnvironmentProvenance: envProvenance);
            }
            try
            {
                pipelineFields = Fields(pipelineAsset, pipelineScript);
                if (pipelineFields.Contains("m_RendererDataList"))
                {
                    if (isLightweightPipeline && pipelineFields["m_RendererDataList"] is IList lwrpList && lwrpList.Count == 0)
                    {
                        renderers = [];
                        defaultIndex = 0;
                    }
                    else
                    {
                        (renderers, defaultIndex) = PlayerRenderPipelineSettings.ReadRendererList(pipelineAsset, pipelineFields);
                    }
                }
                else if (pipelineFields.Contains("m_RendererData"))
                {
                    var singleRenderer = Pointer<MonoBehaviour>(pipelineFields["m_RendererData"], pipelineAsset.assetsFile);
                    renderers = singleRenderer.IsNull ? [] : [singleRenderer];
                    defaultIndex = 0;
                }
                else if (isLightweightPipeline)
                {
                    renderers = [];
                    defaultIndex = 0;
                }
                else
                {
                    (renderers, defaultIndex) = PlayerRenderPipelineSettings.ReadRendererList(pipelineAsset, pipelineFields);
                }
            }
            catch (Exception ex) when (HasNoTypeTreeSchema(pipelineAsset) && ex is InvalidDataException or AssemblyResolutionException)
            {
                if (isLightweightPipeline
                    && PlayerRenderPipelineSettings.TryReadStrippedLightweightPipeline(pipelineAsset, pipelineScript, out var decodedLwrp))
                {
                    strippedUniversalPipeline = true;
                    strippedLwrpData = decodedLwrp;
                    renderers = decodedLwrp.Renderers;
                    defaultIndex = decodedLwrp.DefaultRendererIndex;
                }
                else if (!isLightweightPipeline
                    && TryReadStrippedUniversalPipelineSafe(pipelineAsset, pipelineScript, out var decoded))
                {
                    strippedUniversalPipeline = true;
                    strippedPipelineData = decoded;
                    renderers = decoded.Renderers;
                    defaultIndex = decoded.DefaultRendererIndex;
                }
                else if (IsStrippedBehaviourWithoutSchema(pipelineAsset))
                {
                    strippedUniversalPipeline = true;
                    envProvenance = SettingProvenance.Inferred;
                }
                else
                {
                    throw;
                }
            }
        }
        string RendererAt(int index, bool allowFallbackToDefault = false)
        {
            if (pipelineAsset == null) return string.Empty;
            if ((strippedUniversalPipeline || isLightweightPipeline) && renderers.Length == 0)
                return PlayerRenderPipelineSettings.UniversalRenderer;
            if ((uint)index >= (uint)renderers.Length || renderers[index].IsNull)
            {
                if (allowFallbackToDefault && (uint)defaultIndex < (uint)renderers.Length && !renderers[defaultIndex].IsNull)
                    return RendererAt(defaultIndex);
                if (strippedUniversalPipeline || isLightweightPipeline)
                    return PlayerRenderPipelineSettings.UniversalRenderer;
                throw new InvalidDataException($"Missing URP renderer at index {index} in '{pipelineAsset.m_Name}'.");
            }
            if (!rendererNames.TryGetValue(index, out var name))
            {
                try
                {
                    name = PlayerRenderPipelineSettings.RendererName(Script(Resolve(pipelineAsset.assetsFile, renderers[index])));
                }
                catch (Exception ex) when ((strippedUniversalPipeline || isLightweightPipeline) && ex is InvalidDataException or IOException)
                {
                    name = PlayerRenderPipelineSettings.UniversalRenderer;
                }
                rendererNames.Add(index, name);
            }
            return name;
        }
        string defaultRenderer = RendererAt(defaultIndex);
        var urpRenderersByIndex = new Dictionary<int, Scene3DUrpRendererSettings>();
        var rendererDescriptors = new List<ResolvedRendererDescriptor>();
        if (pipelineAsset != null)
        {
            if (isLightweightPipeline)
            {
                int lwrpGenCode = ResolveUrpOrLwrpGenerationCode(pipelineAsset, isLightweightPipeline: true, pipelineFields, strippedLwrpData, strippedPipelineData);
                bool lwrpReqDepth = pipelineFields != null
                    ? ReadOptionalFlag(pipelineFields, "m_RequireDepthTexture", false)
                    : (strippedLwrpData?.RequireDepthTexture ?? false);
                bool lwrpReqOpaque = pipelineFields != null
                    ? ReadOptionalFlag(pipelineFields, "m_RequireOpaqueTexture", false)
                    : (strippedLwrpData?.RequireOpaqueTexture ?? false);
                int lwrpAddLightsMode = pipelineFields != null && pipelineFields.Contains("m_AdditionalLightsRenderingMode") && pipelineFields["m_AdditionalLightsRenderingMode"] is int lwrpAlm && lwrpAlm is >= 0 and <= 2
                    ? lwrpAlm
                    : (strippedLwrpData?.AdditionalLightsRenderingMode ?? 1);
                int lwrpCount = Math.Max(1, renderers.Length);
                for (int rIdx = 0; rIdx < lwrpCount; rIdx++)
                {
                    token.ThrowIfCancellationRequested();
                    string rName = rIdx < renderers.Length && !renderers[rIdx].IsNull ? RendererAt(rIdx, allowFallbackToDefault: true) : defaultRenderer;
                    bool is2D = string.Equals(rName, PlayerRenderPipelineSettings.Renderer2D, StringComparison.OrdinalIgnoreCase);
                    var lwrpSettings = new Scene3DUrpRendererSettings(
                        RenderingMode: 0,
                        DecalTechnique: 0,
                        DBufferSurfaceData: 0,
                        DecalLayers: false,
                        DecalNormalBlend: 0,
                        DecalMaxDrawDistance: 1000f,
                        SsaoEnabled: false,
                        SsaoIntensity: 0f,
                        SsaoRadius: 0.35f,
                        SsaoDirectLightingStrength: 0.25f,
                        ReflectionProbeBlending: true,
                        ReflectionProbeBoxProjection: true,
                        ReflectionProbeAtlas: false,
                        Provenance: strippedLwrpData.HasValue || pipelineFields != null ? SettingProvenance.SerializedProven : SettingProvenance.Inferred)
                    {
                        AdditionalLightsRenderingMode = lwrpAddLightsMode,
                        RequireDepthTexture = lwrpReqDepth,
                        RequireOpaqueTexture = lwrpReqOpaque,
                        UrpGeneration = lwrpGenCode,
                        RendererFeatures = Array.Empty<Scene3DRendererFeatureDescriptor>()
                    };
                    urpRenderersByIndex[rIdx] = lwrpSettings;
                    rendererNames.TryAdd(rIdx, rName);
                    rendererDescriptors.Add(new ResolvedRendererDescriptor(
                        Index: rIdx,
                        Name: rName,
                        ScriptClassName: is2D ? "Renderer2DData" : "ForwardRendererData",
                        RenderingPath: is2D ? RenderPathKind.Renderer2D : RenderPathKind.Forward,
                        Is2D: is2D,
                        DecalsEnabled: false,
                        DecalTechnique: 0,
                        SsaoEnabled: false,
                        AccurateGbufferNormals: false,
                        IntermediateTextureMode: false,
                        FeatureClassNames: Array.Empty<string>(),
                        Provenance: lwrpSettings.Provenance));
                }
            }
            else
            {
                for (int rIdx = 0; rIdx < renderers.Length; rIdx++)
                {
                    token.ThrowIfCancellationRequested();
                    if (renderers[rIdx].IsNull) continue;
                    var inspectionResult = InspectUrpRenderer(pipelineAsset, pipelineFields, strippedPipelineData, renderers, rIdx);
                    urpRenderersByIndex[rIdx] = inspectionResult.Settings;
                    if (!string.IsNullOrWhiteSpace(inspectionResult.RendererName))
                        rendererNames[rIdx] = inspectionResult.RendererName;
                    else
                        rendererNames.TryAdd(rIdx, RendererAt(rIdx, allowFallbackToDefault: true));
                    rendererDescriptors.Add(inspectionResult.Descriptor with { Name = rendererNames[rIdx] });
                }
            }
        }
        bool hasUrpCamera = false;
        uint layers = 0;
        bool post = false;
        int? inspectionRendererIndex = null;
        for (int i = 0; i < sources.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sources[i];
            var additional = ReadAdditionalCameraData(source.Owner, source.Transform);
            hasUrpCamera |= additional.HasData;
            int resolvedRendererIndex = additional.RendererIndex is >= 0 && (uint)additional.RendererIndex.Value < (uint)renderers.Length && !renderers[additional.RendererIndex.Value].IsNull
                ? additional.RendererIndex.Value
                : -1;
            string camRendererName = additional.RendererIndex is null or -1
                ? defaultRenderer
                : RendererAt(additional.RendererIndex.Value, allowFallbackToDefault: true);
            RenderPathKind camRenderingPath;
            if (pipelineAsset == null)
            {
                camRenderingPath = RenderPathKindMapping.ResolveBuiltInEffectivePath(
                    source.Info.RawUnityRenderingPath,
                    playerMetadata.BuiltInTierPath);
            }
            else if (string.Equals(camRendererName, PlayerRenderPipelineSettings.Renderer2D, StringComparison.OrdinalIgnoreCase))
            {
                camRenderingPath = RenderPathKind.Renderer2D;
            }
            else if (isLightweightPipeline)
            {
                camRenderingPath = RenderPathKind.Forward;
            }
            else
            {
                int lookupIdx = resolvedRendererIndex >= 0 ? resolvedRendererIndex : defaultIndex;
                camRenderingPath = urpRenderersByIndex.TryGetValue(lookupIdx, out var camUrp)
                    ? camUrp.ResolvedRenderPath
                    : RenderPathKind.Unknown;
            }
            var camProvenance = additional.HasData
                ? CombineProvenance(source.Info.SettingsProvenance, additional.Provenance)
                : source.Info.SettingsProvenance;
            cameras[i] = source.Info with
            {
                IsOverlay = additional.IsOverlay,
                Grading = additional.Grading,
                Renderer = camRendererName,
                RendererIndex = resolvedRendererIndex,
                RenderingPath = camRenderingPath,
                RenderPostProcessing = additional.RenderPostProcessing,
                RenderShadows = additional.RenderShadows,
                AntialiasingMode = additional.AntialiasingMode,
                AntialiasingQuality = additional.AntialiasingQuality,
                OverlayStackCameras = additional.OverlayStackCameras,
                RequiresDepthTextureOption = additional.RequiresDepthTextureOption,
                RequiresOpaqueTextureOption = additional.RequiresOpaqueTextureOption,
                ClearDepth = additional.ClearDepth,
                StopNaN = additional.StopNaN,
                SettingsProvenance = camProvenance
            };
            if (source.Info.IsActive && !additional.IsOverlay && resolvedRendererIndex >= 0)
            {
                if (source.Info.IsMain || !inspectionRendererIndex.HasValue)
                    inspectionRendererIndex = resolvedRendererIndex;
            }
            if (additional.RenderPostProcessing && additional.Grading.HasValue)
            {
                layers |= additional.Grading.Value.LayerMask;
                post = true;
            }
        }
        var bases = cameras.Where(c => c.IsActive && !c.IsOverlay).ToArray();
        var tagged = bases.Where(c => c.IsMain).ToArray();
        var inspection = tagged.Length == 1 ? tagged[0] : bases.Length == 1 ? bases[0] : null;
        if (settings == null && hasUrpCamera && urpVolumeContext is { } context)
        {
            // The editor records pipeline settings, while all volume parameters come from the scene.
            var sceneVolumes = new List<MonoBehaviour>();
            var sceneSelectors = new List<Scene3DNearestGroupSelector>();
            var sceneVectors = new Dictionary<string, Vec4>(StringComparer.Ordinal);
            var sceneHighlights = new List<Scene3DHighlightEffectInfo>();
            var decals = new List<(MonoBehaviour Component, MonoScript Script)>();
            bool collectContextPostVolumes = layers != 0 || cameras.Length == 0;
            foreach (var file in files)
                CollectSceneComponents(file, collectContextPostVolumes, false, sceneVolumes, [], decals, sceneSelectors, sceneVectors, sceneHighlights, files);
            var evaluatedContextVolumes = ReadVolumes(sceneVolumes);
            var contextGrading = inspection is { RenderPostProcessing: true }
                ? inspection.Grading
                : cameras.Length == 0 && evaluatedContextVolumes.Length > 0
                    ? new Scene3DCameraGrading(uint.MaxValue, null)
                    : null;
            var sceneStack = new Scene3DCameraVolumeStack(context.HdrGrading,
                contextGrading, evaluatedContextVolumes)
            {
                PipelineFamilyName = PlayerRenderPipelineSettings.Universal,
                PipelineMajorVersion = context.Version.Major,
                PipelineMinorVersion = context.Version.Minor
            };
            return new(cameras, sceneStack, sceneSelectors.ToArray(), sceneVectors,
                ActiveRenderPipeline: PlayerRenderPipelineSettings.Universal,
                UrpDecalProjectors: decals.Count > 0 ? ReadUrpDecalProjectors(decals) : null,
                EnvironmentProvenance: SettingProvenance.SerializedProven)
            {
                HighlightEffects = sceneHighlights
            };
        }
        if (pipelineAsset == null)
        {
            if (hasUrpCamera)
                throw new InvalidDataException("Cannot determine the active URP pipeline from this player's QualitySettings and GraphicsSettings.");
            var fallbackDescriptor = settings != null
                ? new RenderPipelineDescriptor
                {
                    Family = RenderPipelineFamily.BuiltIn,
                    DisplayName = "Built-in",
                    RenderingPath = ResolvePrimaryBuiltInPath(cameras, playerMetadata.BuiltInTierPath),
                    ColorSpace = playerMetadata.ColorSpaceName,
                    Platform = playerMetadata.Platform,
                    ActiveQualityLevelIndex = playerMetadata.ActiveQualityIndex,
                    ActiveQualityLevelName = playerMetadata.ActiveQualityName,
                    QualityOverrideActive = playerMetadata.QualityOverrideActive,
                    Conflicts = conflicts,
                    Diagnostics = diagnostics,
                    SignatureFiles = CollectSignatureFiles(files, settings)
                }
                : null;
            var fallbackStack = ReadBuiltInPostProcessStack(files, sources, cameras, out var fallbackSelectors, out var fallbackVectors, out var fallbackHighlights);
            return new(cameras, fallbackStack, fallbackSelectors, fallbackVectors, PipelineDescriptor: fallbackDescriptor,
                EnvironmentProvenance: settings != null ? SettingProvenance.Inferred : SettingProvenance.Default)
            {
                HighlightEffects = fallbackHighlights
            };
        }

        bool hdr = (post || cameras.Length == 0) && !isLightweightPipeline && ReadHdrGrading(pipelineAsset, strippedPipelineData, strippedUniversalPipeline, requireFields: post);
        int effectiveRendererIndex = inspectionRendererIndex ?? defaultIndex;
        var urpSettings = urpRenderersByIndex.TryGetValue(effectiveRendererIndex, out var selectedUrpSettings)
            ? selectedUrpSettings
            : isLightweightPipeline
                ? new Scene3DUrpRendererSettings(
                    RenderingMode: 0,
                    DecalTechnique: 0,
                    DBufferSurfaceData: 0,
                    DecalLayers: false,
                    DecalNormalBlend: 0,
                    DecalMaxDrawDistance: 1000f,
                    SsaoEnabled: false,
                    SsaoIntensity: 0f,
                    SsaoRadius: 0.35f,
                    SsaoDirectLightingStrength: 0.25f,
                    ReflectionProbeBlending: true,
                    ReflectionProbeBoxProjection: true,
                    ReflectionProbeAtlas: false,
                    Provenance: strippedLwrpData.HasValue || pipelineFields != null ? SettingProvenance.SerializedProven : SettingProvenance.Inferred)
                {
                    AdditionalLightsRenderingMode = pipelineFields != null && pipelineFields.Contains("m_AdditionalLightsRenderingMode") && pipelineFields["m_AdditionalLightsRenderingMode"] is int fallbackLwrpAlm && fallbackLwrpAlm is >= 0 and <= 2
                        ? fallbackLwrpAlm
                        : (strippedLwrpData?.AdditionalLightsRenderingMode ?? 1),
                    RequireDepthTexture = pipelineFields != null ? ReadOptionalFlag(pipelineFields, "m_RequireDepthTexture", false) : (strippedLwrpData?.RequireDepthTexture ?? false),
                    RequireOpaqueTexture = pipelineFields != null ? ReadOptionalFlag(pipelineFields, "m_RequireOpaqueTexture", false) : (strippedLwrpData?.RequireOpaqueTexture ?? false),
                    UrpGeneration = ResolveUrpOrLwrpGenerationCode(pipelineAsset, isLightweightPipeline: true, pipelineFields, strippedLwrpData, strippedPipelineData),
                    RendererFeatures = Array.Empty<Scene3DRendererFeatureDescriptor>()
                }
                : ReadUrpRendererSettings(
                    pipelineAsset,
                    pipelineFields,
                    strippedPipelineData,
                    renderers,
                    effectiveRendererIndex);
        if (!urpRenderersByIndex.ContainsKey(effectiveRendererIndex))
        {
            urpRenderersByIndex[effectiveRendererIndex] = urpSettings;
        }
        string? defaultVolumeProfileName = null;
        var defaultVolumeProfile = isLightweightPipeline
            ? null
            : ReadUrpDefaultVolumeProfile(settings, pipelineAsset, pipelineFields, strippedPipelineData, out defaultVolumeProfileName);

        var selectors = new List<Scene3DNearestGroupSelector>();
        var volumes = new List<MonoBehaviour>();
        var legacyPostProcessVolumes = new List<MonoBehaviour>();
        var urpDecalComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var highlights = new List<Scene3DHighlightEffectInfo>();
        var vectors = new Dictionary<string, Vec4>(StringComparer.Ordinal);
        bool collectPostVolumes = layers != 0 || cameras.Length == 0;
        foreach (var file in files)
            CollectSceneComponents(file, collectPostVolumes, isLightweightPipeline, volumes, legacyPostProcessVolumes, urpDecalComponents, selectors, vectors, highlights, files);
        Scene3DCameraVolumeStack? stack;
        int resolvedPipelineGen = urpSettings.UrpGeneration;
        if (isLightweightPipeline)
        {
            bool lwrpHdrGrading = false;
            var ppVolumes = legacyPostProcessVolumes.Count > 0
                ? ReadLegacyPostProcessVolumes(legacyPostProcessVolumes, out lwrpHdrGrading)
                : [];
            bool lwrpHdr = ppVolumes.Length > 0 && lwrpHdrGrading;
            var lwrpGrading = inspection?.Grading ?? (ppVolumes.Length > 0 ? new Scene3DCameraGrading(uint.MaxValue, null) : (Scene3DCameraGrading?)null);
            stack = ppVolumes.Length > 0
                ? new Scene3DCameraVolumeStack(HdrGrading: lwrpHdr, lwrpGrading, ppVolumes)
                {
                    PipelineFamilyName = PlayerRenderPipelineSettings.Lightweight,
                    PipelineMajorVersion = resolvedPipelineGen,
                    PipelineMinorVersion = 0
                }
                : null;
        }
        else
        {
            var urpVolumes = ReadVolumes(volumes);
            var urpGrading = inspection is { RenderPostProcessing: true }
                ? inspection.Grading
                : cameras.Length == 0 && (urpVolumes.Length > 0 || defaultVolumeProfile != null)
                    ? new Scene3DCameraGrading(uint.MaxValue, null)
                    : null;
            stack = new Scene3DCameraVolumeStack(hdr, urpGrading, urpVolumes)
            {
                DefaultProfile = defaultVolumeProfile,
                PipelineFamilyName = PlayerRenderPipelineSettings.Universal,
                PipelineMajorVersion = resolvedPipelineGen,
                PipelineMinorVersion = 0
            };
        }
        var urpDecalProjectors = urpDecalComponents.Count > 0
            ? ReadUrpDecalProjectors(urpDecalComponents)
            : null;
        if (selectors.Count > 0)
        {
            var grouped = new List<Scene3DLightInfo>(sceneLights);
            ApplyLightGroups(grouped, files);
            for (int i = 0; i < grouped.Count; i++) sceneLights[i] = grouped[i];
        }
        var resolvedDefaultPath = string.Equals(defaultRenderer, PlayerRenderPipelineSettings.Renderer2D, StringComparison.OrdinalIgnoreCase)
            ? RenderPathKind.Renderer2D
            : urpRenderersByIndex.TryGetValue(defaultIndex, out var defUrp)
                ? defUrp.ResolvedRenderPath
                : urpSettings.ResolvedRenderPath;
        var descriptor = new RenderPipelineDescriptor
        {
            Family = isLightweightPipeline ? RenderPipelineFamily.Lwrp : RenderPipelineFamily.Urp,
            DisplayName = isLightweightPipeline ? PlayerRenderPipelineSettings.Lightweight : PlayerRenderPipelineSettings.Universal,
            Generation = ResolveUrpOrLwrpGeneration(pipelineAsset, isLightweightPipeline, strippedLwrpData, pipelineFields, strippedPipelineData),
            RenderingPath = resolvedDefaultPath,
            ColorSpace = playerMetadata.ColorSpaceName,
            Platform = playerMetadata.Platform != BuildTarget.NoTarget && playerMetadata.Platform != BuildTarget.UnknownPlatform
                ? playerMetadata.Platform
                : (settings?.m_TargetPlatform ?? BuildTarget.NoTarget),
            ActiveQualityLevelIndex = playerMetadata.ActiveQualityIndex,
            ActiveQualityLevelName = playerMetadata.ActiveQualityName,
            QualityOverrideActive = playerMetadata.QualityOverrideActive,
            PipelineAssetName = pipelineAsset.m_Name,
            PipelineScriptClassName = pipelineScript?.m_ClassName,
            DefaultVolumeProfileName = defaultVolumeProfileName,
            DefaultRendererIndex = defaultIndex,
            Renderers = rendererDescriptors,
            Conflicts = conflicts,
            Diagnostics = diagnostics,
            SignatureFiles = CollectSignatureFiles(files, settings, pipelineAsset.assetsFile)
        };
        return new(cameras, stack, selectors.ToArray(), vectors,
            DefaultRenderer: defaultRenderer,
            ActiveRenderPipeline: isLightweightPipeline
                ? PlayerRenderPipelineSettings.Lightweight
                : PlayerRenderPipelineSettings.Universal,
            UrpSettings: urpSettings,
            UrpDecalProjectors: urpDecalProjectors,
            PipelineDescriptor: descriptor,
            UrpRenderersByIndex: urpRenderersByIndex,
            RendererNamesByIndex: rendererNames,
            EnvironmentProvenance: envProvenance,
            RendererFeatures: urpSettings.RendererFeatures ?? Array.Empty<Scene3DRendererFeatureDescriptor>())
        {
            HighlightEffects = highlights
        };
    }

    private List<CameraSource> ReadCameras(SerializedFile[] files)
    {
        var cameras = new List<CameraSource>();
        foreach (var file in files)
        {
            if (file.m_Types?.Any(t => t.classID == (int)ClassIDType.Camera) != true)
                continue;
            foreach (var info in file.m_Objects)
            {
                if (info.classID != (int)ClassIDType.Camera)
                    continue;
                token.ThrowIfCancellationRequested();
                var camera = ObjectAt<Camera>(file, info.m_PathID);
                if (camera.m_GameObject.IsNull) continue;
                var owner = Resolve(file, camera.m_GameObject);
                var transform = TransformOf(owner);
                var position = World(transform).Translation;
                var rotation = CameraRotation(transform);
                var forward = Vec3.Transform(Vec3.UnitZ, rotation);
                var up = Vec3.Transform(Vec3.UnitY, rotation);
                var lens = camera.m_ProjectionMatrixMode == 2 ? new Scene3DPhysicalLens(camera.m_FocalLength,
                    new(camera.m_SensorSize.X, camera.m_SensorSize.Y), new(camera.m_LensShift.X, camera.m_LensShift.Y), camera.m_GateFitMode)
                {
                    Iso = camera.m_Iso,
                    ShutterSpeed = camera.m_ShutterSpeed,
                    Aperture = camera.m_Aperture,
                    HasPhysicalExposure = camera.HasSerializedPhysicalExposure
                } : null;
                var viewpoint = new Scene3DCameraInfo(new(file.fileName, camera.m_PathID, AssetHandle.BuildUniqueID(file, camera.m_PathID)), owner.m_Name,
                    MirrorX(position), MirrorX(forward), MirrorX(up), camera.m_NearClipPlane, camera.m_FarClipPlane, camera.m_FieldOfView,
                    camera.m_Orthographic ? camera.m_OrthographicSize : null, camera.m_CullingMask, camera.Enabled && IsActive(owner),
                    owner.m_Tag == MainCameraTag, false, lens, null)
                {
                    RawUnityRenderingPath = camera.m_RenderingPath,
                    GameObjectLayer = owner.m_Layer,
                    AllowHdr = camera.HasSerializedHdr ? camera.m_HDR : null,
                    AllowMsaa = camera.HasSerializedMsaa ? camera.m_AllowMSAA : null,
                    ClearFlags = camera.m_ClearFlags,
                    BackgroundColor = new Vec4(
                        camera.m_BackGroundColor.R,
                        camera.m_BackGroundColor.G,
                        camera.m_BackGroundColor.B,
                        camera.m_BackGroundColor.A),
                    ViewportRect = new Vec4(
                        camera.m_NormalizedViewPortRect.X,
                        camera.m_NormalizedViewPortRect.Y,
                        camera.m_NormalizedViewPortRect.Z,
                        camera.m_NormalizedViewPortRect.W),
                    CameraDepth = camera.m_Depth,
                    TargetDisplay = camera.m_TargetDisplay,
                    SettingsProvenance = camera.IsTruncated ? SettingProvenance.Inferred : SettingProvenance.SerializedProven
                };
                cameras.Add(new(owner, transform, viewpoint));
            }
        }
        return cameras;

        static Vec3 MirrorX(Vec3 v) => new(-v.X, v.Y, v.Z);
    }

    private Quat CameraRotation(Transform transform)
    {
        // Transform.rotation composes rotations independently of parent scale.
        var rotation = Quat.Identity;
        var seen = new HashSet<(SerializedFile, long)>();
        while (seen.Add((transform.assetsFile, transform.m_PathID)))
        {
            var q = transform.m_LocalRotation;
            rotation = Quat.Concatenate(rotation, new(q.X, q.Y, q.Z, q.W));
            if (transform.m_Father.IsNull) return Quat.Normalize(rotation);
            transform = Resolve(transform.assetsFile, transform.m_Father);
        }
        throw Missing(transform, "acyclic camera hierarchy");
    }

    private AdditionalCameraMetadata ReadAdditionalCameraData(GameObject owner, Transform transform)
    {
        foreach (var ptr in owner.m_Components)
        {
            if (ptr.m_FileID != 0 || !owner.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info) ||
                info.classID != (int)ClassIDType.MonoBehaviour) continue;
            var data = ObjectAt<MonoBehaviour>(owner.assetsFile, info.m_PathID);
            if (data.m_Enabled == 0 || data.m_Script.IsNull) continue;
            var script = Script(data);
            bool isUrpCam = script is { m_Namespace: Universal, m_ClassName: "UniversalAdditionalCameraData" };
            bool isLwrpCam = !isUrpCam
                && script is { m_ClassName: "LWRPAdditionalCameraData" or "LightweightAdditionalCameraData" }
                && PlayerRenderPipelineSettings.IsLwrpNamespace(script.m_Namespace);
            if (!isUrpCam && !isLwrpCam) continue;
            IDictionary fields;
            try
            {
                fields = Fields(data, script);
            }
            catch (Exception ex) when (HasNoTypeTreeSchema(data) && ex is InvalidDataException or AssemblyResolutionException)
            {
                if (isLwrpCam)
                {
                    if (PlayerRenderPipelineSettings.TryReadStrippedLightweightCameraData(data, script, out var lwrpCam))
                        return new AdditionalCameraMetadata(
                            IsOverlay: false,
                            Grading: null,
                            HasData: true,
                            RendererIndex: lwrpCam.RendererIndex,
                            RenderPostProcessing: false,
                            RenderShadows: lwrpCam.RenderShadows,
                            Provenance: SettingProvenance.SerializedProven,
                            RequiresDepthTextureOption: lwrpCam.RequiresDepthTextureOption,
                            RequiresOpaqueTextureOption: lwrpCam.RequiresOpaqueTextureOption,
                            ClearDepth: true,
                            StopNaN: false);
                    if (IsStrippedBehaviourWithoutSchema(data))
                        return new AdditionalCameraMetadata(
                            IsOverlay: false,
                            Grading: null,
                            HasData: true,
                            RendererIndex: null,
                            RenderPostProcessing: false,
                            Provenance: SettingProvenance.Inferred);
                    throw;
                }
                if (PlayerRenderPipelineSettings.TryReadStrippedUniversalCameraData(data, script, out var cameraData))
                {
                    Vec3? strippedTrigger = null;
                    if (cameraData.VolumeTrigger is { IsNull: false } triggerPtr)
                    {
                        try
                        {
                            var anchor = Resolve(owner.assetsFile, triggerPtr);
                            if (anchor.assetsFile != transform.assetsFile || anchor.m_PathID != transform.m_PathID)
                                strippedTrigger = World(anchor).Translation;
                        }
                        catch (Exception resolveEx) when (resolveEx is InvalidDataException or IOException)
                        {
                            strippedTrigger = null;
                        }
                    }
                    var strippedGrading = new Scene3DCameraGrading(cameraData.VolumeLayerMask, strippedTrigger);
                    bool renderShadows = cameraData.RenderShadows;
                    int aaMode = cameraData.AntialiasingMode;
                    int aaQuality = cameraData.AntialiasingQuality;
                    int depthOpt = cameraData.RequiresDepthTextureOption;
                    int opaqueOpt = cameraData.RequiresOpaqueTextureOption;
                    bool clearDepth = cameraData.ClearDepth;
                    bool stopNaN = cameraData.StopNaN;
                    Scene3DAssetRef[]? overlayCameras = null;
                    if (cameraData.OverlayCameras is { Length: > 0 } decodedOverlays)
                    {
                        var refs = new List<Scene3DAssetRef>(decodedOverlays.Length);
                        for (int idx = 0; idx < decodedOverlays.Length; idx++)
                        {
                            var cp = decodedOverlays[idx];
                            var r = TryBuildCameraAssetRef(owner.assetsFile, new PPtr<Camera>(cp.m_FileID, cp.m_PathID, owner.assetsFile));
                            if (r.IsValid) refs.Add(r);
                        }
                        if (refs.Count > 0) overlayCameras = refs.ToArray();
                    }
                    if (overlayCameras == null && aaMode == 0 && aaQuality == 1 && !stopNaN && clearDepth
                        && TryReadStrippedUrpCameraExtras(
                            data,
                            out bool extraShadows,
                            out int extraAa,
                            out int extraAaq,
                            out var extraOverlays,
                            out int extraDepthOpt,
                            out int extraOpaqueOpt,
                            out bool extraClearDepth,
                            out bool extraStopNaN,
                            out uint? extraVolumeLayerMask,
                            out var extraVolumeTrigger))
                    {
                        renderShadows = extraShadows;
                        aaMode = extraAa;
                        aaQuality = extraAaq;
                        overlayCameras ??= extraOverlays;
                        if (depthOpt == 2) depthOpt = extraDepthOpt;
                        if (opaqueOpt == 2) opaqueOpt = extraOpaqueOpt;
                        clearDepth = extraClearDepth;
                        stopNaN = extraStopNaN;
                        if (extraVolumeLayerMask.HasValue)
                        {
                            Vec3? resolvedTrigger = strippedTrigger;
                            if (!resolvedTrigger.HasValue && extraVolumeTrigger is { IsNull: false } trig)
                            {
                                try
                                {
                                    var anchor = Resolve(owner.assetsFile, trig);
                                    if (anchor.assetsFile != transform.assetsFile || anchor.m_PathID != transform.m_PathID)
                                        resolvedTrigger = World(anchor).Translation;
                                }
                                catch (Exception resolveEx) when (resolveEx is InvalidDataException or IOException)
                                {
                                    resolvedTrigger = null;
                                }
                            }
                            strippedGrading = new Scene3DCameraGrading(extraVolumeLayerMask.Value, resolvedTrigger);
                        }
                    }
                    return new AdditionalCameraMetadata(
                        IsOverlay: cameraData.IsOverlay,
                        Grading: strippedGrading,
                        HasData: true,
                        RendererIndex: cameraData.RendererIndex,
                        RenderPostProcessing: cameraData.RenderPostProcessing,
                        RenderShadows: renderShadows,
                        AntialiasingMode: aaMode,
                        AntialiasingQuality: aaQuality,
                        OverlayStackCameras: overlayCameras,
                        Provenance: SettingProvenance.SerializedProven,
                        RequiresDepthTextureOption: depthOpt,
                        RequiresOpaqueTextureOption: opaqueOpt,
                        ClearDepth: clearDepth,
                        StopNaN: stopNaN);
                }
                if (IsStrippedBehaviourWithoutSchema(data))
                    return new AdditionalCameraMetadata(
                        IsOverlay: false,
                        Grading: null,
                        HasData: true,
                        RendererIndex: null,
                        RenderPostProcessing: false,
                        Provenance: SettingProvenance.Inferred);
                throw;
            }
            if (isLwrpCam)
            {
                int? lwrpRendererIndex = fields.Contains("m_RendererIndex") ? fields["m_RendererIndex"] as int? : null;
                bool lwrpShadows = !fields.Contains("m_RenderShadows") || ReadOptionalFlag(fields, "m_RenderShadows", true);
                int lwrpDepthOpt = fields.Contains("m_RequiresDepthTextureOption") && fields["m_RequiresDepthTextureOption"] is int ld && ld is >= 0 and <= 2 ? ld : 2;
                int lwrpOpaqueOpt = fields.Contains("m_RequiresOpaqueTextureOption") && fields["m_RequiresOpaqueTextureOption"] is int lo && lo is >= 0 and <= 2 ? lo : 2;
                bool lwrpClearDepth = !fields.Contains("m_ClearDepth") || ReadOptionalFlag(fields, "m_ClearDepth", true);
                bool lwrpStopNaN = fields.Contains("m_StopNaN") && ReadOptionalFlag(fields, "m_StopNaN", false);
                return new AdditionalCameraMetadata(
                    IsOverlay: false,
                    Grading: null,
                    HasData: true,
                    RendererIndex: lwrpRendererIndex,
                    RenderPostProcessing: false,
                    RenderShadows: lwrpShadows,
                    Provenance: SettingProvenance.SerializedProven,
                    RequiresDepthTextureOption: lwrpDepthOpt,
                    RequiresOpaqueTextureOption: lwrpOpaqueOpt,
                    ClearDepth: lwrpClearDepth,
                    StopNaN: lwrpStopNaN);
            }
            int kind = 0;
            if (fields.Contains("m_CameraType"))
            {
                if (fields["m_CameraType"] is not int parsedKind || parsedKind is not (0 or 1))
                    throw Missing(data, "m_CameraType");
                kind = parsedKind;
            }
            else if (fields.Contains("m_RenderType"))
            {
                if (fields["m_RenderType"] is int legacyKind && legacyKind is 0 or 1)
                    kind = legacyKind;
            }
            int? rendererIndex = fields["m_RendererIndex"] as int?;
            if (fields.Contains("m_RendererIndex") && rendererIndex == null) throw Missing(data, "m_RendererIndex");
            bool renderShadowsField = !fields.Contains("m_RenderShadows") || ReadOptionalFlag(fields, "m_RenderShadows", true);
            int depthOptField = fields.Contains("m_RequiresDepthTextureOption") && fields["m_RequiresDepthTextureOption"] is int df && df is >= 0 and <= 2 ? df : 2;
            int opaqueOptField = fields.Contains("m_RequiresOpaqueTextureOption") && fields["m_RequiresOpaqueTextureOption"] is int of && of is >= 0 and <= 2 ? of : 2;
            bool clearDepthField = !fields.Contains("m_ClearDepth") || ReadOptionalFlag(fields, "m_ClearDepth", true);
            bool stopNaNField = fields.Contains("m_StopNaN") && ReadOptionalFlag(fields, "m_StopNaN", false);
            int aaModeField = fields.Contains("m_Antialiasing") && fields["m_Antialiasing"] is int aa ? aa : 0;
            int aaQualityField = fields.Contains("m_AntialiasingQuality") && fields["m_AntialiasingQuality"] is int aaq ? aaq : 1;
            Scene3DAssetRef[]? stackCameras = ReadOverlayStackCameras(owner.assetsFile, fields);
            bool renderPostProcessing = Flag(fields, "m_RenderPostProcessing");
            Scene3DCameraGrading? grading = null;
            if (renderPostProcessing)
            {
                var mask = EffectPreviewAssets.Fields(fields, "m_VolumeLayerMask");
                uint layers = mask["m_Bits"] is uint bits ? bits : mask["m_Mask"] is int signed
                    ? unchecked((uint)signed) : throw Missing(data, "m_VolumeLayerMask");
                var trigger = Pointer<Transform>(fields["m_VolumeTrigger"], owner.assetsFile);
                Vec3? fixedTrigger = null;
                if (!trigger.IsNull)
                {
                    var anchor = Resolve(owner.assetsFile, trigger);
                    if (anchor.assetsFile != transform.assetsFile || anchor.m_PathID != transform.m_PathID)
                        fixedTrigger = World(anchor).Translation;
                }
                grading = new(layers, fixedTrigger);
            }
            else if (fields.Contains("m_VolumeLayerMask") && fields["m_VolumeLayerMask"] is IDictionary maskDict)
            {
                uint? maybeLayers = maskDict["m_Bits"] is uint bits
                    ? bits
                    : maskDict["m_Mask"] is int signed ? unchecked((uint)signed) : null;
                if (maybeLayers.HasValue)
                {
                    Vec3? fixedTrigger = null;
                    if (fields.Contains("m_VolumeTrigger"))
                    {
                        try
                        {
                            var trigger = Pointer<Transform>(fields["m_VolumeTrigger"], owner.assetsFile);
                            if (!trigger.IsNull)
                            {
                                var anchor = Resolve(owner.assetsFile, trigger);
                                if (anchor.assetsFile != transform.assetsFile || anchor.m_PathID != transform.m_PathID)
                                    fixedTrigger = World(anchor).Translation;
                            }
                        }
                        catch (Exception resolveEx) when (resolveEx is InvalidDataException or IOException)
                        {
                            fixedTrigger = null;
                        }
                    }
                    grading = new(maybeLayers.Value, fixedTrigger);
                }
            }
            return new AdditionalCameraMetadata(
                IsOverlay: kind == 1,
                Grading: grading,
                HasData: true,
                RendererIndex: rendererIndex,
                RenderPostProcessing: renderPostProcessing,
                RenderShadows: renderShadowsField,
                AntialiasingMode: aaModeField,
                AntialiasingQuality: aaQualityField,
                OverlayStackCameras: stackCameras,
                Provenance: SettingProvenance.SerializedProven,
                RequiresDepthTextureOption: depthOptField,
                RequiresOpaqueTextureOption: opaqueOptField,
                ClearDepth: clearDepthField,
                StopNaN: stopNaNField);
        }
        return new AdditionalCameraMetadata(false, null, false, null);
    }

    private Scene3DAssetRef[]? ReadOverlayStackCameras(SerializedFile ownerFile, IDictionary fields)
    {
        if (!fields.Contains("m_Cameras") || fields["m_Cameras"] is not IList cameraList || cameraList.Count == 0)
            return null;
        var refs = new List<Scene3DAssetRef>(cameraList.Count);
        foreach (var entry in cameraList)
        {
            try
            {
                var ptr = Pointer<Camera>(entry, ownerFile);
                if (ptr.IsNull) continue;
                var resolved = TryBuildCameraAssetRef(ownerFile, ptr);
                if (resolved.IsValid) refs.Add(resolved);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
            }
        }
        return refs.Count > 0 ? refs.ToArray() : null;
    }

    private Scene3DAssetRef TryBuildCameraAssetRef(SerializedFile ownerFile, PPtr<Camera> ptr)
    {
        if (resolveAssetRef != null)
        {
            var r = resolveAssetRef(ownerFile, ptr.m_FileID, ptr.m_PathID);
            if (r.IsValid) return r;
        }
        try
        {
            var target = Target(ownerFile, ptr);
            return new Scene3DAssetRef(target.fileName, ptr.m_PathID, AssetHandle.BuildUniqueID(target, ptr.m_PathID));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return new Scene3DAssetRef(ownerFile.fileName, ptr.m_PathID);
        }
    }

    private bool TryReadStrippedUrpCameraExtras(
        MonoBehaviour data,
        out bool renderShadows,
        out int aaMode,
        out int aaQuality,
        out Scene3DAssetRef[]? overlayCameras,
        out int depthOpt,
        out int opaqueOpt,
        out bool clearDepth,
        out bool stopNaN,
        out uint? volumeLayerMask,
        out PPtr<Transform>? volumeTrigger)
    {
        renderShadows = true;
        aaMode = 0;
        aaQuality = 1;
        overlayCameras = null;
        depthOpt = 2;
        opaqueOpt = 2;
        clearDepth = true;
        stopNaN = false;
        volumeLayerMask = null;
        volumeTrigger = null;
        try
        {
            var file = data.assetsFile;
            var parsed = ReadBinaryBody(data, (reader, end) =>
            {
                long bodyStart = reader.Position;
                if (end - bodyStart < 20)
                    return (Ok: false, Shadows: true, DepthOpt: 2, OpaqueOpt: 2, AaMode: 0, AaQuality: 1, StopNaN: false, ClearDepth: true, Cameras: (List<PPtr<Camera>>?)null, VolMask: (uint?)null, VolTrigger: (PPtr<Transform>?)null);
                int rawShadows = reader.ReadInt32();
                int dOpt = reader.ReadInt32();
                int oOpt = reader.ReadInt32();
                if ((rawShadows is not (0 or 1)) || dOpt is < 0 or > 2 || oOpt is < 0 or > 2)
                    return (Ok: false, Shadows: true, DepthOpt: 2, OpaqueOpt: 2, AaMode: 0, AaQuality: 1, StopNaN: false, ClearDepth: true, Cameras: (List<PPtr<Camera>>?)null, VolMask: (uint?)null, VolTrigger: (PPtr<Transform>?)null);
                bool shadows = rawShadows != 0;
                bool isUrp7To9 = file.version is { Length: >= 2 } fv && fv[0] > 0 && (fv[0] < 2020 || (fv[0] == 2020 && fv[1] < 2));
                List<PPtr<Camera>>? cams = null;
                int aa = 0;
                int aaq = 1;
                bool sNaN = false;
                bool cDepth = true;
                uint? vMask = null;
                PPtr<Transform>? vTrig = null;
                bool stackedValid = false;

                // Try URP 7.2+/10+/14+/17+ camera-stacking layout first and validate every pointer and tail field.
                if (end - reader.Position >= 8)
                {
                    int camType = reader.ReadInt32();
                    int camCount = reader.ReadInt32();
                    long minTail = isUrp7To9 ? 24 : 28;
                    if ((camType is 0 or 1) && camCount >= 0 && (long)camCount * 12 + minTail <= end - reader.Position)
                    {
                        List<PPtr<Camera>>? candidateCams = camCount > 0 ? new List<PPtr<Camera>>(camCount) : null;
                        bool ptrsValid = true;
                        for (int i = 0; i < camCount; i++)
                        {
                            var cp = new PPtr<Camera>(reader);
                            if (cp.m_FileID < 0 || cp.m_FileID > (file.m_Externals?.Count ?? 0)
                                || (cp.m_FileID == 0 && cp.m_PathID != 0 && !file.ObjectInfoDic.ContainsKey(cp.m_PathID)))
                            {
                                ptrsValid = false;
                                break;
                            }
                            if (!cp.IsNull) candidateCams!.Add(cp);
                        }

                        if (ptrsValid && end - reader.Position >= minTail)
                        {
                            int rendererIdx = reader.ReadInt32();
                            uint rawMask = reader.ReadUInt32();
                            var volTrigger = new PPtr<Transform>(reader);
                            bool triggerValid = volTrigger.m_FileID >= 0 && volTrigger.m_FileID <= (file.m_Externals?.Count ?? 0)
                                && (volTrigger.m_FileID != 0 || volTrigger.m_PathID == 0 || file.ObjectInfoDic.ContainsKey(volTrigger.m_PathID));
                            if (rendererIdx >= -1 && triggerValid)
                            {
                                // URP 10-17 tail after m_VolumeTrigger: volumeFrameworkUpdateMode(4) + renderPostProcessing(4) + antialiasing(4) + antialiasingQuality(4) + stopNaN(4) + dithering(4) + clearDepth(4).
                                if (!isUrp7To9 && end - reader.Position >= 8)
                                {
                                    int updateMode = reader.ReadInt32();
                                    int postByte = reader.ReadInt32();
                                    if ((updateMode is >= 0 and <= 2) && (postByte is 0 or 1))
                                    {
                                        stackedValid = true;
                                        cams = candidateCams;
                                        vMask = rawMask;
                                        vTrig = volTrigger.IsNull ? null : volTrigger;
                                        ReadTrailingAaAndClearDepth(reader, end, ref aa, ref aaq, ref sNaN, ref cDepth);
                                    }
                                }
                                // URP 7.2-9.x tail after m_VolumeTrigger: renderPostProcessing(4) + antialiasing(4) + antialiasingQuality(4) + stopNaN(4) + dithering(4) + clearDepth(4).
                                else if (end - reader.Position >= 4)
                                {
                                    int postByte = reader.ReadInt32();
                                    if (postByte is 0 or 1)
                                    {
                                        stackedValid = true;
                                        cams = candidateCams;
                                        vMask = rawMask;
                                        vTrig = volTrigger.IsNull ? null : volTrigger;
                                        ReadTrailingAaAndClearDepth(reader, end, ref aa, ref aaq, ref sNaN, ref cDepth);
                                    }
                                }
                            }
                        }
                    }
                }

                // Fallback to URP 7.0-7.1 pre-camera-stacking layout (no m_CameraType or m_Cameras).
                if (!stackedValid)
                {
                    cams = null;
                    reader.Position = bodyStart + 12;
                    if (end - reader.Position >= 24)
                    {
                        int rendererIdx = reader.ReadInt32();
                        uint rawMask = reader.ReadUInt32();
                        var volTrigger = new PPtr<Transform>(reader);
                        int postByte = reader.ReadInt32();
                        if (rendererIdx >= -1
                            && volTrigger.m_FileID >= 0 && volTrigger.m_FileID <= (file.m_Externals?.Count ?? 0)
                            && (postByte is 0 or 1))
                        {
                            vMask = rawMask;
                            vTrig = volTrigger.IsNull ? null : volTrigger;
                            ReadTrailingAaAndClearDepth(reader, end, ref aa, ref aaq, ref sNaN, ref cDepth);
                        }
                    }
                }

                return (Ok: true, Shadows: shadows, DepthOpt: dOpt, OpaqueOpt: oOpt, AaMode: aa, AaQuality: aaq, StopNaN: sNaN, ClearDepth: cDepth, Cameras: cams, VolMask: vMask, VolTrigger: vTrig);
            });
            if (!parsed.Ok) return false;
            renderShadows = parsed.Shadows;
            depthOpt = parsed.DepthOpt;
            opaqueOpt = parsed.OpaqueOpt;
            aaMode = parsed.AaMode;
            aaQuality = parsed.AaQuality;
            stopNaN = parsed.StopNaN;
            clearDepth = parsed.ClearDepth;
            volumeLayerMask = parsed.VolMask;
            volumeTrigger = parsed.VolTrigger;
            if (parsed.Cameras is { Count: > 0 })
            {
                var refs = new List<Scene3DAssetRef>(parsed.Cameras.Count);
                foreach (var cp in parsed.Cameras)
                {
                    var r = TryBuildCameraAssetRef(file, cp);
                    if (r.IsValid) refs.Add(r);
                }
                if (refs.Count > 0) overlayCameras = refs.ToArray();
            }
            return true;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return false;
        }

        static void ReadTrailingAaAndClearDepth(ObjectReader reader, long end, ref int aa, ref int aaq, ref bool stopNaN, ref bool clearDepth)
        {
            if (end - reader.Position < 8) return;
            int rawAa = reader.ReadInt32();
            int rawAaq = reader.ReadInt32();
            if (rawAa is < 0 or > 4 || rawAaq is < 0 or > 2) return;
            aa = rawAa;
            aaq = rawAaq;
            if (end - reader.Position < 4) return;
            int rawStop = reader.ReadInt32();
            if (rawStop is not (0 or 1)) return;
            stopNaN = rawStop != 0;
            if (end - reader.Position < 8) return;
            int rawDithering = reader.ReadInt32();
            int rawClearDepth = reader.ReadInt32();
            if ((rawDithering is 0 or 1) && (rawClearDepth is 0 or 1))
                clearDepth = rawClearDepth != 0;
        }
    }

    private void CollectSceneComponents(SerializedFile file, bool post, bool isLightweightPipeline,
        List<MonoBehaviour> volumes,
        List<MonoBehaviour> legacyPostProcessVolumes,
        List<(MonoBehaviour Component, MonoScript Script)> urpDecals,
        List<Scene3DNearestGroupSelector> selectors, Dictionary<string, Vec4> vectors,
        List<Scene3DHighlightEffectInfo> highlights, SerializedFile[] sceneFiles)
    {
        var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
        foreach (var info in file.m_Objects)
        {
            if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
            token.ThrowIfCancellationRequested();
            var script = ComponentScript(file, info, scriptsByType, out var component);
            if (script == null) continue;
            if (script is { m_Namespace: "HighlightPlus", m_ClassName: "HighlightEffect" })
            {
                component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                if (!component.m_GameObject.IsNull)
                    CollectHighlightEffect(component, script, sceneFiles, highlights);
                continue;
            }
            bool isVolume = post && script is { m_Namespace: Rendering, m_ClassName: "Volume" };
            bool isLegacyPostProcess = isLightweightPipeline
                && script is { m_Namespace: PostProcessing, m_ClassName: "PostProcessVolume" };
            bool isUrpDecal = script is { m_Namespace: Universal, m_ClassName: "DecalProjector" };
            var (groups, bindings) = GetLayouts(file, script);
            if (!isVolume && !isLegacyPostProcess && !isUrpDecal && groups == null && bindings.Length == 0) continue;
            component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
            if (component.m_Enabled == 0 || component.m_GameObject.IsNull) continue;
            if (isVolume)
                volumes.Add(component);
            if (isLegacyPostProcess)
                legacyPostProcessVolumes.Add(component);
            if (isUrpDecal && IsActive(Resolve(file, component.m_GameObject)))
                urpDecals.Add((component, script));
            if ((groups != null || bindings.Length > 0) && IsActive(Resolve(file, component.m_GameObject)))
            {
                if (groups != null) ReadGroupSelector(component, script, groups, selectors);
                if (bindings.Length > 0) ReadShaderVectors(component, script, bindings, vectors);
            }
        }
    }

    private Scene3DCameraVolumeStack? ReadBuiltInPostProcessStack(
        SerializedFile[] files,
        List<CameraSource> sources,
        Scene3DCameraInfo[] cameras,
        out Scene3DNearestGroupSelector[] selectorsOut,
        out Dictionary<string, Vec4> vectorsOut,
        out List<Scene3DHighlightEffectInfo> highlightsOut)
    {
        var selectors = new List<Scene3DNearestGroupSelector>();
        var vectors = new Dictionary<string, Vec4>(StringComparer.Ordinal);
        var highlights = new List<Scene3DHighlightEffectInfo>();
        var ppv2Volumes = new List<MonoBehaviour>();
        var ppv1Behaviours = new List<MonoBehaviour>();
        var cameraLayersByOwner = new Dictionary<(SerializedFile, long), (uint LayerMask, Vec3? TriggerUnity, bool StopNaN, bool? ExcludeSkyboxFog, bool? FogEnabled, int AaMode)>();

        foreach (var file in files)
        {
            var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
            foreach (var info in file.m_Objects)
            {
                if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
                token.ThrowIfCancellationRequested();
                var script = ComponentScript(file, info, scriptsByType, out var comp);
                if (script == null) continue;
                if (script is { m_Namespace: "HighlightPlus", m_ClassName: "HighlightEffect" })
                {
                    comp ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                    if (!comp.m_GameObject.IsNull)
                        CollectHighlightEffect(comp, script, files, highlights);
                    continue;
                }
                bool isPpv2Vol = script is { m_Namespace: PostProcessing, m_ClassName: "PostProcessVolume" };
                bool isPpv2Layer = script is { m_Namespace: PostProcessing, m_ClassName: "PostProcessLayer" };
                bool isPpv1Behaviour = script is { m_Namespace: "UnityEngine.PostProcessing", m_ClassName: "PostProcessingBehaviour" };
                var (groups, bindings) = GetLayouts(file, script);
                if (!isPpv2Vol && !isPpv2Layer && !isPpv1Behaviour && groups == null && bindings.Length == 0) continue;
                comp ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
                if (comp.m_Enabled == 0 || comp.m_GameObject.IsNull) continue;

                var owner = Resolve(file, comp.m_GameObject);
                bool ownerActive = IsActive(owner);
                if (ownerActive && isPpv2Vol)
                {
                    ppv2Volumes.Add(comp);
                }
                else if (ownerActive && isPpv1Behaviour)
                {
                    ppv1Behaviours.Add(comp);
                }
                else if (ownerActive && isPpv2Layer)
                {
                    try
                    {
                        if (TryReadFields(comp, script, out var layerFields) && layerFields != null)
                        {
                            uint layerMask = ReadBitField(layerFields, "volumeLayer", uint.MaxValue);
                            Vec3? trigger = null;
                            if (layerFields.Contains("volumeTrigger"))
                            {
                                var trigPtr = Pointer<Transform>(layerFields["volumeTrigger"], file);
                                if (!trigPtr.IsNull)
                                {
                                    var trigTr = Resolve(file, trigPtr);
                                    var ownTr = TransformOf(owner);
                                    if (trigTr.assetsFile != ownTr.assetsFile || trigTr.m_PathID != ownTr.m_PathID)
                                        trigger = World(trigTr).Translation;
                                }
                            }
                            bool stopNaN = ReadOptionalFlag(layerFields, "stopNaNPropagation", false);
                            int aaMode = ReadOptionalInt(layerFields, "antialiasingMode", 0);
                            bool? fogEnabled = null;
                            bool? fogExcludeSky = null;
                            if (layerFields.Contains("fog") && layerFields["fog"] is IDictionary fogDict)
                            {
                                fogEnabled = ReadOptionalFlag(fogDict, "enabled", true);
                                fogExcludeSky = ReadOptionalFlag(fogDict, "excludeSkybox", true);
                            }
                            cameraLayersByOwner[(file, owner.m_PathID)] = (layerMask, trigger, stopNaN, fogExcludeSky, fogEnabled, aaMode);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
                    {
                        Logger.Warning($"Built-in PostProcessLayer skipped: {ex.Message}");
                    }
                }
                if ((groups != null || bindings.Length > 0) && ownerActive)
                {
                    if (groups != null) ReadGroupSelector(comp, script, groups, selectors);
                    if (bindings.Length > 0) ReadShaderVectors(comp, script, bindings, vectors);
                }
            }
        }

        bool? defaultFogEnabled = null;
        bool? defaultFogExcludeSkybox = null;
        for (int i = 0; i < sources.Count; i++)
        {
            var src = sources[i];
            if (cameraLayersByOwner.TryGetValue((src.Owner.assetsFile, src.Owner.m_PathID), out var ppl))
            {
                cameras[i] = cameras[i] with
                {
                    Grading = new Scene3DCameraGrading(ppl.LayerMask, ppl.TriggerUnity),
                    RenderPostProcessing = true,
                    StopNaN = ppl.StopNaN,
                    AntialiasingMode = ppl.AaMode
                };
                if (!defaultFogEnabled.HasValue && (ppl.FogEnabled.HasValue || ppl.ExcludeSkyboxFog.HasValue))
                {
                    defaultFogEnabled = ppl.FogEnabled;
                    defaultFogExcludeSkybox = ppl.ExcludeSkyboxFog;
                }
            }
        }

        selectorsOut = selectors.ToArray();
        vectorsOut = vectors;
        highlightsOut = highlights;

        var bases = cameras.Where(c => c.IsActive && !c.IsOverlay).ToArray();
        var tagged = bases.Where(c => c.IsMain).ToArray();
        var inspection = tagged.Length == 1 ? tagged[0] : bases.Length == 1 ? bases[0] : null;
        var inspectionGrading = inspection?.Grading ?? new Scene3DCameraGrading(uint.MaxValue, null);

        var resolvedVolumes = new List<Scene3DColorVolume>();
        bool anyHdrGrading = false;
        bool isPpv1 = false;

        if (ppv2Volumes.Count > 0)
        {
            var ppv2 = ReadLegacyPostProcessVolumes(ppv2Volumes, out anyHdrGrading);
            resolvedVolumes.AddRange(ppv2);
        }

        if (ppv1Behaviours.Count > 0)
        {
            // Scope PPv1 PostProcessingBehaviour to its owning camera (preferring the active inspection/main camera)
            // rather than blending unrelated per-camera PPv1 profiles globally.
            MonoBehaviour? chosenPpv1 = null;
            if (inspection != null)
            {
                for (int si = 0; si < sources.Count; si++)
                {
                    var src = sources[si];
                    if (src.Info.Source != inspection.Source) continue;
                    chosenPpv1 = ppv1Behaviours.FirstOrDefault(b =>
                        b.assetsFile == src.Owner.assetsFile && b.m_GameObject.m_FileID == 0 && b.m_GameObject.m_PathID == src.Owner.m_PathID);
                    break;
                }
            }
            chosenPpv1 ??= ppv1Behaviours.Count == 1 ? ppv1Behaviours[0] : null;
            if (chosenPpv1 != null)
            {
                var ppv1 = ReadPostProcessingV1Volumes([chosenPpv1]);
                if (ppv1.Length > 0)
                {
                    isPpv1 = resolvedVolumes.Count == 0;
                    if (inspection != null)
                    {
                        for (int ci = 0; ci < cameras.Length; ci++)
                        {
                            if (cameras[ci].Source == inspection.Source)
                            {
                                cameras[ci] = cameras[ci] with
                                {
                                    RenderPostProcessing = true,
                                    Grading = cameras[ci].Grading ?? inspectionGrading
                                };
                                break;
                            }
                        }
                    }
                    resolvedVolumes.AddRange(ppv1);
                }
            }
        }

        Scene3DColorVolume? builtInDefaultProfile = (defaultFogEnabled.HasValue || defaultFogExcludeSkybox.HasValue)
            ? new Scene3DColorVolume(1f, 0f, null, null, null, null, null)
            {
                IsGlobal = true,
                Fog = new Scene3DFogOverride(Enabled: defaultFogEnabled, ExcludeSkybox: defaultFogExcludeSkybox)
            }
            : null;

        if (resolvedVolumes.Count == 0 && builtInDefaultProfile == null)
        {
            return null;
        }

        return new Scene3DCameraVolumeStack(anyHdrGrading, inspectionGrading, resolvedVolumes)
        {
            DefaultProfile = builtInDefaultProfile,
            PipelineFamilyName = "Built-in",
            PipelineMajorVersion = isPpv1 ? 1 : 2,
            PipelineMinorVersion = 0
        };
    }

    private Scene3DColorVolume[] ReadPostProcessingV1Volumes(List<MonoBehaviour> behaviours)
    {
        var volumes = new List<Scene3DColorVolume>();
        foreach (var behaviour in behaviours)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var script = Script(behaviour);
                if (!TryReadFields(behaviour, script, out var fields) || fields == null) continue;
                if (!fields.Contains("profile")) continue;
                var profilePtr = Pointer<MonoBehaviour>(fields["profile"], behaviour.assetsFile);
                if (profilePtr.IsNull) continue;
                var profileObj = Resolve(behaviour.assetsFile, profilePtr);
                var profileScript = Script(profileObj);
                if (!TryReadFields(profileObj, profileScript, out var pf) || pf == null) continue;
                var owner = Resolve(behaviour.assetsFile, behaviour.m_GameObject);
                var vol = ReadPostProcessingV1Profile(profileObj.assetsFile, pf, owner.m_Layer);
                if (vol != null) volumes.Add(vol);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"Built-in PostProcessingBehaviour skipped: {ex.Message}");
            }
        }
        return volumes.ToArray();
    }

    private Scene3DColorVolume? ReadPostProcessingV1Profile(SerializedFile file, IDictionary pf, int layer)
    {
        float? exposure = null, contrast = null, saturation = null, hueShift = null;
        Scene3DTonemapping? tonemapping = null;
        Scene3DUrpBloomOverride? bloom = null;
        Scene3DUrpVignetteOverride? vignette = null;
        Scene3DUrpWhiteBalanceOverride? whiteBalance = null;
        Scene3DChannelMixerOverride? channelMixer = null;
        Scene3DUrpLiftGammaGainOverride? lgg = null;
        Scene3DExposureOverride? autoExp = null;
        Scene3DAmbientOcclusionOverride? ao = null;
        Scene3DChromaticAberrationOverride? ca = null;
        Scene3DFilmGrainOverride? grain = null;
        Scene3DDofOverride? dof = null;
        Scene3DMotionBlurOverride? mb = null;
        Scene3DColorLookupOverride? lut = null;

        if (pf.Contains("bloom") && pf["bloom"] is IDictionary bDict && ReadOptionalFlag(bDict, "m_Enabled", false)
            && bDict.Contains("m_Settings") && bDict["m_Settings"] is IDictionary bs && bs.Contains("bloom") && bs["bloom"] is IDictionary bl)
        {
            var dirtPtr = bs.Contains("lensDirt") && bs["lensDirt"] is IDictionary ld && ld.Contains("texture")
                ? Pointer<Texture>(ld["texture"], file) : new PPtr<Texture>(0, 0, file);
            float? dirtInt = bs.Contains("lensDirt") && bs["lensDirt"] is IDictionary ld2
                ? ReadOptionalFloat(ld2, "intensity", 0f) : null;
            bloom = new Scene3DUrpBloomOverride(
                Enabled: true,
                Threshold: ReadOptionalFloat(bl, "threshold", 1.1f),
                Intensity: ReadOptionalFloat(bl, "intensity", 0f))
            {
                SoftKnee = ReadOptionalFloat(bl, "softKnee", 0.5f),
                Diffusion = ReadOptionalFloat(bl, "radius", 4f),
                DirtTexture = dirtPtr.IsNull ? null : ResolveTextureRef(file, dirtPtr),
                DirtIntensity = dirtInt
            };
        }

        if (pf.Contains("colorGrading") && pf["colorGrading"] is IDictionary cgDict && ReadOptionalFlag(cgDict, "m_Enabled", false)
            && cgDict.Contains("m_Settings") && cgDict["m_Settings"] is IDictionary cgs)
        {
            if (cgs.Contains("tonemapping") && cgs["tonemapping"] is IDictionary tm)
            {
                int tmIdx = ReadOptionalInt(tm, "tonemapper", 0);
                tonemapping = tmIdx switch { 1 => Scene3DTonemapping.Aces, 2 => Scene3DTonemapping.Neutral, _ => Scene3DTonemapping.None };
            }
            if (cgs.Contains("basic") && cgs["basic"] is IDictionary basic)
            {
                exposure = ReadOptionalFloat(basic, "postExposure", 0f);
                whiteBalance = new Scene3DUrpWhiteBalanceOverride(
                    ReadOptionalFloat(basic, "temperature", 0f),
                    ReadOptionalFloat(basic, "tint", 0f));
                hueShift = ReadOptionalFloat(basic, "hueShift", 0f);
                saturation = (ReadOptionalFloat(basic, "saturation", 1f) - 1f) * 100f;
                contrast = (ReadOptionalFloat(basic, "contrast", 1f) - 1f) * 100f;
            }
            if (cgs.Contains("channelMixer") && cgs["channelMixer"] is IDictionary cm)
            {
                var r = ReadVec3(cm, "red", Vec3.UnitX);
                var g = ReadVec3(cm, "green", Vec3.UnitY);
                var b = ReadVec3(cm, "blue", Vec3.UnitZ);
                channelMixer = new Scene3DChannelMixerOverride(r.X, r.Y, r.Z, g.X, g.Y, g.Z, b.X, b.Y, b.Z);
            }
            if (cgs.Contains("colorWheels") && cgs["colorWheels"] is IDictionary cw && cw.Contains("linear") && cw["linear"] is IDictionary lin)
            {
                var lf = ReadColorRgba(lin, "lift", new Vec4(1f, 1f, 1f, 0f));
                var gm = ReadColorRgba(lin, "gamma", new Vec4(1f, 1f, 1f, 0f));
                var gn = ReadColorRgba(lin, "gain", new Vec4(1f, 1f, 1f, 0f));
                lgg = new Scene3DUrpLiftGammaGainOverride(lf, gm, gn);
            }
        }

        if (pf.Contains("eyeAdaptation") && pf["eyeAdaptation"] is IDictionary ea && ReadOptionalFlag(ea, "m_Enabled", false)
            && ea.Contains("m_Settings") && ea["m_Settings"] is IDictionary eas)
        {
            autoExp = new Scene3DExposureOverride(
                IsAutoExposure: true,
                MinLuminance: ReadOptionalFloat(eas, "logMin", -8f),
                MaxLuminance: ReadOptionalFloat(eas, "logMax", 4f),
                KeyValue: ReadOptionalFloat(eas, "keyValue", 0.25f),
                AdaptationMode: ReadOptionalInt(eas, "adaptationType", 0),
                SpeedUp: ReadOptionalFloat(eas, "speedUp", 2f),
                SpeedDown: ReadOptionalFloat(eas, "speedDown", 1f),
                Filtering: new Vec2(ReadOptionalFloat(eas, "lowPercent", 45f), ReadOptionalFloat(eas, "highPercent", 95f)));
        }

        if (pf.Contains("ambientOcclusion") && pf["ambientOcclusion"] is IDictionary aoDict && ReadOptionalFlag(aoDict, "m_Enabled", false)
            && aoDict.Contains("m_Settings") && aoDict["m_Settings"] is IDictionary aos)
        {
            ao = new Scene3DAmbientOcclusionOverride(
                Enabled: true,
                Mode: 0,
                Intensity: ReadOptionalFloat(aos, "intensity", 1f),
                Radius: ReadOptionalFloat(aos, "radius", 0.3f),
                StepCount: ReadOptionalInt(aos, "sampleCount", 10));
        }

        if (pf.Contains("vignette") && pf["vignette"] is IDictionary vgDict && ReadOptionalFlag(vgDict, "m_Enabled", false)
            && vgDict.Contains("m_Settings") && vgDict["m_Settings"] is IDictionary vgs)
        {
            var maskPtr = vgs.Contains("mask") ? Pointer<Texture>(vgs["mask"], file) : new PPtr<Texture>(0, 0, file);
            vignette = new Scene3DUrpVignetteOverride(
                Enabled: true,
                ColorLinear: ReadColorRgbSrgbToLinear(vgs, "color", Vec3.Zero),
                Center: ReadVec2(vgs, "center", new Vec2(0.5f, 0.5f)),
                Intensity: ReadOptionalFloat(vgs, "intensity", 0f),
                Smoothness: ReadOptionalFloat(vgs, "smoothness", 0.2f),
                Rounded: ReadOptionalFlag(vgs, "rounded", false))
            {
                Mode = ReadOptionalInt(vgs, "mode", 0),
                Roundness = ReadOptionalFloat(vgs, "roundness", 1f),
                Opacity = ReadOptionalFloat(vgs, "opacity", 1f),
                MaskTexture = maskPtr.IsNull ? null : ResolveTextureRef(file, maskPtr)
            };
        }

        if (pf.Contains("chromaticAberration") && pf["chromaticAberration"] is IDictionary caDict && ReadOptionalFlag(caDict, "m_Enabled", false)
            && caDict.Contains("m_Settings") && caDict["m_Settings"] is IDictionary cas)
        {
            var lutPtr = cas.Contains("spectralTexture") ? Pointer<Texture>(cas["spectralTexture"], file) : new PPtr<Texture>(0, 0, file);
            ca = new Scene3DChromaticAberrationOverride(
                Intensity: ReadOptionalFloat(cas, "intensity", 0f),
                SpectralLut: lutPtr.IsNull ? null : ResolveTextureRef(file, lutPtr));
        }

        if (pf.Contains("grain") && pf["grain"] is IDictionary gDict && ReadOptionalFlag(gDict, "m_Enabled", false)
            && gDict.Contains("m_Settings") && gDict["m_Settings"] is IDictionary gs)
        {
            grain = new Scene3DFilmGrainOverride(
                Intensity: ReadOptionalFloat(gs, "intensity", 0f),
                Response: ReadOptionalFloat(gs, "luminanceContribution", 0.8f),
                Size: ReadOptionalFloat(gs, "size", 1f),
                Colored: ReadOptionalFlag(gs, "colored", true));
        }

        if (pf.Contains("depthOfField") && pf["depthOfField"] is IDictionary dDict && ReadOptionalFlag(dDict, "m_Enabled", false)
            && dDict.Contains("m_Settings") && dDict["m_Settings"] is IDictionary ds)
        {
            dof = new Scene3DDofOverride(
                Mode: 2,
                FocusDistance: ReadOptionalFloat(ds, "focusDistance", 10f),
                Aperture: ReadOptionalFloat(ds, "aperture", 5.6f),
                FocalLength: ReadOptionalFloat(ds, "focalLength", 50f));
        }

        if (pf.Contains("motionBlur") && pf["motionBlur"] is IDictionary mDict && ReadOptionalFlag(mDict, "m_Enabled", false)
            && mDict.Contains("m_Settings") && mDict["m_Settings"] is IDictionary ms)
        {
            mb = new Scene3DMotionBlurOverride(
                ShutterAngle: ReadOptionalFloat(ms, "shutterAngle", 270f),
                SampleCount: ReadOptionalInt(ms, "sampleCount", 10));
        }

        if (pf.Contains("userLut") && pf["userLut"] is IDictionary uDict && ReadOptionalFlag(uDict, "m_Enabled", false)
            && uDict.Contains("m_Settings") && uDict["m_Settings"] is IDictionary us && us.Contains("lut"))
        {
            var lutPtr = Pointer<Texture>(us["lut"], file);
            if (!lutPtr.IsNull)
            {
                lut = new Scene3DColorLookupOverride(
                    ResolveTextureRef(file, lutPtr),
                    ReadOptionalFloat(us, "contribution", 1f),
                    IsLogHdr: false,
                    Is3D: false);
            }
        }

        var vol = new Scene3DColorVolume(1f, 0f, null, exposure, contrast, saturation, tonemapping)
        {
            Layer = layer,
            IsGlobal = true,
            HueShift = hueShift,
            Bloom = bloom,
            Vignette = vignette,
            WhiteBalance = whiteBalance,
            ChannelMixer = channelMixer,
            LiftGammaGain = lgg,
            Exposure = autoExp,
            AmbientOcclusion = ao,
            ChromaticAberration = ca,
            FilmGrain = grain,
            DepthOfField = dof,
            MotionBlur = mb,
            ColorLookup = lut
        };
        return vol.HasAnyOverride ? vol : null;
    }

    private Scene3DColorVolume[] ReadLegacyPostProcessVolumes(List<MonoBehaviour> components, out bool anyHdrGrading)
    {
        anyHdrGrading = false;
        var volumes = new List<(float Priority, Scene3DColorVolume Volume)>();
        foreach (var behaviour in components)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var file = behaviour.assetsFile;
                var owner = Resolve(file, behaviour.m_GameObject);
                var activation = ReadActivation(owner);
                if (!activation.Active) continue;

                LegacyPostProcessVolumeData ppVol;
                var script = Script(behaviour);
                if (TryReadFields(behaviour, script, out var fields) && fields != null)
                {
                    if (!LegacySrpStrippedDecoders.TryDecodeLegacyPostProcessVolume(fields, out ppVol))
                        continue;
                }
                else
                {
                    byte[] body = ReadBinaryBody(behaviour, static (reader, end) =>
                        reader.ReadBytes(checked((int)(end - reader.Position))));
                    if (!LegacySrpStrippedDecoders.TryDecodeLegacyPostProcessVolume(body, out ppVol))
                        continue;
                }

                float weight = float.IsFinite(ppVol.Weight) ? Math.Clamp(ppVol.Weight, 0f, 1f) : 0f;
                if (weight <= 0f || ppVol.SharedProfile.IsNull)
                    continue;

                Scene3DVolumeCollider[]? colliders = null;
                if (!ppVol.IsGlobal)
                {
                    colliders = ReadLocalColliders(owner);
                    if (colliders.Length == 0)
                        continue;
                }

                float safePriority = float.IsFinite(ppVol.Priority) ? ppVol.Priority : 0f;
                var profileObj = Resolve(file, new PPtr<MonoBehaviour>(ppVol.SharedProfile.FileId, ppVol.SharedProfile.PathId, file));
                var volume = ReadLegacyPostProcessProfile(profileObj, weight, MathF.Max(0f, ppVol.BlendDistance), out bool volHdr);
                if (volume == null) continue;
                anyHdrGrading |= volHdr;
                volumes.Add((safePriority, volume with
                {
                    Colliders = colliders,
                    Layer = owner.m_Layer,
                    Priority = safePriority,
                    IsGlobal = ppVol.IsGlobal,
                    Groups = activation.Groups
                }));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"PPv2 PostProcessVolume '{behaviour.assetsFile.fileName}#{behaviour.m_PathID}' skipped: {ex.Message}");
            }
        }
        return volumes.OrderBy(v => v.Priority).Select(v => v.Volume).ToArray();
    }

    private Scene3DColorVolume? ReadLegacyPostProcessProfile(MonoBehaviour profile, float weight, float blendDistance, out bool usesHdrGrading)
    {
        usesHdrGrading = false;
        var script = Script(profile);
        var settingPtrs = new List<SerializedPPtrRef>();
        if (TryReadFields(profile, script, out var profileFields) && profileFields != null)
        {
            if (profileFields.Contains("settings") && profileFields["settings"] is IList list)
            {
                foreach (var item in list)
                {
                    var p = Pointer<MonoBehaviour>(item, profile.assetsFile);
                    if (!p.IsNull) settingPtrs.Add(new SerializedPPtrRef(p.m_FileID, p.m_PathID));
                }
            }
        }
        else
        {
            byte[] profileBody = ReadBinaryBody(profile, static (reader, end) =>
                reader.ReadBytes(checked((int)(end - reader.Position))));
            if (!LegacySrpStrippedDecoders.TryDecodeLegacyPostProcessProfile(profileBody, out var decodedProfile))
                return null;
            settingPtrs.AddRange(decodedProfile.Settings);
        }

        float? exposure = null, contrast = null, saturation = null, hueShift = null;
        Vec3? colorFilter = null;
        Scene3DTonemapping? tonemapping = null;
        Scene3DTonemappingCustomParams? tonemappingCustom = null;
        Scene3DUrpBloomOverride? bloom = null;
        Scene3DUrpVignetteOverride? vignette = null;
        Scene3DUrpWhiteBalanceOverride? whiteBalance = null;
        Scene3DUrpLiftGammaGainOverride? lgg = null;
        Scene3DChannelMixerOverride? channelMixer = null;
        Scene3DColorCurvesOverride? colorCurves = null;
        Scene3DColorLookupOverride? colorLookup = null;
        Scene3DExposureOverride? autoExposure = null;
        Scene3DAmbientOcclusionOverride? ao = null;
        Scene3DScreenSpaceReflectionOverride? ssr = null;
        Scene3DFilmGrainOverride? grain = null;
        Scene3DChromaticAberrationOverride? chromatic = null;
        Scene3DLensDistortionOverride? lensDistortion = null;
        Scene3DDofOverride? dof = null;
        Scene3DMotionBlurOverride? motionBlur = null;

        foreach (var sref in settingPtrs)
        {
            if (sref.IsNull) continue;
            try
            {
                var comp = Resolve(profile.assetsFile, new PPtr<MonoBehaviour>(sref.FileId, sref.PathId, profile.assetsFile));
                var compScript = Script(comp);
                if (TryReadFields(comp, compScript, out var fields) && fields != null)
                {
                    if (fields.Contains("active") && !ReadOptionalFlag(fields, "active", false)) continue;
                    switch (compScript.m_ClassName)
                    {
                        case "ColorGrading":
                            if (ReadOptionalIntOverride(fields, "gradingMode") is 1) usesHdrGrading = true;
                            if (ReadOptionalFloatOverride(fields, "postExposure") is { } pe) exposure = pe;
                            if (ReadOptionalFloatOverride(fields, "contrast") is { } ct) contrast = ct;
                            if (ReadColorRgbOverride(fields, "colorFilter") is { } cf) colorFilter = cf;
                            if (ReadOptionalFloatOverride(fields, "hueShift") is { } hs) hueShift = hs;
                            if (ReadOptionalFloatOverride(fields, "saturation") is { } sat) saturation = sat;
                            if (ReadOptionalIntOverride(fields, "tonemapper") is { } tmVal)
                            {
                                tonemapping = tmVal switch
                                {
                                    0 => Scene3DTonemapping.None,
                                    1 => Scene3DTonemapping.Neutral,
                                    2 => Scene3DTonemapping.Aces,
                                    3 => Scene3DTonemapping.Custom,
                                    _ => tonemapping
                                };
                            }
                            var toeStr = ReadOptionalFloatOverride(fields, "toneCurveToeStrength");
                            var toeLen = ReadOptionalFloatOverride(fields, "toneCurveToeLength");
                            var shStr = ReadOptionalFloatOverride(fields, "toneCurveShoulderStrength");
                            var shLen = ReadOptionalFloatOverride(fields, "toneCurveShoulderLength");
                            var shAng = ReadOptionalFloatOverride(fields, "toneCurveShoulderAngle");
                            var tGamma = ReadOptionalFloatOverride(fields, "toneCurveGamma");
                            var extLut = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "externalLut");
                            var ldrLut = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "ldrLut");
                            var ldrLutContrib = ReadOptionalFloatOverride(fields, "ldrLutContribution");
                            if (toeStr.HasValue || toeLen.HasValue || shStr.HasValue || shLen.HasValue || shAng.HasValue || tGamma.HasValue || extLut.HasValue)
                            {
                                tonemappingCustom = new Scene3DTonemappingCustomParams(
                                    toeStr ?? 0f, toeLen ?? 0.5f, shStr ?? 0f, shLen ?? 0.5f, shAng ?? 0f, tGamma ?? 1f,
                                    extLut ?? Scene3DAssetRef.Empty, 1f)
                                {
                                    LutTextureOverride = extLut
                                };
                            }
                            if (ldrLut.HasValue || ldrLutContrib.HasValue)
                            {
                                colorLookup = new Scene3DColorLookupOverride(ldrLut, ldrLutContrib, IsLogHdr: false, Is3D: false);
                            }
                            else if (extLut is { IsValid: true })
                            {
                                colorLookup = new Scene3DColorLookupOverride(extLut, 1f, IsLogHdr: true, Is3D: false);
                            }
                            var wbTemp = ReadOptionalFloatOverride(fields, "temperature");
                            var wbTint = ReadOptionalFloatOverride(fields, "tint");
                            if (wbTemp.HasValue || wbTint.HasValue)
                                whiteBalance = new Scene3DUrpWhiteBalanceOverride(wbTemp, wbTint);
                            var lf = ReadOptionalVec4Override(fields, "lift");
                            var gm = ReadOptionalVec4Override(fields, "gamma");
                            var gn = ReadOptionalVec4Override(fields, "gain");
                            if (lf.HasValue || gm.HasValue || gn.HasValue)
                                lgg = new Scene3DUrpLiftGammaGainOverride(lf, gm, gn);
                            float? MixPct(string key) => ReadOptionalFloatOverride(fields, key) is { } v ? v * 0.01f : null;
                            var cmOv = new Scene3DChannelMixerOverride(
                                MixPct("mixerRedOutRedIn"), MixPct("mixerRedOutGreenIn"), MixPct("mixerRedOutBlueIn"),
                                MixPct("mixerGreenOutRedIn"), MixPct("mixerGreenOutGreenIn"), MixPct("mixerGreenOutBlueIn"),
                                MixPct("mixerBlueOutRedIn"), MixPct("mixerBlueOutGreenIn"), MixPct("mixerBlueOutBlueIn"));
                            if (cmOv.HasAnyOverride) channelMixer = cmOv;
                            var ccOv = new Scene3DColorCurvesOverride(
                                Master: ReadTextureCurveOverride(fields, "masterCurve", loop: false, zeroValue: 0f),
                                Red: ReadTextureCurveOverride(fields, "redCurve", loop: false, zeroValue: 0f),
                                Green: ReadTextureCurveOverride(fields, "greenCurve", loop: false, zeroValue: 0f),
                                Blue: ReadTextureCurveOverride(fields, "blueCurve", loop: false, zeroValue: 0f),
                                HueVsHue: ReadTextureCurveOverride(fields, "hueVsHueCurve", loop: true, zeroValue: 0.5f),
                                HueVsSat: ReadTextureCurveOverride(fields, "hueVsSatCurve", loop: true, zeroValue: 0.5f),
                                SatVsSat: ReadTextureCurveOverride(fields, "satVsSatCurve", loop: false, zeroValue: 0.5f),
                                LumVsSat: ReadTextureCurveOverride(fields, "lumVsSatCurve", loop: false, zeroValue: 0.5f));
                            if (ccOv.HasAnyOverride) colorCurves = ccOv;
                            break;
                        case "Bloom":
                            var ppv2Bloom = new Scene3DUrpBloomOverride(
                                Enabled: true,
                                Threshold: ReadOptionalFloatOverride(fields, "threshold"),
                                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                                Clamp: ReadOptionalFloatOverride(fields, "clamp"),
                                TintLinear: ReadColorRgbSrgbToLinearOverride(fields, "color"))
                            {
                                SoftKnee = ReadOptionalFloatOverride(fields, "softKnee"),
                                Diffusion = ReadOptionalFloatOverride(fields, "diffusion"),
                                AnamorphicRatio = ReadOptionalFloatOverride(fields, "anamorphicRatio"),
                                FastMode = ReadOptionalBoolOverride(fields, "fastMode"),
                                DirtTexture = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "dirtTexture"),
                                DirtIntensity = ReadOptionalFloatOverride(fields, "dirtIntensity")
                            };
                            if (ppv2Bloom.HasAnyOverride) bloom = ppv2Bloom;
                            break;
                        case "AutoExposure":
                            var aeOv = new Scene3DExposureOverride(
                                IsAutoExposure: true,
                                MinLuminance: ReadOptionalFloatOverride(fields, "minLuminance"),
                                MaxLuminance: ReadOptionalFloatOverride(fields, "maxLuminance"),
                                KeyValue: ReadOptionalFloatOverride(fields, "keyValue"),
                                AdaptationMode: ReadOptionalIntOverride(fields, "eyeAdaptation"),
                                SpeedUp: ReadOptionalFloatOverride(fields, "speedUp"),
                                SpeedDown: ReadOptionalFloatOverride(fields, "speedDown"),
                                Filtering: ReadOptionalVec2Override(fields, "filtering"));
                            if (aeOv.HasAnyOverride) autoExposure = aeOv;
                            break;
                        case "AmbientOcclusion":
                            var aoOv = new Scene3DAmbientOcclusionOverride(
                                Enabled: true,
                                Mode: ReadOptionalIntOverride(fields, "mode"),
                                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                                Radius: ReadOptionalFloatOverride(fields, "radius"),
                                ThicknessModifier: ReadOptionalFloatOverride(fields, "thicknessModifier"),
                                ColorLinear: ReadColorRgbSrgbToLinearOverride(fields, "color"),
                                Quality: ReadOptionalIntOverride(fields, "quality"));
                            if (aoOv.HasAnyOverride) ao = aoOv;
                            break;
                        case "ScreenSpaceReflections":
                            var ssrOv = new Scene3DScreenSpaceReflectionOverride(
                                Enabled: true,
                                Algorithm: ReadOptionalIntOverride(fields, "preset"),
                                MaxRaySteps: ReadOptionalIntOverride(fields, "maximumIterationCount"),
                                ObjectThickness: ReadOptionalFloatOverride(fields, "thickness"),
                                MaxRayDistance: ReadOptionalFloatOverride(fields, "maximumMarchDistance"),
                                ScreenFadeDistance: ReadOptionalFloatOverride(fields, "distanceFade"));
                            if (ssrOv.HasAnyOverride) ssr = ssrOv;
                            break;
                        case "Vignette":
                            var vigOv = new Scene3DUrpVignetteOverride(
                                Enabled: true,
                                ColorLinear: ReadColorRgbSrgbToLinearOverride(fields, "color"),
                                Center: ReadOptionalVec2Override(fields, "center"),
                                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                                Smoothness: ReadOptionalFloatOverride(fields, "smoothness"),
                                Rounded: ReadOptionalBoolOverride(fields, "rounded"))
                            {
                                Mode = ReadOptionalIntOverride(fields, "mode"),
                                Roundness = ReadOptionalFloatOverride(fields, "roundness"),
                                Opacity = ReadOptionalFloatOverride(fields, "opacity"),
                                MaskTexture = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "mask")
                            };
                            if (vigOv.HasAnyOverride) vignette = vigOv;
                            break;
                        case "Grain":
                            var gOv = new Scene3DFilmGrainOverride(
                                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                                Response: ReadOptionalFloatOverride(fields, "lumContrib"),
                                Size: ReadOptionalFloatOverride(fields, "size"),
                                Colored: ReadOptionalBoolOverride(fields, "colored"));
                            if (gOv.HasAnyOverride) grain = gOv;
                            break;
                        case "ChromaticAberration":
                            var caOv = new Scene3DChromaticAberrationOverride(
                                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                                SpectralLut: ReadOptionalTextureRefOverride(comp.assetsFile, fields, "spectralLut"));
                            if (caOv.HasAnyOverride) chromatic = caOv;
                            break;
                        case "LensDistortion":
                            float? cx = ReadOptionalFloatOverride(fields, "centerX");
                            float? cy = ReadOptionalFloatOverride(fields, "centerY");
                            var ldOv = new Scene3DLensDistortionOverride(
                                Intensity: ReadOptionalFloatOverride(fields, "intensity") is { } li ? li * 0.01f : null,
                                XMultiplier: ReadOptionalFloatOverride(fields, "intensityX"),
                                YMultiplier: ReadOptionalFloatOverride(fields, "intensityY"),
                                Center: cx.HasValue || cy.HasValue ? new Vec2(cx ?? 0f, cy ?? 0f) : null,
                                Scale: ReadOptionalFloatOverride(fields, "scale"));
                            if (ldOv.HasAnyOverride) lensDistortion = ldOv;
                            break;
                        case "DepthOfField":
                            var dOv = new Scene3DDofOverride(
                                Mode: 2,
                                FocusDistance: ReadOptionalFloatOverride(fields, "focusDistance"),
                                Aperture: ReadOptionalFloatOverride(fields, "aperture"),
                                FocalLength: ReadOptionalFloatOverride(fields, "focalLength"));
                            if (dOv.HasAnyOverride) dof = dOv;
                            break;
                        case "MotionBlur":
                            var mOv = new Scene3DMotionBlurOverride(
                                ShutterAngle: ReadOptionalFloatOverride(fields, "shutterAngle"),
                                SampleCount: ReadOptionalIntOverride(fields, "sampleCount"));
                            if (mOv.HasAnyOverride) motionBlur = mOv;
                            break;
                    }
                }
                else
                {
                    ReadStrippedPpv2Effect(comp, compScript.m_ClassName, ref exposure, ref contrast, ref saturation, ref hueShift,
                        ref colorFilter, ref tonemapping, ref bloom, ref vignette, ref grain, ref chromatic, ref dof, ref motionBlur,
                        ref autoExposure, ref colorLookup, ref usesHdrGrading);
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"PPv2 PostProcessEffectSettings skipped: {ex.Message}");
            }
        }

        var vol = new Scene3DColorVolume(weight, blendDistance, null, exposure, contrast, saturation, tonemapping)
        {
            ColorFilter = colorFilter,
            HueShift = hueShift,
            TonemappingCustom = tonemappingCustom,
            Bloom = bloom,
            Vignette = vignette,
            WhiteBalance = whiteBalance,
            LiftGammaGain = lgg,
            ChannelMixer = channelMixer,
            ColorCurves = colorCurves,
            ColorLookup = colorLookup,
            Exposure = autoExposure,
            AmbientOcclusion = ao,
            ScreenSpaceReflection = ssr,
            FilmGrain = grain,
            ChromaticAberration = chromatic,
            LensDistortion = lensDistortion,
            DepthOfField = dof,
            MotionBlur = motionBlur
        };
        return vol.HasAnyOverride ? vol : null;
    }

    private readonly record struct StrippedPpv2EffectResult(
        bool Matched,
        bool UsesHdrGrading = false,
        Scene3DTonemapping? Tonemapping = null,
        Scene3DAssetRef? ExternalLut = null,
        Scene3DUrpBloomOverride? Bloom = null,
        Scene3DUrpVignetteOverride? Vignette = null,
        Scene3DFilmGrainOverride? Grain = null,
        Scene3DChromaticAberrationOverride? Chromatic = null,
        Scene3DDofOverride? DepthOfField = null,
        Scene3DMotionBlurOverride? MotionBlur = null,
        Scene3DExposureOverride? AutoExposure = null);

    private void ReadStrippedPpv2Effect(
        MonoBehaviour comp,
        string className,
        ref float? exposure,
        ref float? contrast,
        ref float? saturation,
        ref float? hueShift,
        ref Vec3? colorFilter,
        ref Scene3DTonemapping? tonemapping,
        ref Scene3DUrpBloomOverride? bloom,
        ref Scene3DUrpVignetteOverride? vignette,
        ref Scene3DFilmGrainOverride? grain,
        ref Scene3DChromaticAberrationOverride? chromatic,
        ref Scene3DDofOverride? dof,
        ref Scene3DMotionBlurOverride? motionBlur,
        ref Scene3DExposureOverride? autoExposure,
        ref Scene3DColorLookupOverride? colorLookup,
        ref bool usesHdrGrading)
    {
        var file = comp.assetsFile;
        var parsed = ReadBinaryBody(comp, (reader, end) =>
        {
            // PPv2 PostProcessEffectSettings header: active(4B aligned bool), enabled(BoolParameter: 4B ov + 4B val). No displayName.
            if (end - reader.Position < 12) return default;
            if (!TryReadSafeAlignedBool(reader, end, out bool active) || !active) return default;
            if (!TryReadSafeBoolParamStrict(reader, end, out bool? enabledVal)) return default;
            if (enabledVal is false) return default;

            switch (className)
            {
                case "Bloom" when end - reader.Position >= 72:
                {
                    if (!TryReadSafeFloatParam(reader, end, out float? intensity)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? threshold)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? softKnee)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? clamp)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? diffusion)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? anamorphic)) return default;
                    if (!TryReadSafeColorRgbParam(reader, end, out Vec3? colorSrgb)) return default;
                    bool? fastMode = null;
                    if (end - reader.Position >= 8 && !TryReadSafeBoolParamStrict(reader, end, out fastMode)) return default;
                    Scene3DAssetRef? dirtTex = null;
                    if (end - reader.Position >= 16 && !TryReadSafeTextureRefParam(file, reader, end, out dirtTex)) return default;
                    float? dirtInt = null;
                    if (end - reader.Position >= 8 && !TryReadSafeFloatParam(reader, end, out dirtInt)) return default;
                    Vec3? colorLin = colorSrgb is { } c ? new Vec3(SrgbToLinearChannel(c.X), SrgbToLinearChannel(c.Y), SrgbToLinearChannel(c.Z)) : null;
                    var ov = new Scene3DUrpBloomOverride(true, threshold, intensity, null, clamp, colorLin)
                    {
                        SoftKnee = softKnee,
                        Diffusion = diffusion,
                        AnamorphicRatio = anamorphic,
                        FastMode = fastMode,
                        DirtTexture = dirtTex,
                        DirtIntensity = dirtInt
                    };
                    return ov.HasAnyOverride ? new StrippedPpv2EffectResult(true, Bloom: ov) : default;
                }
                case "Vignette" when end - reader.Position >= 68:
                {
                    if (!TryReadSafeAlignedBool(reader, end, out bool mv)) return default;
                    int rawMode = reader.ReadInt32();
                    if (rawMode is < 0 or > 1) return default;
                    int? mode = mv ? rawMode : null;
                    if (!TryReadSafeColorRgbParam(reader, end, out Vec3? colorSrgb)) return default;
                    if (!TryReadSafeVec2Param(reader, end, out Vec2? center)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? intensity)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? smoothness)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? roundness)) return default;
                    if (!TryReadSafeBoolParamStrict(reader, end, out bool? rounded)) return default;
                    Scene3DAssetRef? maskTex = null;
                    if (end - reader.Position >= 16 && !TryReadSafeTextureRefParam(file, reader, end, out maskTex)) return default;
                    float? opacity = null;
                    if (end - reader.Position >= 8 && !TryReadSafeFloatParam(reader, end, out opacity)) return default;
                    Vec3? colorLin = colorSrgb is { } c ? new Vec3(SrgbToLinearChannel(c.X), SrgbToLinearChannel(c.Y), SrgbToLinearChannel(c.Z)) : null;
                    var ov = new Scene3DUrpVignetteOverride(true, colorLin, center, intensity, smoothness, rounded)
                    {
                        Mode = mode,
                        Roundness = roundness,
                        Opacity = opacity,
                        MaskTexture = maskTex
                    };
                    return ov.HasAnyOverride ? new StrippedPpv2EffectResult(true, Vignette: ov) : default;
                }
                case "Grain" when end - reader.Position >= 32:
                {
                    if (!TryReadSafeBoolParamStrict(reader, end, out bool? colored)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? intensity)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? size)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? lumContrib)) return default;
                    var ov = new Scene3DFilmGrainOverride(null, intensity, lumContrib, null, size, colored);
                    return ov.HasAnyOverride ? new StrippedPpv2EffectResult(true, Grain: ov) : default;
                }
                case "ChromaticAberration" when end - reader.Position >= 24:
                {
                    if (!TryReadSafeTextureRefParam(file, reader, end, out var specLut)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? intensity)) return default;
                    var ov = new Scene3DChromaticAberrationOverride(intensity, specLut, null);
                    return ov.HasAnyOverride ? new StrippedPpv2EffectResult(true, Chromatic: ov) : default;
                }
                case "DepthOfField" when end - reader.Position >= 24:
                {
                    if (!TryReadSafeFloatParam(reader, end, out float? focusDist)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? aperture)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? focalLen)) return default;
                    var ov = new Scene3DDofOverride(Mode: 2, FocusDistance: focusDist, Aperture: aperture, FocalLength: focalLen);
                    return ov.HasAnyOverride ? new StrippedPpv2EffectResult(true, DepthOfField: ov) : default;
                }
                case "MotionBlur" when end - reader.Position >= 16:
                {
                    if (!TryReadSafeFloatParam(reader, end, out float? shutter)) return default;
                    if (!TryReadSafeAlignedBool(reader, end, out bool sv)) return default;
                    int rawSamples = reader.ReadInt32();
                    if (rawSamples < 0) return default;
                    int? samples = sv ? rawSamples : null;
                    var ov = new Scene3DMotionBlurOverride(ShutterAngle: shutter, SampleCount: samples);
                    return ov.HasAnyOverride ? new StrippedPpv2EffectResult(true, MotionBlur: ov) : default;
                }
                case "AutoExposure" when end - reader.Position >= 52:
                {
                    if (!TryReadSafeVec2Param(reader, end, out Vec2? filtering)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? minLum)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? maxLum)) return default;
                    if (!TryReadSafeFloatParam(reader, end, out float? keyVal)) return default;
                    if (!TryReadSafeAlignedBool(reader, end, out bool av)) return default;
                    int rawAdapt = reader.ReadInt32();
                    if (rawAdapt is < 0 or > 1) return default;
                    int? adapt = av ? rawAdapt : null;
                    float? up = null;
                    if (end - reader.Position >= 8 && !TryReadSafeFloatParam(reader, end, out up)) return default;
                    float? down = null;
                    if (end - reader.Position >= 8 && !TryReadSafeFloatParam(reader, end, out down)) return default;
                    var ov = new Scene3DExposureOverride(true, minLum, maxLum, keyVal, adapt, up, down, filtering);
                    return ov.HasAnyOverride ? new StrippedPpv2EffectResult(true, AutoExposure: ov) : default;
                }
                case "ColorGrading" when end - reader.Position >= 32:
                {
                    // PPv2 ColorGrading: gradingMode(8B), externalLut(16B: 4B ov + 12B PPtr), tonemapper(8B).
                    if (!TryReadSafeAlignedBool(reader, end, out bool gmOv)) return default;
                    int gmVal = reader.ReadInt32();
                    if (gmVal is < 0 or > 2) return default;
                    if (!TryReadSafeTextureRefParam(file, reader, end, out var extLut)) return default;
                    if (!TryReadSafeAlignedBool(reader, end, out bool tmOv)) return default;
                    int tmVal = reader.ReadInt32();
                    if (tmVal is < 0 or > 3) return default;
                    bool hdr = gmOv && gmVal == 1;
                    Scene3DTonemapping? tm = tmOv ? (Scene3DTonemapping)tmVal : null;
                    return (gmOv || tmOv || extLut.HasValue)
                        ? new StrippedPpv2EffectResult(true, UsesHdrGrading: hdr, Tonemapping: tm, ExternalLut: extLut)
                        : default;
                }
                default:
                    return default;
            }
        });

        if (!parsed.Matched) return;
        if (parsed.UsesHdrGrading) usesHdrGrading = true;
        if (parsed.Tonemapping.HasValue) tonemapping = parsed.Tonemapping;
        if (parsed.Bloom != null) bloom = parsed.Bloom;
        if (parsed.Vignette != null) vignette = parsed.Vignette;
        if (parsed.Grain != null) grain = parsed.Grain;
        if (parsed.Chromatic != null) chromatic = parsed.Chromatic;
        if (parsed.DepthOfField != null) dof = parsed.DepthOfField;
        if (parsed.MotionBlur != null) motionBlur = parsed.MotionBlur;
        if (parsed.AutoExposure != null) autoExposure = parsed.AutoExposure;
        if (parsed.ExternalLut.HasValue)
            colorLookup = new Scene3DColorLookupOverride(parsed.ExternalLut, 1f, IsLogHdr: true, Is3D: false);
    }

    private bool TryReadSafeTextureRefParam(SerializedFile ownerFile, ObjectReader reader, long end, out Scene3DAssetRef? value)
    {
        value = null;
        if (end - reader.Position < 16) return false;
        if (!TryReadSafeAlignedBool(reader, end, out bool ov)) return false;
        var ptr = new PPtr<Texture>(reader);
        int maxFileId = ownerFile.m_Externals?.Count ?? 0;
        if (ptr.m_FileID < 0 || ptr.m_FileID > maxFileId || (ptr.m_FileID != 0 && ptr.m_PathID == 0))
            return false;
        if (ptr.m_FileID == 0 && ptr.m_PathID != 0 && ownerFile.ObjectInfoDic != null && !ownerFile.ObjectInfoDic.ContainsKey(ptr.m_PathID))
            return false;
        value = ov ? (ptr.IsNull ? Scene3DAssetRef.Empty : ResolveTextureRef(ownerFile, ptr)) : null;
        return true;
    }

    private MonoScript? ComponentScript(SerializedFile file, ObjectInfo info, Dictionary<SerializedType, MonoScript?> cache,
        out MonoBehaviour? component)
    {
        component = null;
        var type = info.serializedType;
        if (type is { m_ScriptTypeIndex: >= 0 } && cache.TryGetValue(type, out var script)) return script;
        component = ObjectAt<MonoBehaviour>(file, info.m_PathID);
        script = component.m_Script.IsNull ? null : Script(component);
        if (type is { m_ScriptTypeIndex: >= 0 }) cache.Add(type, script);
        return script;
    }

    private (Scene3DLightGroupLayout? Groups, Scene3DShaderVectorBinding[] Vectors) GetLayouts(SerializedFile file, MonoScript script)
    {
        if (layouts.TryGetValue(script, out var layout)) return layout;
        layout = (null, []);
        if (behaviourFields.OpenManagedDirectory(file))
        {
            string name = string.IsNullOrEmpty(script.m_Namespace) ? script.m_ClassName : $"{script.m_Namespace}.{script.m_ClassName}";
            var type = behaviourFields.FindManagedType(script.m_AssemblyName, name);
            if (type != null) layout = (Scene3DLightGroupLayout.Read(type), Scene3DShaderVectorBinding.Read(type));
        }
        layouts.Add(script, layout);
        return layout;
    }

    private void ReadShaderVectors(MonoBehaviour component, MonoScript script, Scene3DShaderVectorBinding[] bindings,
        Dictionary<string, Vec4> vectors)
    {
        var fields = Fields(component, script);
        foreach (var binding in bindings)
        {
            var value = Vec4.Zero;
            for (int i = 0; i < binding.Fields.Length; i++)
            {
                if (fields[binding.Fields[i]] is not float number || !float.IsFinite(number))
                    throw Missing(component, binding.Fields[i]);
                value[i] = number;
            }
            if (!vectors.TryAdd(binding.Property, value) && vectors[binding.Property] != value)
                throw new InvalidDataException($"Conflicting initial values for shader global '{binding.Property}' in '{component.assetsFile.fileName}'.");
        }
    }

    private void ReadGroupSelector(MonoBehaviour component, MonoScript script, Scene3DLightGroupLayout layout,
        List<Scene3DNearestGroupSelector> selectors)
    {
        var fields = Fields(component, script);
        var file = component.assetsFile;
        var player = Pointer<Transform>(fields[layout.Origin], file);
        if (player.IsNull) return;
        if (fields[layout.Groups] is not IList groups) throw Missing(component, layout.Groups);
        var targets = new Vec3?[groups.Count];
        for (int i = 0; i < groups.Count; i++)
        {
            if (groups[i] == null) continue;
            if (groups[i] is not IDictionary group) throw Missing(component, layout.Groups);
            var target = Pointer<Transform>(group[layout.Target], file);
            if (!target.IsNull) targets[i] = World(Resolve(file, target)).Translation;
            if (group[layout.Roots] is not IList roots) throw Missing(component, layout.Roots);
            foreach (var value in roots)
            {
                var root = Pointer<GameObject>(value, file);
                if (root.IsNull) continue;
                var key = (Target(file, root), root.m_PathID);
                if (groupRoots.TryGetValue(key, out var previous) && previous.Selector != selectors.Count)
                    throw new InvalidDataException("Multiple active group controllers write to the same GameObject.");
                // SetActive is called in group order, including repeated references.
                groupRoots[key] = new(selectors.Count, i);
            }
        }
        selectors.Add(new(World(Resolve(file, player)).Translation, targets));
    }

    private (bool Active, Scene3DGroupMembership[] Groups) ReadActivation(GameObject owner)
    {
        if (groupRoots.Count == 0) return (IsActive(owner), []);
        var groups = new List<Scene3DGroupMembership>();
        var current = TransformOf(owner);
        var chain = new HashSet<Transform>();
        while (true)
        {
            if (!chain.Add(current)) throw Missing(owner, "acyclic Transform hierarchy");
            if (groupRoots.TryGetValue((owner.assetsFile, owner.m_PathID), out var group))
                groups.Add(group);
            else if (!owner.m_IsActive)
                return (false, []);
            if (current.m_Father.IsNull) return (true, groups.ToArray());
            current = Resolve(current.assetsFile, current.m_Father);
            owner = Resolve(current.assetsFile, current.m_GameObject);
        }
    }

    private void ApplyLightGroups(List<Scene3DLightInfo> lights, SerializedFile[] files)
    {
        foreach (var file in files)
        {
            string source = Scene3DSceneBuilder.NormalizeSceneFileName(file.fileName);
            for (int i = 0; i < lights.Count; i++)
            {
                var light = lights[i];
                if (!string.Equals(light.SourceFileName, source, StringComparison.OrdinalIgnoreCase)) continue;
                var component = ObjectAt<Light>(file, light.LightPathId);
                var activation = ReadActivation(Resolve(file, component.m_GameObject));
                lights[i] = light with { IsEnabled = component.Enabled && activation.Active, Groups = activation.Groups };
            }
        }
    }

    private Scene3DColorVolume[] ReadVolumes(List<MonoBehaviour> components)
    {
        var volumes = new List<(float Priority, Scene3DColorVolume Volume)>();
        foreach (var behaviour in components)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var file = behaviour.assetsFile;
                var owner = Resolve(file, behaviour.m_GameObject);
                var activation = ReadActivation(owner);
                if (!activation.Active) continue;
                if (!TryReadUrpVolumeHeader(behaviour, out bool isGlobal, out float priority, out float blendDistance, out float weight, out var profile))
                    continue;
                weight = float.IsFinite(weight) ? Math.Clamp(weight, 0f, 1f) : 0f;
                if (weight <= 0f || profile.IsNull) continue;
                float safeBlend = float.IsFinite(blendDistance) ? MathF.Max(0f, blendDistance) : 0f;
                float safePriority = float.IsFinite(priority) ? priority : 0f;

                Scene3DVolumeCollider[]? colliders = null;
                if (!isGlobal)
                {
                    colliders = ReadLocalColliders(owner);
                    if (colliders.Length == 0)
                        continue;
                }

                var volume = ReadProfile(Resolve(file, profile), weight, safeBlend);
                if (volume == null) continue;
                volumes.Add((safePriority, volume with
                {
                    Colliders = colliders,
                    Layer = owner.m_Layer,
                    Priority = safePriority,
                    IsGlobal = isGlobal,
                    Groups = activation.Groups
                }));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"URP volume '{behaviour.assetsFile.fileName}#{behaviour.m_PathID}' skipped: {ex.Message}");
            }
        }

        // OrderBy is stable. Unity applies volumes of equal priority in registration order.
        return volumes.OrderBy(v => v.Priority).Select(v => v.Volume).ToArray();
    }

    private bool TryReadUrpVolumeHeader(
        MonoBehaviour behaviour,
        out bool isGlobal,
        out float priority,
        out float blendDistance,
        out float weight,
        out PPtr<MonoBehaviour> sharedProfile)
    {
        isGlobal = true;
        priority = 0f;
        blendDistance = 0f;
        weight = 0f;
        sharedProfile = new PPtr<MonoBehaviour>(0, 0, behaviour.assetsFile);

        var script = Script(behaviour);
        if (TryReadFields(behaviour, script, out var fields) && fields != null)
        {
            isGlobal = Flag(fields, fields.Contains("isGlobal") ? "isGlobal" : "m_IsGlobal");
            priority = EffectPreviewAssets.Float(fields, "priority");
            blendDistance = EffectPreviewAssets.Float(fields, "blendDistance");
            weight = EffectPreviewAssets.Float(fields, "weight");
            sharedProfile = Pointer<MonoBehaviour>(fields["sharedProfile"], behaviour.assetsFile);
            return true;
        }

        if (script is not { m_Namespace: Rendering, m_ClassName: "Volume" })
            return false;

        // Stripped IL2CPP Volume (28B across URP 10-18):
        // isGlobal(4B), priority(4F), blendDistance(4F), weight(4F), sharedProfile(12B PPtr).
        // When a minor/newer build appends trailing fields (or prepends a version int), validate the 28B slice structurally.
        var parsed = ReadBinaryBody(behaviour, static (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            if (bodySize < 28)
                return ((bool IsGlobal, float Priority, float BlendDistance, float Weight, PPtr<MonoBehaviour> Profile)?)null;

            if (bodySize == 28 && TryReadVolumeHeaderAt(reader, bodyStart, end, allowUnclampedWeight: true, out var exactHeader))
                return exactHeader;

            if (TryReadVolumeHeaderAt(reader, bodyStart, end, allowUnclampedWeight: false, out var header))
                return header;

            if (bodySize > 28 && TryReadVolumeHeaderAt(reader, end - 28, end, allowUnclampedWeight: false, out header))
                return header;

            return null;
        });
        if (!parsed.HasValue)
            return false;
        (isGlobal, priority, blendDistance, weight, sharedProfile) = parsed.Value;
        return true;

        static bool TryReadVolumeHeaderAt(
            ObjectReader reader,
            long offset,
            long end,
            bool allowUnclampedWeight,
            out (bool IsGlobal, float Priority, float BlendDistance, float Weight, PPtr<MonoBehaviour> Profile) header)
        {
            header = default;
            if (offset < 0 || end - offset < 28)
                return false;
            reader.Position = offset;
            byte gByte = reader.ReadByte();
            reader.AlignStream();
            if (gByte > 1)
                return false;
            float p = reader.ReadSingle();
            float bd = reader.ReadSingle();
            float w = reader.ReadSingle();
            if (!float.IsFinite(p) || !float.IsFinite(bd) || !float.IsFinite(w))
                return false;
            if (!allowUnclampedWeight && (bd < 0f || w is < 0f or > 1f))
                return false;
            var prof = new PPtr<MonoBehaviour>(reader);
            if (!allowUnclampedWeight)
            {
                int maxFileId = reader.assetsFile?.m_Externals?.Count ?? 0;
                if (prof.m_FileID < 0 || prof.m_FileID > maxFileId || (prof.m_FileID != 0 && prof.m_PathID == 0))
                    return false;
                if (prof.m_FileID == 0 && prof.m_PathID != 0 && reader.assetsFile?.ObjectInfoDic != null
                    && !reader.assetsFile.ObjectInfoDic.ContainsKey(prof.m_PathID))
                    return false;
            }
            header = (gByte != 0, p, bd, w, prof);
            return true;
        }
    }

    private Scene3DColorVolume? ReadProfile(MonoBehaviour profile, float weight, float blendDistance)
    {
        float? exposure = null, contrast = null, saturation = null, hueShift = null;
        Vec3? colorFilter = null;
        Scene3DTonemapping? tonemapping = null;
        Scene3DUrpBloomOverride? bloom = null;
        Scene3DUrpVignetteOverride? vignette = null;
        Scene3DUrpWhiteBalanceOverride? whiteBalance = null;
        Scene3DUrpLiftGammaGainOverride? liftGammaGain = null;
        Scene3DUrpShadowsMidtonesHighlightsOverride? smh = null;
        Scene3DChannelMixerOverride? channelMixer = null;
        Scene3DColorCurvesOverride? colorCurves = null;
        Scene3DColorLookupOverride? colorLookup = null;
        Scene3DSplitToningOverride? splitToning = null;
        Scene3DPaniniProjectionOverride? paniniProjection = null;
        Scene3DDofOverride? depthOfField = null;
        Scene3DMotionBlurOverride? motionBlur = null;
        Scene3DChromaticAberrationOverride? chromaticAberration = null;
        Scene3DLensDistortionOverride? lensDistortion = null;
        Scene3DFilmGrainOverride? filmGrain = null;

        if (Script(profile) is not { m_Namespace: Rendering, m_ClassName: "VolumeProfile" } script)
            throw Missing(profile, "VolumeProfile.components");

        List<PPtr<MonoBehaviour>> componentPtrs;
        if (TryReadFields(profile, script, out var profileFields) && profileFields != null)
        {
            if (profileFields["components"] is not IList components)
                throw Missing(profile, "VolumeProfile.components");
            componentPtrs = new List<PPtr<MonoBehaviour>>(components.Count);
            foreach (var value in components)
                componentPtrs.Add(Pointer<MonoBehaviour>(value, profile.assetsFile));
        }
        else
        {
            // Stripped IL2CPP VolumeProfile: count(4I) + count*12B PPtr.
            var parsedPtrs = ReadBinaryBody(profile, static (reader, end) =>
            {
                if (end - reader.Position < sizeof(int))
                    return null;
                int count = reader.ReadInt32();
                if (count < 0 || (long)count * 12 > end - reader.Position)
                    return null;
                var list = new List<PPtr<MonoBehaviour>>(count);
                for (int i = 0; i < count; i++)
                    list.Add(new PPtr<MonoBehaviour>(reader));
                return list;
            });
            if (parsedPtrs == null)
                return null;
            componentPtrs = parsedPtrs;
        }

        foreach (var ptr in componentPtrs)
        {
            if (ptr.IsNull)
                continue;
            MonoBehaviour component;
            MonoScript kind;
            try
            {
                component = Resolve(profile.assetsFile, ptr);
                kind = Script(component);
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException)
            {
                continue;
            }

            if (kind.m_Namespace != Universal)
                continue;

            try
            {
                switch (kind.m_ClassName)
                {
                    case "ColorAdjustments":
                        ReadUrpColorAdjustments(component, kind, ref exposure, ref contrast, ref colorFilter, ref hueShift, ref saturation);
                        break;
                    case "Tonemapping":
                        if (ReadUrpTonemapping(component, kind) is { } tm)
                            tonemapping = tm;
                        break;
                    case "Bloom":
                        if (ReadUrpBloom(component, kind) is { HasAnyOverride: true } bl)
                            bloom = bl;
                        break;
                    case "Vignette":
                        if (ReadUrpVignette(component, kind) is { HasAnyOverride: true } vig)
                            vignette = vig;
                        break;
                    case "WhiteBalance":
                        if (ReadUrpWhiteBalance(component, kind) is { HasAnyOverride: true } wb)
                            whiteBalance = wb;
                        break;
                    case "LiftGammaGain":
                        if (ReadUrpLiftGammaGain(component, kind) is { HasAnyOverride: true } lgg)
                            liftGammaGain = lgg;
                        break;
                    case "ShadowsMidtonesHighlights":
                        if (ReadUrpShadowsMidtonesHighlights(component, kind) is { HasAnyOverride: true } smhVal)
                            smh = smhVal;
                        break;
                    case "ChannelMixer":
                        if (ReadHdrpChannelMixer(component, kind) is { HasAnyOverride: true } cmVal)
                            channelMixer = cmVal;
                        break;
                    case "ColorCurves":
                        if (ReadHdrpColorCurves(component, kind) is { HasAnyOverride: true } ccVal)
                            colorCurves = ccVal;
                        break;
                    case "ColorLookup":
                        if (TryReadFields(component, kind, out var urpLutFields) && urpLutFields != null && Flag(urpLutFields, "active"))
                        {
                            var lutTex = ReadOptionalTextureRefOverride(component.assetsFile, urpLutFields, "texture");
                            var clVal = new Scene3DColorLookupOverride(lutTex, ReadOptionalFloatOverride(urpLutFields, "contribution"), IsLogHdr: false, Is3D: false);
                            if (clVal.HasAnyOverride) colorLookup = clVal;
                        }
                        break;
                    case "SplitToning":
                        if (ReadHdrpSplitToning(component, kind) is { HasAnyOverride: true } stVal)
                            splitToning = stVal;
                        break;
                    case "PaniniProjection":
                        if (ReadHdrpPaniniProjection(component, kind) is { HasAnyOverride: true } ppVal)
                            paniniProjection = ppVal;
                        break;
                    case "DepthOfField":
                        if (TryReadFields(component, kind, out var urpDofFields) && urpDofFields != null && Flag(urpDofFields, "active"))
                        {
                            var dOv = new Scene3DDofOverride(
                                Mode: ReadOptionalIntOverride(urpDofFields, "mode"),
                                GaussianStart: ReadOptionalFloatOverride(urpDofFields, "gaussianStart"),
                                GaussianEnd: ReadOptionalFloatOverride(urpDofFields, "gaussianEnd"),
                                GaussianMaxRadius: ReadOptionalFloatOverride(urpDofFields, "gaussianMaxRadius"),
                                FocusDistance: ReadOptionalFloatOverride(urpDofFields, "focusDistance"),
                                FocalLength: ReadOptionalFloatOverride(urpDofFields, "focalLength"),
                                Aperture: ReadOptionalFloatOverride(urpDofFields, "aperture"),
                                BladeCount: ReadOptionalIntOverride(urpDofFields, "bladeCount"),
                                BladeCurvature: ReadOptionalFloatOverride(urpDofFields, "bladeCurvature"),
                                BladeRotation: ReadOptionalFloatOverride(urpDofFields, "bladeRotation"),
                                HighQualitySampling: ReadOptionalBoolOverride(urpDofFields, "highQualitySampling"));
                            if (dOv.HasAnyOverride) depthOfField = dOv;
                        }
                        break;
                    case "MotionBlur":
                        if (TryReadFields(component, kind, out var urpMbFields) && urpMbFields != null && Flag(urpMbFields, "active"))
                        {
                            var mOv = new Scene3DMotionBlurOverride(
                                Intensity: ReadOptionalFloatOverride(urpMbFields, "intensity"),
                                Clamp: ReadOptionalFloatOverride(urpMbFields, "clamp"),
                                Quality: ReadOptionalIntOverride(urpMbFields, "quality"));
                            if (mOv.HasAnyOverride) motionBlur = mOv;
                        }
                        break;
                    case "ChromaticAberration":
                        if (ReadHdrpChromaticAberration(component, kind) is { HasAnyOverride: true } caVal)
                            chromaticAberration = caVal;
                        break;
                    case "LensDistortion":
                        if (ReadHdrpLensDistortion(component, kind) is { HasAnyOverride: true } ldVal)
                            lensDistortion = ldVal;
                        break;
                    case "FilmGrain":
                        if (ReadHdrpFilmGrain(component, kind) is { HasAnyOverride: true } fgVal)
                            filmGrain = fgVal;
                        break;
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"URP Volume component '{kind.m_ClassName}' skipped: {ex.Message}");
            }
        }

        var volume = new Scene3DColorVolume(weight, blendDistance, null, exposure, contrast, saturation, tonemapping)
        {
            ColorFilter = colorFilter,
            HueShift = hueShift,
            Bloom = bloom,
            Vignette = vignette,
            WhiteBalance = whiteBalance,
            LiftGammaGain = liftGammaGain,
            ShadowsMidtonesHighlights = smh,
            ChannelMixer = channelMixer,
            ColorCurves = colorCurves,
            ColorLookup = colorLookup,
            SplitToning = splitToning,
            PaniniProjection = paniniProjection,
            DepthOfField = depthOfField,
            MotionBlur = motionBlur,
            ChromaticAberration = chromaticAberration,
            LensDistortion = lensDistortion,
            FilmGrain = filmGrain
        };
        return volume.HasAnyOverride ? volume : null;
    }

    private void ReadUrpColorAdjustments(
        MonoBehaviour comp,
        MonoScript script,
        ref float? exposure,
        ref float? contrast,
        ref Vec3? colorFilter,
        ref float? hueShift,
        ref float? saturation)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return;
            if (ReadOptionalFloatOverride(fields, "postExposure") is { } pe) exposure = pe;
            if (ReadOptionalFloatOverride(fields, "contrast") is { } ct) contrast = ct;
            if (ReadColorRgbOverride(fields, "colorFilter") is { } cf) colorFilter = cf;
            if (ReadOptionalFloatOverride(fields, "hueShift") is { } hs) hueShift = hs;
            if (ReadOptionalFloatOverride(fields, "saturation") is { } sat) saturation = sat;
            return;
        }

        // Stripped IL2CPP ColorAdjustments:
        // URP 7-9 (Core RP 7-9): active(4), displayName(str) or m_AdvancedMode(4), postExposure(8), contrast(16), colorFilter(32), hueShift(16), saturation(16).
        // URP 12-18 (56B+): active(4), postExposure(8), contrast(8), colorFilter(20), hueShift(8), saturation(8).
        // URP 10 (84B-104B+): ClampedFloatParameter includes min/max (+8B each), ColorParameter includes optional flags.
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        var parsed = ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            if (bodySize < 56)
                return ((float? Pe, float? Ct, Vec3? Cf, float? Hs, float? Sat)?)null;
            if (!TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return null;
            long afterActive = reader.Position;

            if (bodySize == 56)
                return TryReadUrpColorAdjustmentsCompact(reader, afterActive, end);

            if (TryReadUrpColorAdjustmentsLegacy(reader, afterActive, end, isLegacyCoreRp) is { } legacy)
                return legacy;

            if (TryReadUrpColorAdjustmentsUrp10(reader, afterActive, end) is { } urp10)
                return urp10;

            return TryReadUrpColorAdjustmentsCompact(reader, afterActive, end);
        });

        if (parsed.HasValue)
        {
            if (parsed.Value.Pe.HasValue) exposure = parsed.Value.Pe;
            if (parsed.Value.Ct.HasValue) contrast = parsed.Value.Ct;
            if (parsed.Value.Cf.HasValue) colorFilter = parsed.Value.Cf;
            if (parsed.Value.Hs.HasValue) hueShift = parsed.Value.Hs;
            if (parsed.Value.Sat.HasValue) saturation = parsed.Value.Sat;
        }
    }

    private static (float? Pe, float? Ct, Vec3? Cf, float? Hs, float? Sat)? TryReadUrpColorAdjustmentsCompact(
        ObjectReader reader,
        long offset,
        long end)
    {
        if (end - offset < 52)
            return null;
        reader.Position = offset;
        if (!TryReadSafeFloatParam(reader, end, out float? pe)
            || !TryReadSafeFloatParam(reader, end, out float? ct)
            || !TryReadSafeColorRgbParam(reader, end, out Vec3? cf)
            || !TryReadSafeFloatParam(reader, end, out float? hs)
            || !TryReadSafeFloatParam(reader, end, out float? sat))
        {
            return null;
        }
        return (pe, ct, cf, hs, sat);
    }

    private static (float? Pe, float? Ct, Vec3? Cf, float? Hs, float? Sat)? TryReadUrpColorAdjustmentsLegacy(
        ObjectReader reader,
        long afterActive,
        long end,
        bool preferLegacy)
    {
        if (end - afterActive < 92)
            return null;

        bool hasDisplayName = TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDisplayName);
        if (hasDisplayName && end - afterDisplayName >= 88
            && TryReadCoreRpColorAdjustmentsParams(reader, afterDisplayName, end, out var dnResult))
        {
            return dnResult;
        }

        if (preferLegacy && TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOptName)
            && end - afterOptName >= 88
            && TryReadCoreRpColorAdjustmentsParams(reader, afterOptName, end, out var optResult))
        {
            return optResult;
        }

        if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _) && end - (afterActive + 4) >= 88
            && TryReadCoreRpColorAdjustmentsParams(reader, afterActive + 4, end, out var advResult))
        {
            return advResult;
        }

        return null;

        static bool TryReadCoreRpColorAdjustmentsParams(
            ObjectReader r,
            long start,
            long limit,
            out (float? Pe, float? Ct, Vec3? Cf, float? Hs, float? Sat) result)
        {
            result = default;
            if (limit - start < 88)
                return false;
            r.Position = start;
            if (!TryReadSafeFloatParam(r, limit, out float? pe)
                || !TryReadSafeClampedFloatParam8(r, limit, out float? ct, out float ctMin, out float ctMax)
                || MathF.Abs(ctMin - (-100f)) > 1e-3f || MathF.Abs(ctMax - 100f) > 1e-3f
                || !TryReadSafeColorRgbParam8(r, limit, out Vec3? cf)
                || !TryReadSafeClampedFloatParam8(r, limit, out float? hs, out float hsMin, out float hsMax)
                || MathF.Abs(hsMin - (-180f)) > 1e-3f || MathF.Abs(hsMax - 180f) > 1e-3f
                || !TryReadSafeClampedFloatParam8(r, limit, out float? sat, out float satMin, out float satMax)
                || MathF.Abs(satMin - (-100f)) > 1e-3f || MathF.Abs(satMax - 100f) > 1e-3f)
            {
                return false;
            }
            result = (pe, ct, cf, hs, sat);
            return true;
        }
    }

    private static (float? Pe, float? Ct, Vec3? Cf, float? Hs, float? Sat)? TryReadUrpColorAdjustmentsUrp10(
        ObjectReader reader,
        long afterActive,
        long end)
    {
        if (end - afterActive < 76)
            return null;
        reader.Position = afterActive;
        if (!TryReadSafeFloatParam(reader, end, out float? pe)
            || !TryReadSafeClampedFloatParam8(reader, end, out float? ct, out float ctMin, out float ctMax)
            || MathF.Abs(ctMin - (-100f)) > 1e-3f || MathF.Abs(ctMax - 100f) > 1e-3f)
        {
            return null;
        }

        long afterContrast = reader.Position;
        foreach (int colorSize in new[] { 36, 32, 20, 24, 28 })
        {
            if (afterContrast + colorSize + 32 > end)
                continue;
            reader.Position = afterContrast;
            Vec3? cf;
            if (colorSize == 32)
            {
                if (!TryReadSafeColorRgbParam8(reader, end, out cf))
                    continue;
            }
            else
            {
                if (!TryReadSafeColorRgbParam(reader, end, out cf))
                    continue;
                reader.Position = afterContrast + colorSize;
            }

            if (TryReadSafeClampedFloatParam8(reader, end, out float? hs, out float hsMin, out float hsMax)
                && MathF.Abs(hsMin - (-180f)) <= 1e-3f && MathF.Abs(hsMax - 180f) <= 1e-3f
                && TryReadSafeClampedFloatParam8(reader, end, out float? sat, out float satMin, out float satMax)
                && MathF.Abs(satMin - (-100f)) <= 1e-3f && MathF.Abs(satMax - 100f) <= 1e-3f)
            {
                return (pe, ct, cf, hs, sat);
            }
        }

        return null;
    }

    private Scene3DTonemapping? ReadUrpTonemapping(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var mode = EffectPreviewAssets.Fields(fields, "mode");
            if (!Flag(mode, "m_OverrideState")) return null;
            if (mode["m_Value"] is not int valueMode || !Enum.IsDefined((Scene3DTonemapping)valueMode))
                throw Missing(comp, "Tonemapping.mode");
            return (Scene3DTonemapping)valueMode;
        }

        // Stripped IL2CPP Tonemapping: URP 7-9 (+displayName or +m_AdvancedMode), 12B (URP 12), 76B (URP 14-17), or extended newer builds.
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (bodySize < 12)
                return (Scene3DTonemapping?)null;
            if (!TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return null;
            long afterActive = reader.Position;

            if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDisplayName)
                && TryReadTonemappingEnumAt(reader, afterDisplayName, end, out var dnMode))
            {
                return dnMode;
            }

            if (isLegacyCoreRp)
            {
                if (TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOptName)
                    && TryReadTonemappingEnumAt(reader, afterOptName, end, out var optMode))
                {
                    return optMode;
                }
                if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    && TryReadTonemappingEnumAt(reader, afterActive + 4, end, out var advLegacyMode))
                {
                    return advLegacyMode;
                }
            }

            if (TryReadTonemappingEnumAt(reader, afterActive, end, out var directMode))
            {
                if (directMode.HasValue || !TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                    || !TryReadTonemappingEnumAt(reader, afterActive + 4, end, out var advMode)
                    || !advMode.HasValue)
                {
                    return directMode;
                }
                return advMode;
            }

            if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                && TryReadTonemappingEnumAt(reader, afterActive + 4, end, out var fallbackAdvMode))
            {
                return fallbackAdvMode;
            }

            return null;
        });

        static bool TryReadTonemappingEnumAt(ObjectReader r, long offset, long end, out Scene3DTonemapping? mode)
        {
            mode = null;
            if (end - offset < 8)
                return false;
            r.Position = offset;
            if (!TryReadSafeAlignedBool(r, end, out bool ov))
                return false;
            int raw = r.ReadInt32();
            if (!Enum.IsDefined((Scene3DTonemapping)raw))
                return false;
            if (end - r.Position >= 4)
            {
                int nextFlag = r.ReadInt32();
                if (nextFlag is not (0 or 1))
                    return false;
            }
            mode = ov ? (Scene3DTonemapping)raw : null;
            return true;
        }
    }

    private Scene3DUrpBloomOverride? ReadUrpBloom(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DUrpBloomOverride(
                Enabled: true,
                Threshold: ReadOptionalFloatOverride(fields, "threshold"),
                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                Scatter: ReadOptionalFloatOverride(fields, "scatter"),
                Clamp: ReadOptionalFloatOverride(fields, "clamp"),
                TintLinear: ReadColorRgbSrgbToLinearOverride(fields, "tint"))
            {
                HighQualityFiltering = ReadOptionalBoolOverride(fields, "highQualityFiltering"),
                DirtTexture = ReadOptionalTextureRefOverride(comp.assetsFile, fields, "dirtTexture"),
                DirtIntensity = ReadOptionalFloatOverride(fields, "dirtIntensity")
            };
            return ov.HasAnyOverride ? ov : null;
        }

        // Stripped IL2CPP Bloom:
        // URP 7-9 (Core RP 7-9): active(4), displayName(str) or m_AdvancedMode(4), threshold(12), intensity(12), scatter(16), clamp(12), tint(32), ...
        // URP 12 (100B): active(4), threshold(8), intensity(8), scatter(8), clamp(8), tint(20), highQualityFiltering(8), skipIterations(8), dirtTexture(20), dirtIntensity(8).
        // URP 14/17.0 (116B) & URP 17.3+ (124B+): active(4), skipIterations(8), threshold(8), intensity(8), scatter(8), clamp(8), tint(20), ...
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            if (bodySize < 56)
                return (Scene3DUrpBloomOverride?)null;
            if (!TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return null;
            long afterActive = reader.Position;

            if (bodySize == 100)
                return TryReadUrpBloomCompact(reader, afterActive, end, skipLeadingIntParam: false);
            if (bodySize is 116 or 124)
                return TryReadUrpBloomCompact(reader, afterActive, end, skipLeadingIntParam: true);

            if (TryReadUrpBloomLegacy(reader, afterActive, end, isLegacyCoreRp) is { } legacy)
                return legacy;

            bool preferSkipIterations = bodySize >= 116;
            if (preferSkipIterations)
            {
                if (TryReadUrpBloomCompact(reader, afterActive, end, skipLeadingIntParam: true) is { } withSkip)
                    return withSkip;
                return TryReadUrpBloomCompact(reader, afterActive, end, skipLeadingIntParam: false);
            }

            if (TryReadUrpBloomCompact(reader, afterActive, end, skipLeadingIntParam: false) is { } direct)
                return direct;
            return TryReadUrpBloomCompact(reader, afterActive, end, skipLeadingIntParam: true);
        });

        static Scene3DUrpBloomOverride? TryReadUrpBloomCompact(ObjectReader r, long offset, long end, bool skipLeadingIntParam)
        {
            r.Position = offset;
            if (skipLeadingIntParam)
            {
                if (end - r.Position < 60)
                    return null;
                if (!TryReadSafeAlignedBool(r, end, out _))
                    return null;
                _ = r.ReadInt32(); // obsolete skipIterations
            }
            if (end - r.Position < 52)
                return null;
            if (!TryReadSafeFloatParam(r, end, out float? threshold)
                || !TryReadSafeFloatParam(r, end, out float? intensity)
                || !TryReadSafeFloatParam(r, end, out float? scatter)
                || !TryReadSafeFloatParam(r, end, out float? clamp)
                || !TryReadSafeColorRgbParam(r, end, out Vec3? tintSrgb))
            {
                return null;
            }
            if (end - r.Position >= 8 && !TryReadSafeAlignedBool(r, end, out _))
                return null;
            Vec3? tintLinear = tintSrgb is { } c
                ? new Vec3(SrgbToLinearChannel(c.X), SrgbToLinearChannel(c.Y), SrgbToLinearChannel(c.Z))
                : null;
            if (!threshold.HasValue && !intensity.HasValue && !scatter.HasValue && !clamp.HasValue && !tintLinear.HasValue)
                return null;
            return new Scene3DUrpBloomOverride(true, threshold, intensity, scatter, clamp, tintLinear);
        }

        static Scene3DUrpBloomOverride? TryReadUrpBloomLegacy(ObjectReader r, long afterActive, long end, bool preferLegacy)
        {
            if (end - afterActive < 88)
                return null;

            if (TryPeekNonEmptyDisplayName(r, afterActive, end, out long afterDisplayName)
                && TryReadCoreRpBloomParams(r, afterDisplayName, end, out var dnResult))
            {
                return dnResult;
            }

            if (preferLegacy && TrySkipOptionalDisplayName(r, afterActive, end, out long afterOptName)
                && TryReadCoreRpBloomParams(r, afterOptName, end, out var optResult))
            {
                return optResult;
            }

            if (TryReadSafeAlignedBoolAt(r, afterActive, end, out _)
                && TryReadCoreRpBloomParams(r, afterActive + 4, end, out var advResult))
            {
                return advResult;
            }

            return null;

            static bool TryReadCoreRpBloomParams(ObjectReader reader, long start, long limit, out Scene3DUrpBloomOverride? ov)
            {
                ov = null;
                if (limit - start < 84)
                    return false;
                reader.Position = start;
                if (!TryReadSafeMinFloatParam8(reader, limit, out float? lThreshold, out _)
                    || !TryReadSafeMinFloatParam8(reader, limit, out float? lIntensity, out _)
                    || !TryReadSafeClampedFloatParam8(reader, limit, out float? lScatter, out float sMin, out float sMax)
                    || sMin > sMax || sMin < -1e-3f || sMax > 1.001f
                    || !TryReadSafeMinFloatParam8(reader, limit, out float? lClamp, out _)
                    || !TryReadSafeColorRgbParam8(reader, limit, out Vec3? lTintSrgb))
                {
                    return false;
                }
                Vec3? lTint = lTintSrgb is { } tc
                    ? new Vec3(SrgbToLinearChannel(tc.X), SrgbToLinearChannel(tc.Y), SrgbToLinearChannel(tc.Z))
                    : null;
                ov = (lThreshold.HasValue || lIntensity.HasValue || lScatter.HasValue || lClamp.HasValue || lTint.HasValue)
                    ? new Scene3DUrpBloomOverride(true, lThreshold, lIntensity, lScatter, lClamp, lTint)
                    : null;
                return true;
            }
        }
    }

    private Scene3DUrpVignetteOverride? ReadUrpVignette(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DUrpVignetteOverride(
                Enabled: true,
                ColorLinear: ReadColorRgbSrgbToLinearOverride(fields, "color"),
                Center: ReadOptionalVec2Override(fields, "center"),
                Intensity: ReadOptionalFloatOverride(fields, "intensity"),
                Smoothness: ReadOptionalFloatOverride(fields, "smoothness"),
                Rounded: ReadOptionalBoolOverride(fields, "rounded"));
            return ov.ColorLinear.HasValue || ov.Center.HasValue || ov.Intensity.HasValue || ov.Smoothness.HasValue || ov.Rounded.HasValue
                ? ov : null;
        }

        // Stripped IL2CPP Vignette:
        // URP 7-9: active(4), displayName(str) or m_AdvancedMode(4), color(32), center(12), intensity(16), smoothness(16), rounded(8).
        // URP 12-18 (60B+): active(4), color(20), center(12), intensity(8), smoothness(8), rounded(8).
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (bodySize < 60)
                return (Scene3DUrpVignetteOverride?)null;
            if (!TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return null;
            long afterActive = reader.Position;

            if (bodySize == 60)
                return TryReadUrpVignetteCompact(reader, afterActive, end);

            if (TryReadUrpVignetteLegacy(reader, afterActive, end, isLegacyCoreRp) is { } legacy)
                return legacy;

            return TryReadUrpVignetteCompact(reader, afterActive, end);
        });

        static Scene3DUrpVignetteOverride? TryReadUrpVignetteCompact(ObjectReader r, long offset, long end)
        {
            if (end - offset < 56)
                return null;
            r.Position = offset;
            if (!TryReadSafeColorRgbParam(r, end, out Vec3? colorSrgb)
                || !TryReadSafeVec2Param(r, end, out Vec2? center)
                || !TryReadSafeFloatParam(r, end, out float? intensity)
                || !TryReadSafeFloatParam(r, end, out float? smoothness)
                || !TryReadSafeBoolParam(r, end, out bool? rounded))
            {
                return null;
            }
            Vec3? colorLinear = colorSrgb is { } c
                ? new Vec3(SrgbToLinearChannel(c.X), SrgbToLinearChannel(c.Y), SrgbToLinearChannel(c.Z))
                : null;
            if (!colorLinear.HasValue && !center.HasValue && !intensity.HasValue && !smoothness.HasValue && !rounded.HasValue)
                return null;
            return new Scene3DUrpVignetteOverride(true, colorLinear, center, intensity, smoothness, rounded);
        }

        static Scene3DUrpVignetteOverride? TryReadUrpVignetteLegacy(ObjectReader r, long afterActive, long end, bool preferLegacy)
        {
            if (end - afterActive < 88)
                return null;

            if (TryPeekNonEmptyDisplayName(r, afterActive, end, out long afterDisplayName)
                && TryReadCoreRpVignetteParams(r, afterDisplayName, end, out var dnResult))
            {
                return dnResult;
            }

            if (preferLegacy && TrySkipOptionalDisplayName(r, afterActive, end, out long afterOptName)
                && TryReadCoreRpVignetteParams(r, afterOptName, end, out var optResult))
            {
                return optResult;
            }

            if (TryReadSafeAlignedBoolAt(r, afterActive, end, out _)
                && TryReadCoreRpVignetteParams(r, afterActive + 4, end, out var advResult))
            {
                return advResult;
            }

            return null;

            static bool TryReadCoreRpVignetteParams(ObjectReader reader, long start, long limit, out Scene3DUrpVignetteOverride? ov)
            {
                ov = null;
                if (limit - start < 84)
                    return false;
                reader.Position = start;
                if (!TryReadSafeColorRgbParam8(reader, limit, out Vec3? lColorSrgb)
                    || !TryReadSafeVec2Param(reader, limit, out Vec2? lCenter)
                    || !TryReadSafeClampedFloatParam8(reader, limit, out float? lIntensity, out float iMin, out float iMax)
                    || iMin > iMax
                    || !TryReadSafeClampedFloatParam8(reader, limit, out float? lSmoothness, out float sMin, out float sMax)
                    || sMin > sMax
                    || !TryReadSafeBoolParam(reader, limit, out bool? lRounded))
                {
                    return false;
                }
                Vec3? lColor = lColorSrgb is { } c
                    ? new Vec3(SrgbToLinearChannel(c.X), SrgbToLinearChannel(c.Y), SrgbToLinearChannel(c.Z))
                    : null;
                ov = (lColor.HasValue || lCenter.HasValue || lIntensity.HasValue || lSmoothness.HasValue || lRounded.HasValue)
                    ? new Scene3DUrpVignetteOverride(true, lColor, lCenter, lIntensity, lSmoothness, lRounded)
                    : null;
                return true;
            }
        }
    }

    private Scene3DUrpWhiteBalanceOverride? ReadUrpWhiteBalance(MonoBehaviour comp, MonoScript script)
    {
        if (TryReadFields(comp, script, out var fields) && fields != null)
        {
            if (!Flag(fields, "active")) return null;
            var ov = new Scene3DUrpWhiteBalanceOverride(
                Temperature: ReadOptionalFloatOverride(fields, "temperature"),
                Tint: ReadOptionalFloatOverride(fields, "tint"));
            return ov.HasAnyOverride ? ov : null;
        }

        // Stripped IL2CPP WhiteBalance:
        // URP 7-9: active(4), displayName(str) or m_AdvancedMode(4), temperature(16), tint(16).
        // URP 12-18 (20B+): active(4), temperature(8), tint(8).
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (bodySize < 20)
                return (Scene3DUrpWhiteBalanceOverride?)null;
            if (!TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return null;
            long afterActive = reader.Position;

            if (bodySize == 20)
                return TryReadUrpWhiteBalanceCompact(reader, afterActive, end);

            if (TryReadUrpWhiteBalanceLegacy(reader, afterActive, end, isLegacyCoreRp) is { } legacy)
                return legacy;

            return TryReadUrpWhiteBalanceCompact(reader, afterActive, end);
        });

        static Scene3DUrpWhiteBalanceOverride? TryReadUrpWhiteBalanceCompact(ObjectReader r, long offset, long end)
        {
            if (end - offset < 16)
                return null;
            r.Position = offset;
            if (!TryReadSafeFloatParam(r, end, out float? temp) || !TryReadSafeFloatParam(r, end, out float? tint))
                return null;
            var ov = new Scene3DUrpWhiteBalanceOverride(temp, tint);
            return ov.HasAnyOverride ? ov : null;
        }

        static Scene3DUrpWhiteBalanceOverride? TryReadUrpWhiteBalanceLegacy(ObjectReader r, long afterActive, long end, bool preferLegacy)
        {
            if (end - afterActive < 36)
                return null;

            if (TryPeekNonEmptyDisplayName(r, afterActive, end, out long afterDisplayName)
                && TryReadCoreRpWhiteBalanceParams(r, afterDisplayName, end, out var dnResult))
            {
                return dnResult;
            }

            if (preferLegacy && TrySkipOptionalDisplayName(r, afterActive, end, out long afterOptName)
                && TryReadCoreRpWhiteBalanceParams(r, afterOptName, end, out var optResult))
            {
                return optResult;
            }

            if (TryReadSafeAlignedBoolAt(r, afterActive, end, out _)
                && TryReadCoreRpWhiteBalanceParams(r, afterActive + 4, end, out var advResult))
            {
                return advResult;
            }

            return null;

            static bool TryReadCoreRpWhiteBalanceParams(ObjectReader reader, long start, long limit, out Scene3DUrpWhiteBalanceOverride? ov)
            {
                ov = null;
                if (limit - start < 32)
                    return false;
                reader.Position = start;
                if (!TryReadSafeClampedFloatParam8(reader, limit, out float? temp, out float tMin, out float tMax)
                    || MathF.Abs(tMin - (-100f)) > 1e-3f || MathF.Abs(tMax - 100f) > 1e-3f
                    || !TryReadSafeClampedFloatParam8(reader, limit, out float? tint, out float tiMin, out float tiMax)
                    || MathF.Abs(tiMin - (-100f)) > 1e-3f || MathF.Abs(tiMax - 100f) > 1e-3f)
                {
                    return false;
                }
                var candidate = new Scene3DUrpWhiteBalanceOverride(temp, tint);
                ov = candidate.HasAnyOverride ? candidate : null;
                return true;
            }
        }
    }

    private Scene3DUrpLiftGammaGainOverride? ReadUrpLiftGammaGain(MonoBehaviour comp, MonoScript script)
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

        // Stripped IL2CPP LiftGammaGain:
        // URP 7-9: active(4), displayName(str) or m_AdvancedMode(4), lift(20), gamma(20), gain(20).
        // URP 12-18 (64B+): active(4), lift(20), gamma(20), gain(20).
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (bodySize < 64)
                return (Scene3DUrpLiftGammaGainOverride?)null;
            if (!TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return null;
            long afterActive = reader.Position;

            if (bodySize == 64)
                return TryReadUrpLiftGammaGainParams(reader, afterActive, end);

            if (TryPeekNonEmptyDisplayName(reader, afterActive, end, out long afterDisplayName)
                && end - afterDisplayName >= 60)
            {
                return TryReadUrpLiftGammaGainParams(reader, afterDisplayName, end);
            }

            if (isLegacyCoreRp && TrySkipOptionalDisplayName(reader, afterActive, end, out long afterOptName)
                && end - afterOptName >= 60)
            {
                return TryReadUrpLiftGammaGainParams(reader, afterOptName, end);
            }

            if (TryReadSafeAlignedBoolAt(reader, afterActive, end, out _)
                && end - (afterActive + 4) >= 60
                && TryReadUrpLiftGammaGainParams(reader, afterActive + 4, end) is { } advResult)
            {
                return advResult;
            }

            return TryReadUrpLiftGammaGainParams(reader, afterActive, end);
        });

        static Scene3DUrpLiftGammaGainOverride? TryReadUrpLiftGammaGainParams(ObjectReader r, long offset, long end)
        {
            if (end - offset < 60)
                return null;
            r.Position = offset;
            if (!TryReadSafeVec4Param(r, end, out Vec4? lift)
                || !TryReadSafeVec4Param(r, end, out Vec4? gamma)
                || !TryReadSafeVec4Param(r, end, out Vec4? gain))
            {
                return null;
            }
            var ov = new Scene3DUrpLiftGammaGainOverride(lift, gamma, gain);
            return ov.HasAnyOverride ? ov : null;
        }
    }

    private Scene3DUrpShadowsMidtonesHighlightsOverride? ReadUrpShadowsMidtonesHighlights(MonoBehaviour comp, MonoScript script)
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

        // Stripped IL2CPP ShadowsMidtonesHighlights:
        // URP 7-9: active(4), displayName(str) or m_AdvancedMode(4), shadows(20), midtones(20), highlights(20), 4x MinFloat(12).
        // URP 12-18 (96B+): active(4), shadows(20), midtones(20), highlights(20), shadowsStart(8), shadowsEnd(8), highlightsStart(8), highlightsEnd(8).
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (bodySize < 96)
                return (Scene3DUrpShadowsMidtonesHighlightsOverride?)null;
            if (!TryReadSafeAlignedBool(reader, end, out bool isActive) || !isActive)
                return null;
            long afterActive = reader.Position;

            if (bodySize == 96)
                return TryReadUrpSmhCompact(reader, afterActive, end);

            if (TryReadUrpSmhLegacy(reader, afterActive, end, isLegacyCoreRp) is { } legacy)
                return legacy;

            return TryReadUrpSmhCompact(reader, afterActive, end);
        });

        static Scene3DUrpShadowsMidtonesHighlightsOverride? TryReadUrpSmhCompact(ObjectReader r, long offset, long end)
        {
            if (end - offset < 92)
                return null;
            r.Position = offset;
            if (!TryReadSafeVec4Param(r, end, out Vec4? shadows)
                || !TryReadSafeVec4Param(r, end, out Vec4? midtones)
                || !TryReadSafeVec4Param(r, end, out Vec4? highlights)
                || !TryReadSafeFloatParam(r, end, out float? shStart)
                || !TryReadSafeFloatParam(r, end, out float? shEnd)
                || !TryReadSafeFloatParam(r, end, out float? hiStart)
                || !TryReadSafeFloatParam(r, end, out float? hiEnd))
            {
                return null;
            }
            var ov = new Scene3DUrpShadowsMidtonesHighlightsOverride(shadows, midtones, highlights, shStart, shEnd, hiStart, hiEnd);
            return ov.HasAnyOverride ? ov : null;
        }

        static Scene3DUrpShadowsMidtonesHighlightsOverride? TryReadUrpSmhLegacy(ObjectReader r, long afterActive, long end, bool preferLegacy)
        {
            if (end - afterActive < 112)
                return null;

            if (TryPeekNonEmptyDisplayName(r, afterActive, end, out long afterDisplayName)
                && TryReadCoreRpSmhParams(r, afterDisplayName, end, out var dnResult))
            {
                return dnResult;
            }

            if (preferLegacy && TrySkipOptionalDisplayName(r, afterActive, end, out long afterOptName)
                && TryReadCoreRpSmhParams(r, afterOptName, end, out var optResult))
            {
                return optResult;
            }

            if (TryReadSafeAlignedBoolAt(r, afterActive, end, out _)
                && TryReadCoreRpSmhParams(r, afterActive + 4, end, out var advResult))
            {
                return advResult;
            }

            return null;

            static bool TryReadCoreRpSmhParams(ObjectReader reader, long start, long limit, out Scene3DUrpShadowsMidtonesHighlightsOverride? ov)
            {
                ov = null;
                if (limit - start < 108)
                    return false;
                reader.Position = start;
                if (!TryReadSafeVec4Param(reader, limit, out Vec4? shadows)
                    || !TryReadSafeVec4Param(reader, limit, out Vec4? midtones)
                    || !TryReadSafeVec4Param(reader, limit, out Vec4? highlights)
                    || !TryReadSafeMinFloatParam8(reader, limit, out float? shStart, out _)
                    || !TryReadSafeMinFloatParam8(reader, limit, out float? shEnd, out _)
                    || !TryReadSafeMinFloatParam8(reader, limit, out float? hiStart, out _)
                    || !TryReadSafeMinFloatParam8(reader, limit, out float? hiEnd, out _))
                {
                    return false;
                }
                var candidate = new Scene3DUrpShadowsMidtonesHighlightsOverride(shadows, midtones, highlights, shStart, shEnd, hiStart, hiEnd);
                ov = candidate.HasAnyOverride ? candidate : null;
                return true;
            }
        }
    }

    private Scene3DUrpRendererSettings ReadUrpRendererSettings(
        MonoBehaviour pipelineAsset,
        IDictionary? pipelineFields,
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData,
        PPtr<MonoBehaviour>[] renderers,
        int activeRendererIndex) =>
        InspectUrpRenderer(pipelineAsset, pipelineFields, strippedPipelineData, renderers, activeRendererIndex).Settings;

    private UrpRendererInspection InspectUrpRenderer(
        MonoBehaviour pipelineAsset,
        IDictionary? pipelineFields,
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData,
        PPtr<MonoBehaviour>[] renderers,
        int activeRendererIndex)
    {
        bool probeBlending = true;
        bool probeBoxProjection = true;
        bool probeAtlas = false;
        int additionalLightsRenderingMode = 1;
        bool lightLayers = false;
        bool requireDepthTexture = false;
        bool requireOpaqueTexture = false;
        SettingProvenance provenance = SettingProvenance.Default;
        if (pipelineFields != null)
        {
            provenance = SettingProvenance.SerializedProven;
            if (pipelineFields.Contains("m_ReflectionProbeBlending"))
                probeBlending = ReadOptionalFlag(pipelineFields, "m_ReflectionProbeBlending", true);
            if (pipelineFields.Contains("m_ReflectionProbeBoxProjection"))
                probeBoxProjection = ReadOptionalFlag(pipelineFields, "m_ReflectionProbeBoxProjection", true);
            if (pipelineFields.Contains("m_ReflectionProbeAtlas"))
                probeAtlas = ReadOptionalFlag(pipelineFields, "m_ReflectionProbeAtlas", false);
            if (pipelineFields.Contains("m_AdditionalLightsRenderingMode") && pipelineFields["m_AdditionalLightsRenderingMode"] is int alm && alm is >= 0 and <= 2)
                additionalLightsRenderingMode = alm;
            if (pipelineFields.Contains("m_UseRenderingLayers"))
                lightLayers = ReadOptionalFlag(pipelineFields, "m_UseRenderingLayers", false);
            else if (pipelineFields.Contains("m_SupportsLightLayers"))
                lightLayers = ReadOptionalFlag(pipelineFields, "m_SupportsLightLayers", false);
            if (pipelineFields.Contains("m_RequireDepthTexture"))
                requireDepthTexture = ReadOptionalFlag(pipelineFields, "m_RequireDepthTexture", false);
            if (pipelineFields.Contains("m_RequireOpaqueTexture"))
                requireOpaqueTexture = ReadOptionalFlag(pipelineFields, "m_RequireOpaqueTexture", false);
        }
        else if (strippedPipelineData.HasValue)
        {
            provenance = SettingProvenance.SerializedProven;
            probeBlending = strippedPipelineData.Value.ReflectionProbeBlending;
            probeBoxProjection = strippedPipelineData.Value.ReflectionProbeBoxProjection;
            probeAtlas = strippedPipelineData.Value.ReflectionProbeAtlas;
            additionalLightsRenderingMode = strippedPipelineData.Value.AdditionalLightsRenderingMode is >= 0 and <= 2
                ? strippedPipelineData.Value.AdditionalLightsRenderingMode
                : 1;
            lightLayers = strippedPipelineData.Value.UseRenderingLayers;
            requireDepthTexture = strippedPipelineData.Value.RequireDepthTexture;
            requireOpaqueTexture = strippedPipelineData.Value.RequireOpaqueTexture;
        }

        int urpGeneration = ResolveUrpOrLwrpGenerationCode(
            pipelineAsset,
            isLightweightPipeline: false,
            pipelineFields,
            strippedLwrpData: null,
            strippedPipelineData);

        int renderingMode = 0;
        int decalTechnique = 0;
        int dBufferSurfaceData = 0;
        bool decalLayers = false;
        int decalNormalBlend = 0;
        float decalMaxDrawDistance = 1000f;
        bool ssaoEnabled = false;
        float ssaoIntensity = 0f;
        float ssaoRadius = 0.35f;
        float ssaoDirectLightingStrength = 0.25f;
        bool ssaoAfterOpaque = false;
        int ssaoSource = 0;
        bool ssaoDownsample = true;
        int ssaoSampleCount = 0;
        bool screenSpaceShadowsEnabled = false;
        bool accurateGbufferNormals = false;
        bool intermediateTextureMode = false;
        bool is2D = false;
        string rendererName = string.Empty;
        string scriptClassName = string.Empty;
        var featureClassNames = new List<string>();
        var rendererFeatures = new List<Scene3DRendererFeatureDescriptor>();

        if ((uint)activeRendererIndex < (uint)renderers.Length && !renderers[activeRendererIndex].IsNull)
        {
            try
            {
                var rendererObj = Resolve(pipelineAsset.assetsFile, renderers[activeRendererIndex]);
                var rendererScript = Script(rendererObj);
                scriptClassName = rendererScript.m_ClassName ?? string.Empty;
                rendererName = PlayerRenderPipelineSettings.RendererName(rendererScript);
                is2D = string.Equals(scriptClassName, "Renderer2DData", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(rendererName, PlayerRenderPipelineSettings.Renderer2D, StringComparison.OrdinalIgnoreCase);
                var featurePtrs = new List<PPtr<MonoBehaviour>>();

                if (TryReadFields(rendererObj, rendererScript, out var rendererFields) && rendererFields != null)
                {
                    provenance = SettingProvenance.SerializedProven;
                    if (rendererFields.Contains("m_RenderingMode") && rendererFields["m_RenderingMode"] is int mode && mode is >= 0 and <= 3)
                        renderingMode = mode;
                    if (rendererFields.Contains("m_AccurateGbufferNormals"))
                        accurateGbufferNormals = ReadOptionalIntOrBoolFlag(rendererFields, "m_AccurateGbufferNormals", false);
                    if (rendererFields.Contains("m_IntermediateTextureMode"))
                        intermediateTextureMode = ReadOptionalIntOrBoolFlag(rendererFields, "m_IntermediateTextureMode", false);
                    if (rendererFields.Contains("m_RendererFeatures") && rendererFields["m_RendererFeatures"] is IList list)
                    {
                        foreach (var item in list)
                        {
                            var ptr = Pointer<MonoBehaviour>(item, rendererObj.assetsFile);
                            if (!ptr.IsNull) featurePtrs.Add(ptr);
                        }
                    }
                }
                else
                {
                    bool decodedAny = false;
                    if (PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererDetails(rendererObj, rendererScript, out var strippedRenderer))
                    {
                        renderingMode = strippedRenderer.RenderingMode is >= 0 and <= 3 ? strippedRenderer.RenderingMode : 0;
                        accurateGbufferNormals = strippedRenderer.AccurateGbufferNormals;
                        intermediateTextureMode = strippedRenderer.IntermediateTextureMode;
                        is2D = is2D || strippedRenderer.Is2D;
                        foreach (var ptr in strippedRenderer.RendererFeatures)
                        {
                            if (!ptr.IsNull) featurePtrs.Add(ptr);
                        }
                        decodedAny = true;
                        provenance = SettingProvenance.SerializedProven;
                    }

                    // URP 17.0+ UniversalRendererData adds a 108B debugShaders + probeVolumeResources header ahead of m_RendererFeatures;
                    // fall back to LegacySrpStrippedDecoders whenever feature discovery came back empty or failed.
                    if (!decodedAny || featurePtrs.Count == 0)
                    {
                        byte[] rendererBody = ReadBinaryBody(rendererObj, static (reader, end) => reader.ReadBytes(checked((int)(end - reader.Position))));
                        if (LegacySrpStrippedDecoders.TryDecodeLegacyForwardRendererData(rendererBody, out var decodedRenderer))
                        {
                            if (!decodedAny || (renderingMode == 0 && decodedRenderer.RenderingMode is >= 0 and <= 3 && decodedRenderer.RenderingMode != 0))
                                renderingMode = decodedRenderer.RenderingMode is >= 0 and <= 3 ? decodedRenderer.RenderingMode : 0;
                            if (!accurateGbufferNormals && decodedRenderer.AccurateGbufferNormals)
                                accurateGbufferNormals = true;
                            if (!intermediateTextureMode && decodedRenderer.IntermediateTextureMode)
                                intermediateTextureMode = true;
                            if (featurePtrs.Count == 0 && decodedRenderer.RendererFeatures.Count > 0)
                            {
                                foreach (var fref in decodedRenderer.RendererFeatures)
                                {
                                    if (!fref.IsNull)
                                        featurePtrs.Add(new PPtr<MonoBehaviour>(fref.FileId, fref.PathId, rendererObj.assetsFile));
                                }
                            }
                            if (!decodedAny)
                                provenance = SettingProvenance.SerializedProven;
                        }
                        else if (!decodedAny)
                        {
                            provenance = SettingProvenance.Inferred;
                        }
                    }
                }

                if (renderingMode is 2 or 3 && !probeAtlas)
                {
                    probeAtlas = true;
                    provenance = SettingProvenance.Inferred;
                }

                bool isDeferredRenderer = renderingMode is 1 or 3;
                for (int orderIdx = 0; orderIdx < featurePtrs.Count; orderIdx++)
                {
                    token.ThrowIfCancellationRequested();
                    var featurePtr = featurePtrs[orderIdx];
                    try
                    {
                        var featureObj = Resolve(rendererObj.assetsFile, featurePtr);
                        var featureScript = Script(featureObj);
                        string className = featureScript.m_ClassName ?? string.Empty;
                        string assemblyName = featureScript.m_AssemblyName ?? string.Empty;
                        string fullClassName = string.IsNullOrWhiteSpace(featureScript.m_Namespace)
                            ? className
                            : $"{featureScript.m_Namespace}.{className}";
                        string featureName = !string.IsNullOrWhiteSpace(featureObj.m_Name) ? featureObj.m_Name : className;
                        if (!string.IsNullOrWhiteSpace(className))
                            featureClassNames.Add(className);

                        bool isUniversalNs = featureScript.m_Namespace is Universal or "UnityEngine.Experimental.Rendering.Universal";
                        if (isUniversalNs && className == "DecalRendererFeature")
                        {
                            bool dActive = ReadUrpDecalRendererFeature(
                                featureObj,
                                featureScript,
                                ref decalTechnique,
                                ref dBufferSurfaceData,
                                ref decalLayers,
                                ref decalNormalBlend,
                                ref decalMaxDrawDistance,
                                out int featureTech);
                            int passEvent = featureTech == 2
                                ? (isDeferredRenderer ? (int)UrpRenderPassEvent.AfterRenderingGbuffer : (int)UrpRenderPassEvent.AfterRenderingOpaques)
                                : (int)UrpRenderPassEvent.BeforeRenderingOpaques;
                            rendererFeatures.Add(new Scene3DRendererFeatureDescriptor(
                                Name: featureName,
                                ClassName: fullClassName,
                                AssemblyName: assemblyName,
                                Kind: Scene3DUrpFeatureKind.Decal,
                                IsActive: dActive,
                                RenderPassEvent: passEvent,
                                OrderIndex: orderIdx,
                                SupportKind: dActive ? Scene3DRendererFeatureSupportKind.Supported : Scene3DRendererFeatureSupportKind.Disabled,
                                Detail: dActive
                                    ? $"URP DecalRendererFeature active (technique={(featureTech == 2 ? "ScreenSpace" : "DBuffer")}, maxDrawDistance={decalMaxDrawDistance:0.##})."
                                    : "URP DecalRendererFeature is disabled."));
                        }
                        else if (isUniversalNs && className == "ScreenSpaceAmbientOcclusion")
                        {
                            bool sActive = ReadUrpSsaoFeature(
                                featureObj,
                                featureScript,
                                ref ssaoEnabled,
                                ref ssaoIntensity,
                                ref ssaoRadius,
                                ref ssaoDirectLightingStrength,
                                ref ssaoAfterOpaque,
                                ref ssaoSource,
                                ref ssaoDownsample,
                                ref ssaoSampleCount,
                                out bool fAfterOpaque,
                                out int fSource,
                                out bool fDownsample,
                                out int fSampleCount);
                            int passEvent = fAfterOpaque
                                ? (int)UrpRenderPassEvent.AfterRenderingOpaques
                                : (int)UrpRenderPassEvent.BeforeRenderingOpaques;
                            rendererFeatures.Add(new Scene3DRendererFeatureDescriptor(
                                Name: featureName,
                                ClassName: fullClassName,
                                AssemblyName: assemblyName,
                                Kind: Scene3DUrpFeatureKind.ScreenSpaceAmbientOcclusion,
                                IsActive: sActive,
                                RenderPassEvent: passEvent,
                                OrderIndex: orderIdx,
                                SupportKind: sActive ? Scene3DRendererFeatureSupportKind.Supported : Scene3DRendererFeatureSupportKind.Disabled,
                                Detail: sActive
                                    ? $"URP SSAO active (afterOpaque={fAfterOpaque}, source={(fSource == 1 ? "DepthNormals" : "Depth")}, downsample={fDownsample}, samples={fSampleCount})."
                                    : "URP ScreenSpaceAmbientOcclusion is disabled."));
                        }
                        else if (isUniversalNs && className == "RenderObjects")
                        {
                            var desc = ReadUrpRenderObjectsFeature(featureObj, featureScript, orderIdx, featureName, fullClassName, assemblyName);
                            rendererFeatures.Add(desc);
                        }
                        else if (isUniversalNs && className == "FullScreenPassRendererFeature")
                        {
                            var desc = ReadUrpFullScreenPassFeature(featureObj, featureScript, orderIdx, featureName, fullClassName, assemblyName);
                            rendererFeatures.Add(desc);
                        }
                        else if (isUniversalNs && className == "ScreenSpaceShadows")
                        {
                            bool sssActive = ReadUrpScreenSpaceShadowsFeature(featureObj, featureScript);
                            if (sssActive)
                                screenSpaceShadowsEnabled = true;
                            rendererFeatures.Add(new Scene3DRendererFeatureDescriptor(
                                Name: featureName,
                                ClassName: fullClassName,
                                AssemblyName: assemblyName,
                                Kind: Scene3DUrpFeatureKind.ScreenSpaceShadows,
                                IsActive: sssActive,
                                RenderPassEvent: (int)UrpRenderPassEvent.AfterRenderingPrePasses,
                                OrderIndex: orderIdx,
                                SupportKind: sssActive ? Scene3DRendererFeatureSupportKind.Supported : Scene3DRendererFeatureSupportKind.Disabled,
                                Detail: sssActive
                                    ? "URP ScreenSpaceShadows active."
                                    : "URP ScreenSpaceShadows is disabled."));
                        }
                        else if (fullClassName == "HighlightPlus.HighlightPlusRenderPassFeature")
                        {
                            rendererFeatures.Add(ReadHighlightFeature(featureObj, featureScript, orderIdx, featureName, fullClassName, assemblyName));
                        }
                        else
                        {
                            rendererFeatures.Add(ReadUrpCustomRendererFeature(featureObj, featureScript, orderIdx, featureName, fullClassName, assemblyName));
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
                    {
                        Logger.Warning($"URP RendererFeature skipped: {ex.Message}");
                        rendererFeatures.Add(new Scene3DRendererFeatureDescriptor(
                            Name: $"MissingFeature[{orderIdx}]",
                            ClassName: "UnresolvedRendererFeature",
                            AssemblyName: string.Empty,
                            Kind: Scene3DUrpFeatureKind.UnknownCustom,
                            IsActive: false,
                            RenderPassEvent: (int)UrpRenderPassEvent.AfterRenderingOpaques,
                            OrderIndex: orderIdx,
                            SupportKind: Scene3DRendererFeatureSupportKind.MissingResource,
                            Detail: $"RendererFeature at index {orderIdx} could not be resolved: {ex.Message}"));
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"URP UniversalRendererData metadata skipped: {ex.Message}");
                provenance = SettingProvenance.Inferred;
            }
        }

        if (rendererFeatures.Count > 1)
        {
            rendererFeatures.Sort(static (a, b) =>
            {
                int cmp = a.RenderPassEvent.CompareTo(b.RenderPassEvent);
                if (cmp != 0) return cmp;
                cmp = a.OrderIndex.CompareTo(b.OrderIndex);
                if (cmp != 0) return cmp;
                return StringComparer.Ordinal.Compare(a.Name, b.Name);
            });
        }

        var settings = new Scene3DUrpRendererSettings(
            RenderingMode: renderingMode,
            DecalTechnique: decalTechnique,
            DBufferSurfaceData: dBufferSurfaceData,
            DecalLayers: decalLayers,
            DecalNormalBlend: decalNormalBlend,
            DecalMaxDrawDistance: decalMaxDrawDistance,
            SsaoEnabled: ssaoEnabled,
            SsaoIntensity: ssaoIntensity,
            SsaoRadius: ssaoRadius,
            SsaoDirectLightingStrength: ssaoDirectLightingStrength,
            ReflectionProbeBlending: probeBlending,
            ReflectionProbeBoxProjection: probeBoxProjection,
            ReflectionProbeAtlas: probeAtlas,
            Provenance: provenance)
        {
            AccurateGbufferNormals = accurateGbufferNormals,
            AdditionalLightsRenderingMode = additionalLightsRenderingMode,
            LightLayers = lightLayers,
            RequireDepthTexture = requireDepthTexture,
            RequireOpaqueTexture = requireOpaqueTexture,
            ScreenSpaceShadowsEnabled = screenSpaceShadowsEnabled,
            SsaoAfterOpaque = ssaoAfterOpaque,
            SsaoSource = ssaoSource,
            SsaoDownsample = ssaoDownsample,
            SsaoSampleCount = ssaoSampleCount,
            UrpGeneration = urpGeneration,
            RendererFeatures = rendererFeatures
        };
        var descriptor = new ResolvedRendererDescriptor(
            Index: activeRendererIndex,
            Name: rendererName,
            ScriptClassName: scriptClassName,
            RenderingPath: is2D ? RenderPathKind.Renderer2D : RenderPathKindMapping.FromUrpRenderingMode(renderingMode),
            Is2D: is2D,
            DecalsEnabled: settings.HasDecals,
            DecalTechnique: decalTechnique,
            SsaoEnabled: ssaoEnabled,
            AccurateGbufferNormals: accurateGbufferNormals,
            IntermediateTextureMode: intermediateTextureMode,
            FeatureClassNames: featureClassNames,
            Provenance: provenance)
        {
            RendererFeatures = rendererFeatures
        };
        return new UrpRendererInspection(settings, descriptor, rendererName);
    }

    private bool ReadUrpDecalRendererFeature(
        MonoBehaviour feature,
        MonoScript script,
        ref int decalTechnique,
        ref int dBufferSurfaceData,
        ref bool decalLayers,
        ref int decalNormalBlend,
        ref float decalMaxDrawDistance,
        out int resolvedFeatureTechnique)
    {
        resolvedFeatureTechnique = 1;
        if (TryReadFields(feature, script, out var fields) && fields != null)
        {
            bool active = !fields.Contains("m_Active") || ReadOptionalFlag(fields, "m_Active", true);
            var settingsDict = fields.Contains("m_Settings") && fields["m_Settings"] is IDictionary s ? s : fields;
            int rawTech = settingsDict.Contains("technique") && settingsDict["technique"] is int t ? t : 0;
            resolvedFeatureTechnique = rawTech == 2 ? 2 : 1;
            if (!active) return false;
            // URP Automatic(0) resolves to DBuffer(1) on desktop DX11.
            decalTechnique = resolvedFeatureTechnique;
            float maxDist = ReadOptionalFloat(settingsDict, "maxDrawDistance", 1000f);
            decalMaxDrawDistance = float.IsFinite(maxDist) && maxDist > 0f ? maxDist : 1000f;
            decalLayers = ReadOptionalFlag(settingsDict, "decalLayers", false);
            if (settingsDict.Contains("dBufferSettings") && settingsDict["dBufferSettings"] is IDictionary db
                && db.Contains("surfaceData") && db["surfaceData"] is int sd && sd is >= 0 and <= 2)
            {
                dBufferSurfaceData = sd;
            }
            if (settingsDict.Contains("screenSpaceSettings") && settingsDict["screenSpaceSettings"] is IDictionary ss
                && ss.Contains("normalBlend") && ss["normalBlend"] is int nb && nb is >= 0 and <= 2)
            {
                decalNormalBlend = nb;
            }
            return true;
        }

        if (PlayerRenderPipelineSettings.TryReadStrippedUrpDecalRendererFeature(feature, script, out var stripped))
        {
            resolvedFeatureTechnique = stripped.Technique == 2 ? 2 : 1;
            if (!stripped.Active) return false;
            decalTechnique = resolvedFeatureTechnique;
            decalMaxDrawDistance = stripped.MaxDrawDistance > 0f ? stripped.MaxDrawDistance : 1000f;
            decalLayers = stripped.DecalLayers;
            dBufferSurfaceData = stripped.DBufferSurfaceData;
            decalNormalBlend = stripped.ScreenSpaceNormalBlend;
            return true;
        }

        byte[] decalBody = ReadBinaryBody(feature, static (reader, end) => reader.ReadBytes(checked((int)(end - reader.Position))));
        if (LegacySrpStrippedDecoders.TryDecodeUrpDecalRendererFeature(
                decalBody, out bool lActive, out int lTech, out float lDist, out bool lLayers, out int lSurf, out int lNorm))
        {
            resolvedFeatureTechnique = lTech == 2 ? 2 : 1;
            if (!lActive) return false;
            decalTechnique = resolvedFeatureTechnique;
            decalMaxDrawDistance = lDist > 0f ? lDist : 1000f;
            decalLayers = lLayers;
            dBufferSurfaceData = lSurf;
            decalNormalBlend = lNorm;
            return true;
        }

        return false;
    }

    private bool ReadUrpSsaoFeature(
        MonoBehaviour feature,
        MonoScript script,
        ref bool ssaoEnabled,
        ref float ssaoIntensity,
        ref float ssaoRadius,
        ref float ssaoDirectLightingStrength,
        ref bool ssaoAfterOpaque,
        ref int ssaoSource,
        ref bool ssaoDownsample,
        ref int ssaoSampleCount,
        out bool featureAfterOpaque,
        out int featureSource,
        out bool featureDownsample,
        out int featureSampleCount)
    {
        featureAfterOpaque = false;
        featureSource = 0;
        featureDownsample = true;
        featureSampleCount = 0;
        if (TryReadFields(feature, script, out var fields) && fields != null)
        {
            bool active = !fields.Contains("m_Active") || ReadOptionalFlag(fields, "m_Active", true);
            var s = fields.Contains("m_Settings") && fields["m_Settings"] is IDictionary d ? d : fields;
            featureAfterOpaque = ReadOptionalFlag(s, "AfterOpaque", false);
            featureSource = s.Contains("Source") && s["Source"] is int src && src is 0 or 1 ? src : 0;
            featureDownsample = ReadOptionalFlag(s, "Downsample", true);
            if (s.Contains("SampleCount") && s["SampleCount"] is int sc && sc > 0)
            {
                featureSampleCount = sc;
            }
            else if (s.Contains("Samples") && s["Samples"] is int smp && smp is >= 0 and <= 2)
            {
                featureSampleCount = smp switch { 0 => 12, 1 => 8, 2 => 4, _ => 0 };
            }
            if (!active) return false;
            float intensity = ReadOptionalFloat(s, s.Contains("Intensity") ? "Intensity" : "m_Intensity", 0.5f);
            float radius = ReadOptionalFloat(s, s.Contains("Radius") ? "Radius" : "m_Radius", 0.35f);
            float direct = ReadOptionalFloat(s, s.Contains("DirectLightingStrength") ? "DirectLightingStrength" : "m_DirectLightingStrength", 0.25f);
            ssaoEnabled = true;
            ssaoIntensity = float.IsFinite(intensity) ? Math.Clamp(intensity, 0f, 4f) : 0.5f;
            ssaoRadius = float.IsFinite(radius) ? Math.Clamp(radius, 0.01f, 5f) : 0.35f;
            ssaoDirectLightingStrength = float.IsFinite(direct) ? Math.Clamp(direct, 0f, 1f) : 0.25f;
            ssaoAfterOpaque = featureAfterOpaque;
            ssaoSource = featureSource;
            ssaoDownsample = featureDownsample;
            ssaoSampleCount = featureSampleCount;
            return true;
        }

        if (PlayerRenderPipelineSettings.TryReadStrippedUrpSsaoFeature(feature, script, out var stripped))
        {
            featureAfterOpaque = stripped.AfterOpaque;
            featureSource = stripped.Source;
            featureDownsample = stripped.Downsample;
            featureSampleCount = stripped.SampleCount;
            if (!stripped.Active) return false;
            ssaoEnabled = true;
            ssaoIntensity = Math.Clamp(stripped.Intensity, 0f, 4f);
            ssaoRadius = Math.Clamp(stripped.Radius, 0.01f, 5f);
            ssaoDirectLightingStrength = Math.Clamp(stripped.DirectLightingStrength, 0f, 1f);
            ssaoAfterOpaque = featureAfterOpaque;
            ssaoSource = featureSource;
            ssaoDownsample = featureDownsample;
            ssaoSampleCount = featureSampleCount;
            return true;
        }

        byte[] ssaoBody = ReadBinaryBody(feature, static (reader, end) => reader.ReadBytes(checked((int)(end - reader.Position))));
        if (LegacySrpStrippedDecoders.TryDecodeUrpSsaoFeature(
                ssaoBody, out bool lActive, out float lIntensity, out float lRadius, out float lDirect,
                out bool lDownsample, out bool lAfterOpaque, out int lSource, out _, out int lSampleCount, out _))
        {
            featureAfterOpaque = lAfterOpaque;
            featureSource = lSource;
            featureDownsample = lDownsample;
            featureSampleCount = lSampleCount;
            if (!lActive) return false;
            ssaoEnabled = true;
            ssaoIntensity = Math.Clamp(lIntensity, 0f, 4f);
            ssaoRadius = Math.Clamp(lRadius, 0.01f, 5f);
            ssaoDirectLightingStrength = Math.Clamp(lDirect, 0f, 1f);
            ssaoAfterOpaque = featureAfterOpaque;
            ssaoSource = featureSource;
            ssaoDownsample = featureDownsample;
            ssaoSampleCount = featureSampleCount;
            return true;
        }

        return false;
    }

    private Scene3DRendererFeatureDescriptor ReadUrpRenderObjectsFeature(
        MonoBehaviour feature,
        MonoScript script,
        int orderIndex,
        string featureName,
        string fullClassName,
        string assemblyName)
    {
        if (TryReadFields(feature, script, out var fields) && fields != null)
        {
            var pass = SrpCustomPassReader.ReadUrpRendererFeature(fullClassName, fields, orderIndex);
            var settings = fields.Contains("settings") && fields["settings"] is IDictionary s ? s : fields;
            int queueType = 0;
            uint layerMask = pass.LayerMask;
            if (settings.Contains("filterSettings") && settings["filterSettings"] is IDictionary fs)
            {
                if (fs.Contains("RenderQueueType") && fs["RenderQueueType"] is int rq && rq is 0 or 1)
                    queueType = rq;
                if (fs.Contains("LayerMask"))
                    layerMask = ReadMaskValue(fs["LayerMask"], layerMask);
            }
            bool overrideDepth = ReadOptionalFlag(settings, "overrideDepthState", false);
            int depthFunc = settings.Contains("depthCompareFunction") && settings["depthCompareFunction"] is int dcf ? dcf : 4;
            bool writeDepth = ReadOptionalFlag(settings, "enableWrite", true);
            bool overrideStencil = false;
            int stencilRef = 0;
            int stencilCompareFunction = 8;
            int stencilPassOp = 0;
            int stencilFailOp = 0;
            int stencilZFailOp = 0;
            byte stencilReadMask = 255;
            byte stencilWriteMask = 255;
            if (settings.Contains("stencilSettings") && settings["stencilSettings"] is IDictionary st)
            {
                overrideStencil = ReadOptionalFlag(st, "overrideStencilState", false);
                stencilRef = ReadOptionalStencilInt(st, "stencilReference", 0, 0, 255);
                stencilCompareFunction = ReadOptionalStencilInt(st, "stencilCompareFunction", 8, 0, 8);
                stencilPassOp = ReadOptionalStencilInt(st, "passOperation", 0, 0, 7);
                stencilFailOp = ReadOptionalStencilInt(st, "failOperation", 0, 0, 7);
                stencilZFailOp = ReadOptionalStencilInt(st, "zFailOperation", 0, 0, 7);
                stencilReadMask = (byte)ReadOptionalStencilInt(st, "readMask", 255, 0, 255);
                stencilWriteMask = (byte)ReadOptionalStencilInt(st, "writeMask", 255, 0, 255);
            }
            var overrideMatRef = Scene3DAssetRef.Empty;
            int overridePassIndex = settings.Contains("overrideMaterialPassIndex") && settings["overrideMaterialPassIndex"] is int mpi ? mpi : 0;
            int overrideMode = settings.Contains("overrideMode") && settings["overrideMode"] is int om ? om : (pass.OverrideMaterial.IsNull ? 0 : 1);
            if (!pass.OverrideMaterial.IsNull)
            {
                overrideMatRef = TryBuildMaterialAssetRef(feature.assetsFile, pass.OverrideMaterial.FileId, pass.OverrideMaterial.PathId);
            }
            var supportKind = !pass.Enabled
                ? Scene3DRendererFeatureSupportKind.Disabled
                : overrideMode == 1 && !pass.OverrideMaterial.IsNull && !overrideMatRef.IsValid
                    ? Scene3DRendererFeatureSupportKind.MissingResource
                    : overrideMode == 2
                        ? Scene3DRendererFeatureSupportKind.PartiallySupported
                        : Scene3DRendererFeatureSupportKind.Supported;
            string detail = supportKind switch
            {
                Scene3DRendererFeatureSupportKind.Disabled => "URP RenderObjects feature is disabled.",
                Scene3DRendererFeatureSupportKind.MissingResource => "URP RenderObjects override material is missing or unresolved.",
                Scene3DRendererFeatureSupportKind.PartiallySupported => "URP RenderObjects uses overrideShader without an override material; geometry/state overrides preserved.",
                _ => $"URP RenderObjects active (event={pass.InjectionPointName}, queue={(queueType == 1 ? "Transparent" : "Opaque")}, layerMask=0x{layerMask:X8})."
            };
            return new Scene3DRendererFeatureDescriptor(
                Name: featureName,
                ClassName: fullClassName,
                AssemblyName: assemblyName,
                Kind: Scene3DUrpFeatureKind.RenderObjects,
                IsActive: pass.Enabled,
                RenderPassEvent: pass.InjectionOrder,
                OrderIndex: orderIndex,
                SupportKind: supportKind,
                Detail: detail,
                LayerMask: layerMask,
                RenderQueueType: queueType,
                OverrideDepthState: overrideDepth,
                WriteDepth: writeDepth,
                DepthCompareFunction: depthFunc,
                OverrideStencil: overrideStencil,
                StencilRef: stencilRef,
                OverrideMaterial: overrideMatRef,
                FullScreenPassIndex: overridePassIndex,
                StencilCompareFunction: stencilCompareFunction,
                StencilPassOp: stencilPassOp,
                StencilFailOp: stencilFailOp,
                StencilZFailOp: stencilZFailOp,
                StencilReadMask: stencilReadMask,
                StencilWriteMask: stencilWriteMask);
        }

        // Stripped binary fallback for RenderObjects.
        var file = feature.assetsFile;
        var decoded = ReadBinaryBody(feature, (reader, end) =>
        {
            if (end - reader.Position < 20)
                return ((bool Ok, bool Active, int Event, int QueueType, uint LayerMask, PPtr<Material> OverrideMat, int PassIndex, bool OverrideDepth, int DepthFunc, bool WriteDepth, bool OverrideStencil, int StencilRef, int StencilCompare, int StencilPass, int StencilFail, int StencilZFail, byte StencilReadMask, byte StencilWriteMask, int OverrideMode)?)null;
            bool active = ReadAlignedBool(reader, end);
            if (!TrySkipAlignedUtf8String(reader, end)) // passTag
                return null;
            if (end - reader.Position < 12)
                return null;
            int passEvent = reader.ReadInt32();
            int queueType = reader.ReadInt32();
            uint layerMask = reader.ReadUInt32();
            if (passEvent is < 0 or > 1000 || queueType is < 0 or > 1)
                return null;
            if (end - reader.Position < 4)
                return null;
            int passNamesCount = reader.ReadInt32();
            if (passNamesCount < 0)
                return null;
            for (int i = 0; i < passNamesCount; i++)
            {
                if (!TrySkipAlignedUtf8String(reader, end))
                    return null;
            }
            if (end - reader.Position < 28)
                return null;
            // CameraSettings is optional or located at the tail depending on URP version; read overrideMaterial(12) + passIndex(4).
            var matPtr = new PPtr<Material>(reader);
            int passIdx = reader.ReadInt32();
            if (matPtr.m_FileID < 0 || matPtr.m_FileID > (file.m_Externals?.Count ?? 0) || passIdx < 0)
                return null;
            int overrideMode = matPtr.IsNull ? 0 : 1;
            bool overrideDepth = false;
            int depthFunc = 4;
            bool writeDepth = true;
            bool overrideStencil = false;
            int stencilRef = 0;
            int stencilCompare = 8;
            int stencilPass = 0;
            int stencilFail = 0;
            int stencilZFail = 0;
            byte stencilReadMask = 255;
            byte stencilWriteMask = 255;
            // URP 14-17 includes overrideShader(12), overrideShaderPassIndex(4), overrideMode(4) before depth/stencil flags.
            if (end - reader.Position >= 32)
            {
                long savePos = reader.Position;
                var shPtr = new PPtr<Shader>(reader);
                int shPassIdx = reader.ReadInt32();
                int rawMode = reader.ReadInt32();
                if (shPtr.m_FileID >= 0 && shPtr.m_FileID <= (file.m_Externals?.Count ?? 0) && shPassIdx >= 0 && rawMode is >= 0 and <= 2)
                {
                    overrideMode = rawMode;
                }
                else
                {
                    reader.Position = savePos;
                }
            }
            if (end - reader.Position >= 12)
            {
                long saveDepth = reader.Position;
                int rawOd = reader.ReadInt32();
                int rawDcf = reader.ReadInt32();
                int rawWd = reader.ReadInt32();
                if ((rawOd is 0 or 1) && (rawDcf is >= 0 and <= 8) && (rawWd is 0 or 1))
                {
                    overrideDepth = rawOd != 0;
                    depthFunc = rawDcf;
                    writeDepth = rawWd != 0;
                }
                else
                {
                    reader.Position = saveDepth;
                }
            }
            if (end - reader.Position >= 8)
            {
                int rawOs = reader.ReadInt32();
                int rawSr = reader.ReadInt32();
                if ((rawOs is 0 or 1) && (rawSr is >= 0 and <= 255))
                {
                    overrideStencil = rawOs != 0;
                    stencilRef = rawSr;
                    if (end - reader.Position >= 16)
                    {
                        long saveStencilOps = reader.Position;
                        int rawComp = reader.ReadInt32();
                        int rawPass = reader.ReadInt32();
                        int rawFail = reader.ReadInt32();
                        int rawZFail = reader.ReadInt32();
                        if ((rawComp is >= 0 and <= 8)
                            && (rawPass is >= 0 and <= 7)
                            && (rawFail is >= 0 and <= 7)
                            && (rawZFail is >= 0 and <= 7))
                        {
                            stencilCompare = rawComp;
                            stencilPass = rawPass;
                            stencilFail = rawFail;
                            stencilZFail = rawZFail;
                        }
                        else
                        {
                            reader.Position = saveStencilOps;
                        }
                    }
                }
            }
            return (true, active, passEvent, queueType, layerMask, matPtr, passIdx, overrideDepth, depthFunc, writeDepth, overrideStencil, stencilRef, stencilCompare, stencilPass, stencilFail, stencilZFail, stencilReadMask, stencilWriteMask, overrideMode);
        });

        if (decoded is { Ok: true } d)
        {
            var matRef = !d.OverrideMat.IsNull ? TryBuildMaterialAssetRef(file, d.OverrideMat.m_FileID, d.OverrideMat.m_PathID) : Scene3DAssetRef.Empty;
            var supportKind = !d.Active
                ? Scene3DRendererFeatureSupportKind.Disabled
                : d.OverrideMode == 1 && !d.OverrideMat.IsNull && !matRef.IsValid
                    ? Scene3DRendererFeatureSupportKind.MissingResource
                    : d.OverrideMode == 2
                        ? Scene3DRendererFeatureSupportKind.PartiallySupported
                        : Scene3DRendererFeatureSupportKind.Supported;
            return new Scene3DRendererFeatureDescriptor(
                Name: featureName,
                ClassName: fullClassName,
                AssemblyName: assemblyName,
                Kind: Scene3DUrpFeatureKind.RenderObjects,
                IsActive: d.Active,
                RenderPassEvent: d.Event,
                OrderIndex: orderIndex,
                SupportKind: supportKind,
                Detail: d.Active
                    ? $"URP RenderObjects (stripped) active (event={d.Event}, queue={(d.QueueType == 1 ? "Transparent" : "Opaque")}, layerMask=0x{d.LayerMask:X8})."
                    : "URP RenderObjects feature is disabled.",
                LayerMask: d.LayerMask,
                RenderQueueType: d.QueueType,
                OverrideDepthState: d.OverrideDepth,
                WriteDepth: d.WriteDepth,
                DepthCompareFunction: d.DepthFunc,
                OverrideStencil: d.OverrideStencil,
                StencilRef: d.StencilRef,
                OverrideMaterial: matRef,
                FullScreenPassIndex: d.PassIndex,
                StencilCompareFunction: d.StencilCompare,
                StencilPassOp: d.StencilPass,
                StencilFailOp: d.StencilFail,
                StencilZFailOp: d.StencilZFail,
                StencilReadMask: d.StencilReadMask,
                StencilWriteMask: d.StencilWriteMask);
        }

        return ReadUrpCustomRendererFeature(feature, script, orderIndex, featureName, fullClassName, assemblyName, Scene3DUrpFeatureKind.RenderObjects);

        static int ReadOptionalStencilInt(IDictionary dict, string key, int fallback, int min, int max)
        {
            if (!dict.Contains(key) || dict[key] == null)
            {
                return fallback;
            }
            int parsed = dict[key] switch
            {
                int i => i,
                uint u => unchecked((int)u),
                byte b => b,
                sbyte sb => sb,
                short s => s,
                ushort us => us,
                long l => (int)Math.Clamp(l, min, max),
                _ => fallback
            };
            return parsed >= min && parsed <= max ? parsed : fallback;
        }
    }

    private Scene3DRendererFeatureDescriptor ReadUrpFullScreenPassFeature(
        MonoBehaviour feature,
        MonoScript script,
        int orderIndex,
        string featureName,
        string fullClassName,
        string assemblyName)
    {
        if (TryReadFields(feature, script, out var fields) && fields != null)
        {
            var pass = SrpCustomPassReader.ReadUrpRendererFeature(fullClassName, fields, orderIndex);
            bool fetchColor = ReadOptionalFlag(fields, "fetchColorBuffer", false);
            int requirements = fields.Contains("requirements") && fields["requirements"] is int req ? req : 0;
            if (fetchColor) requirements |= 4;
            int passIndex = fields.Contains("passIndex") && fields["passIndex"] is int pi && pi >= 0 ? pi : 0;
            int injectionPoint = fields.Contains("injectionPoint") && fields["injectionPoint"] is int ip
                ? ip
                : pass.InjectionOrder;
            var matRef = Scene3DAssetRef.Empty;
            if (fields.Contains("passMaterial"))
            {
                var matPtr = Pointer<Material>(fields["passMaterial"], feature.assetsFile);
                if (!matPtr.IsNull)
                    matRef = TryBuildMaterialAssetRef(feature.assetsFile, matPtr.m_FileID, matPtr.m_PathID);
            }
            var supportKind = !pass.Enabled
                ? Scene3DRendererFeatureSupportKind.Disabled
                : !matRef.IsValid
                    ? Scene3DRendererFeatureSupportKind.MissingResource
                    : Scene3DRendererFeatureSupportKind.Supported;
            string detail = supportKind switch
            {
                Scene3DRendererFeatureSupportKind.Disabled => "URP FullScreenPassRendererFeature is disabled.",
                Scene3DRendererFeatureSupportKind.MissingResource => "URP FullScreenPassRendererFeature passMaterial is missing or unresolved.",
                _ => $"URP FullScreenPassRendererFeature active (event={injectionPoint}, passIndex={passIndex}, requirements=0x{requirements:X})."
            };
            return new Scene3DRendererFeatureDescriptor(
                Name: featureName,
                ClassName: fullClassName,
                AssemblyName: assemblyName,
                Kind: Scene3DUrpFeatureKind.FullScreenPass,
                IsActive: pass.Enabled,
                RenderPassEvent: injectionPoint,
                OrderIndex: orderIndex,
                SupportKind: supportKind,
                Detail: detail,
                FullScreenRequirements: requirements,
                OverrideMaterial: matRef,
                FullScreenPassIndex: passIndex);
        }

        var file = feature.assetsFile;
        var decoded = ReadBinaryBody(feature, (reader, end) =>
        {
            if (end - reader.Position < 32)
                return ((bool Active, int InjectionPoint, int Requirements, PPtr<Material> PassMat, int PassIndex)?)null;
            bool active = ReadAlignedBool(reader, end);
            int injectionPoint = reader.ReadInt32();
            bool fetchColor = ReadAlignedBool(reader, end);
            int requirements = reader.ReadInt32();
            var passMat = new PPtr<Material>(reader);
            int passIndex = reader.ReadInt32();
            if (injectionPoint is < 0 or > 1000
                || requirements is < 0 or > 31
                || passMat.m_FileID < 0 || passMat.m_FileID > (file.m_Externals?.Count ?? 0)
                || passIndex < 0)
            {
                return null;
            }
            if (fetchColor) requirements |= 4;
            return (active, injectionPoint, requirements, passMat, passIndex);
        });

        if (decoded is { } d)
        {
            var matRef = !d.PassMat.IsNull ? TryBuildMaterialAssetRef(file, d.PassMat.m_FileID, d.PassMat.m_PathID) : Scene3DAssetRef.Empty;
            var supportKind = !d.Active
                ? Scene3DRendererFeatureSupportKind.Disabled
                : !matRef.IsValid
                    ? Scene3DRendererFeatureSupportKind.MissingResource
                    : Scene3DRendererFeatureSupportKind.Supported;
            return new Scene3DRendererFeatureDescriptor(
                Name: featureName,
                ClassName: fullClassName,
                AssemblyName: assemblyName,
                Kind: Scene3DUrpFeatureKind.FullScreenPass,
                IsActive: d.Active,
                RenderPassEvent: d.InjectionPoint,
                OrderIndex: orderIndex,
                SupportKind: supportKind,
                Detail: supportKind switch
                {
                    Scene3DRendererFeatureSupportKind.Disabled => "URP FullScreenPassRendererFeature is disabled.",
                    Scene3DRendererFeatureSupportKind.MissingResource => "URP FullScreenPassRendererFeature passMaterial is missing or unresolved.",
                    _ => $"URP FullScreenPassRendererFeature (stripped) active (event={d.InjectionPoint}, passIndex={d.PassIndex}, requirements=0x{d.Requirements:X})."
                },
                FullScreenRequirements: d.Requirements,
                OverrideMaterial: matRef,
                FullScreenPassIndex: d.PassIndex);
        }

        return ReadUrpCustomRendererFeature(feature, script, orderIndex, featureName, fullClassName, assemblyName, Scene3DUrpFeatureKind.FullScreenPass);
    }

    private bool ReadUrpScreenSpaceShadowsFeature(MonoBehaviour feature, MonoScript script)
    {
        if (TryReadFields(feature, script, out var fields) && fields != null)
        {
            return !fields.Contains("m_Active") || ReadOptionalFlag(fields, "m_Active", true);
        }

        return ReadBinaryBody(feature, static (reader, end) =>
        {
            if (end - reader.Position < 4) return false;
            return ReadAlignedBool(reader, end);
        });
    }

    private Scene3DRendererFeatureDescriptor ReadUrpCustomRendererFeature(
        MonoBehaviour feature,
        MonoScript script,
        int orderIndex,
        string featureName,
        string fullClassName,
        string assemblyName,
        Scene3DUrpFeatureKind kind = Scene3DUrpFeatureKind.UnknownCustom)
    {
        const string customCodeUnavailable = "AssetStudio does not run this feature's custom C# code. Its effect is unavailable in the preview.";
        if (TryReadFields(feature, script, out var fields) && fields != null)
        {
            var pass = SrpCustomPassReader.ReadUrpRendererFeature(fullClassName, fields, orderIndex);
            var overrideMat = !pass.OverrideMaterial.IsNull
                ? TryBuildMaterialAssetRef(feature.assetsFile, pass.OverrideMaterial.FileId, pass.OverrideMaterial.PathId)
                : Scene3DAssetRef.Empty;
            var supportKind = !pass.Enabled
                ? Scene3DRendererFeatureSupportKind.Disabled
                : Scene3DRendererFeatureSupportKind.UnavailableCustomLogic;
            string detail = !pass.Enabled
                ? $"Custom ScriptableRendererFeature '{fullClassName}' (assembly '{assemblyName}') is disabled."
                : customCodeUnavailable;
            if (pass.Enabled && pass.MissingInputDiagnostics.Count > 0)
            {
                detail += $" Missing inputs: {string.Join("; ", pass.MissingInputDiagnostics.Select(static d => d.InputName))}.";
            }
            return new Scene3DRendererFeatureDescriptor(
                Name: featureName,
                ClassName: fullClassName,
                AssemblyName: assemblyName,
                Kind: kind,
                IsActive: pass.Enabled,
                RenderPassEvent: pass.InjectionOrder,
                OrderIndex: orderIndex,
                SupportKind: supportKind,
                Detail: detail,
                LayerMask: pass.LayerMask,
                OverrideMaterial: overrideMat);
        }

        bool active = ReadBinaryBody(feature, static (reader, end) =>
        {
            if (end - reader.Position < 4) return true;
            byte b = reader.ReadByte();
            return b <= 1 ? b != 0 : true;
        });
        return new Scene3DRendererFeatureDescriptor(
            Name: featureName,
            ClassName: fullClassName,
            AssemblyName: assemblyName,
            Kind: kind,
            IsActive: active,
            RenderPassEvent: (int)UrpRenderPassEvent.AfterRenderingOpaques,
            OrderIndex: orderIndex,
            SupportKind: active ? Scene3DRendererFeatureSupportKind.UnavailableCustomLogic : Scene3DRendererFeatureSupportKind.Disabled,
            Detail: active
                ? customCodeUnavailable
                : $"Custom ScriptableRendererFeature '{fullClassName}' (assembly '{assemblyName}') is disabled.");
    }

    private Scene3DAssetRef TryBuildMaterialAssetRef(SerializedFile ownerFile, int fileId, long pathId)
    {
        if (pathId == 0) return Scene3DAssetRef.Empty;
        if (resolveAssetRef != null)
        {
            var r = resolveAssetRef(ownerFile, fileId, pathId);
            if (r.IsValid) return r;
        }
        try
        {
            var ptr = new PPtr<Material>(fileId, pathId, ownerFile);
            var target = Target(ownerFile, ptr);
            return new Scene3DAssetRef(target.fileName, pathId, AssetHandle.BuildUniqueID(target, pathId));
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
            return new Scene3DAssetRef(ownerFile.fileName, pathId);
        }
    }

    private static uint ReadMaskValue(object? raw, uint fallback) => raw switch
    {
        uint u => u,
        int i => unchecked((uint)i),
        IDictionary d when d.Contains("m_Bits") && d["m_Bits"] is uint bu => bu,
        IDictionary d when d.Contains("m_Bits") && d["m_Bits"] is int bi => unchecked((uint)bi),
        _ => fallback
    };

    private static bool TrySkipAlignedUtf8String(ObjectReader reader, long end)
    {
        if (end - reader.Position < sizeof(int)) return false;
        int len = reader.ReadInt32();
        if (len < 0) return false;
        long aligned = ((long)len + 3L) & ~3L;
        if (aligned > end - reader.Position) return false;
        reader.Position += aligned;
        return true;
    }

    private bool TryReadStrippedUniversalPipelineSafe(
        MonoBehaviour asset,
        MonoScript script,
        out PlayerRenderPipelineSettings.StrippedUniversalPipelineData data)
    {
        try
        {
            if (PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(asset, script, out data))
            {
                return true;
            }
        }
        catch (InvalidDataException)
        {
        }

        byte[] body;
        try
        {
            body = ReadBinaryBody(asset, static (reader, end) => reader.ReadBytes(checked((int)(end - reader.Position))));
        }
        catch (InvalidDataException)
        {
            data = default;
            return false;
        }
        if (LegacySrpStrippedDecoders.TryDecodeLegacyUrpPipelineAsset(body, out var legacy))
        {
            var renderers = new PPtr<MonoBehaviour>[legacy.Renderers.Count];
            for (int i = 0; i < legacy.Renderers.Count; i++)
            {
                renderers[i] = new PPtr<MonoBehaviour>(legacy.Renderers[i].FileId, legacy.Renderers[i].PathId, asset.assetsFile);
            }
            data = new PlayerRenderPipelineSettings.StrippedUniversalPipelineData(
                renderers,
                legacy.DefaultRendererIndex,
                legacy.RequireDepthTexture,
                legacy.RequireOpaqueTexture,
                legacy.SupportsHdr,
                legacy.ColorGradingMode,
                AdditionalLightsRenderingMode: legacy.AdditionalLightsRenderingMode,
                UseRenderingLayers: legacy.UseRenderingLayers,
                AssetVersion: legacy.AssetVersion);
            return true;
        }

        data = default;
        return false;
    }

    private static RenderPipelineFamily ClassifyPipelineFamily(MonoScript script)
    {
        if (script is { m_Namespace: Universal, m_ClassName: "UniversalRenderPipelineAsset" })
            return RenderPipelineFamily.Urp;
        if (script is { m_ClassName: "HDRenderPipelineAsset" }
            && script.m_Namespace is "UnityEngine.Rendering.HighDefinition" or "UnityEngine.Experimental.Rendering.HDPipeline")
            return RenderPipelineFamily.Hdrp;
        if (script is { m_ClassName: "LightweightRenderPipelineAsset" }
            && PlayerRenderPipelineSettings.IsLwrpNamespace(script.m_Namespace))
            return RenderPipelineFamily.Lwrp;
        if (script.m_ClassName != null
            && script.m_ClassName.EndsWith("RenderPipelineAsset", StringComparison.Ordinal)
            && !string.Equals(script.m_ClassName, "RenderPipelineAsset", StringComparison.Ordinal))
            return RenderPipelineFamily.CustomSrp;
        return RenderPipelineFamily.Unknown;
    }

    private List<SerializedFile> CollectPlayerSettingsScopeFiles(SerializedFile playerSettings, SerializedFile? extraFile = null)
    {
        var seenFiles = new HashSet<SerializedFile>();
        var scopeFiles = new List<SerializedFile>(3);
        void AddFile(SerializedFile? sf)
        {
            if (sf != null && seenFiles.Add(sf)) scopeFiles.Add(sf);
        }

        AddFile(playerSettings);
        if (playerSettings.m_Externals != null)
        {
            for (int i = 0; i < playerSettings.m_Externals.Count; i++)
            {
                string extName = playerSettings.m_Externals[i].fileName;
                if (!string.Equals(extName, "globalgamemanagers.assets", StringComparison.OrdinalIgnoreCase)
                    && !string.Equals(extName, "mainData", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                try
                {
                    AddFile(Target(playerSettings, new PPtr<Object>(i + 1, 1L, playerSettings)));
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                }
            }
        }
        AddFile(extraFile);
        return scopeFiles;
    }

    private List<PipelineAssetCandidate> DiscoverPipelineAssetCandidates(
        SerializedFile playerSettings,
        SerializedFile[]? sceneFilesForFallback,
        SerializedFile? winnerFile = null)
    {
        var orderedFiles = CollectPlayerSettingsScopeFiles(playerSettings, winnerFile);
        if (sceneFilesForFallback != null)
        {
            for (int i = 0; i < sceneFilesForFallback.Length; i++)
            {
                var sf = sceneFilesForFallback[i];
                if (sf != null && !orderedFiles.Contains(sf))
                    orderedFiles.Add(sf);
            }
        }

        var results = new List<PipelineAssetCandidate>();
        var seenAssets = new HashSet<(SerializedFile, long)>();
        foreach (var sf in orderedFiles)
        {
            if (sf.m_Types?.Any(t => t.classID == (int)ClassIDType.MonoBehaviour) != true)
                continue;

            // Pre-filter via MonoScript definitions in this file so files without multiple pipeline scripts avoid decoding unrelated MonoBehaviours.
            HashSet<long>? localPipelineScriptIds = null;
            bool hasLocalMonoScripts = false;
            bool hasExternalDeps = sf.m_Externals is { Count: > 0 };
            for (int i = 0; i < sf.m_Objects.Count; i++)
            {
                var objInfo = sf.m_Objects[i];
                if (objInfo.classID != (int)ClassIDType.MonoScript) continue;
                hasLocalMonoScripts = true;
                try
                {
                    var ms = ObjectAt<MonoScript>(sf, objInfo.m_PathID);
                    if (ClassifyPipelineFamily(ms) != RenderPipelineFamily.Unknown)
                    {
                        localPipelineScriptIds ??= new HashSet<long>();
                        localPipelineScriptIds.Add(objInfo.m_PathID);
                    }
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                }
            }

            if (hasLocalMonoScripts && !hasExternalDeps && localPipelineScriptIds == null)
                continue;

            var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
            foreach (var info in sf.m_Objects)
            {
                if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
                token.ThrowIfCancellationRequested();

                MonoScript? candidateScript;
                MonoBehaviour? loadedObj;
                try
                {
                    candidateScript = ComponentScript(sf, info, scriptsByType, out loadedObj);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    continue;
                }
                if (candidateScript == null) continue;
                var family = ClassifyPipelineFamily(candidateScript);
                if (family == RenderPipelineFamily.Unknown) continue;
                if (!seenAssets.Add((sf, info.m_PathID))) continue;
                var asset = loadedObj ?? ObjectAt<MonoBehaviour>(sf, info.m_PathID);
                results.Add(new PipelineAssetCandidate(asset, candidateScript, family, sf.fileName));
            }
        }
        return results;
    }

    private void CollectCompetingPipelineConflicts(
        SerializedFile[] files,
        SerializedFile playerSettings,
        MonoBehaviour? winnerAsset,
        RenderPipelineFamily winnerFamily,
        string chosenSource,
        List<ResolvedPipelineConflict> conflicts)
    {
        // Restrict authoritative conflict inspection to the player settings container (globalgamemanagers + globalgamemanagers.assets)
        // and the winning pipeline file so scene loading never scans unrelated bundles or assets in AssetsManager.
        var candidates = DiscoverPipelineAssetCandidates(playerSettings, sceneFilesForFallback: null, winnerFile: winnerAsset?.assetsFile);
        foreach (var candidate in candidates)
        {
            bool isWinner = winnerAsset != null
                && ReferenceEquals(candidate.Asset.assetsFile, winnerAsset.assetsFile)
                && candidate.Asset.m_PathID == winnerAsset.m_PathID;
            if (isWinner) continue;
            if (winnerFamily != RenderPipelineFamily.Unknown && candidate.Family == winnerFamily && winnerAsset != null)
            {
                conflicts.Add(new ResolvedPipelineConflict(
                    "CompetingPipelineAsset",
                    $"Ignored secondary {candidate.Family} pipeline asset '{candidate.Asset.m_Name}' in '{candidate.SourceFileName}' in favor of '{chosenSource}'.",
                    ChosenSource: chosenSource,
                    IgnoredSource: $"{candidate.SourceFileName}#{candidate.Asset.m_PathID} ({candidate.Asset.m_Name})"));
            }
            else
            {
                conflicts.Add(new ResolvedPipelineConflict(
                    "CompetingPipelineAsset",
                    $"Ignored competing {candidate.Family} pipeline asset '{candidate.Asset.m_Name}' in '{candidate.SourceFileName}' in favor of '{chosenSource}'.",
                    ChosenSource: chosenSource,
                    IgnoredSource: $"{candidate.SourceFileName}#{candidate.Asset.m_PathID} ({candidate.Asset.m_Name})"));
            }
        }
    }

    private RenderPipelineFamily InferPipelineFamilyFromActiveCameras(List<CameraSource> sources)
    {
        foreach (var source in sources)
        {
            if (!source.Info.IsActive) continue;
            foreach (var ptr in source.Owner.m_Components)
            {
                if (ptr.m_FileID != 0 || !source.Owner.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info)
                    || info.classID != (int)ClassIDType.MonoBehaviour)
                    continue;
                try
                {
                    var mb = ObjectAt<MonoBehaviour>(source.Owner.assetsFile, info.m_PathID);
                    if (mb.m_Enabled == 0 || mb.m_Script.IsNull) continue;
                    var script = Script(mb);
                    if (script is { m_Namespace: Universal, m_ClassName: "UniversalAdditionalCameraData" })
                        return RenderPipelineFamily.Urp;
                    if (script is { m_ClassName: "HDAdditionalCameraData" }
                        && script.m_Namespace is "UnityEngine.Rendering.HighDefinition" or "UnityEngine.Experimental.Rendering.HDPipeline")
                        return RenderPipelineFamily.Hdrp;
                    if (script is { m_ClassName: "LWRPAdditionalCameraData" or "LightweightAdditionalCameraData" }
                        && PlayerRenderPipelineSettings.IsLwrpNamespace(script.m_Namespace))
                        return RenderPipelineFamily.Lwrp;
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                }
            }
        }
        return RenderPipelineFamily.Unknown;
    }

    private RenderPipelineFamily InferPipelineFamilyFromRendererOrGlobalReferences(SerializedFile[] files, SerializedFile playerSettings)
    {
        var ordered = new List<SerializedFile> { playerSettings };
        foreach (var f in files)
        {
            if (!ordered.Contains(f)) ordered.Add(f);
        }
        foreach (var sf in ordered)
        {
            if (sf.m_Types?.Any(t => t.classID == (int)ClassIDType.MonoBehaviour) != true)
                continue;
            var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
            foreach (var info in sf.m_Objects)
            {
                if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
                token.ThrowIfCancellationRequested();
                MonoScript? script;
                try
                {
                    script = ComponentScript(sf, info, scriptsByType, out _);
                }
                catch (Exception ex) when (ex is InvalidDataException or IOException)
                {
                    continue;
                }
                if (script == null) continue;
                if (script is { m_Namespace: Universal, m_ClassName: "UniversalRenderPipelineGlobalSettings" or "UniversalRendererData" or "ForwardRendererData" or "Renderer2DData" })
                    return RenderPipelineFamily.Urp;
                if (script is { m_ClassName: "HDRenderPipelineGlobalSettings" }
                    && script.m_Namespace is "UnityEngine.Rendering.HighDefinition" or "UnityEngine.Experimental.Rendering.HDPipeline")
                    return RenderPipelineFamily.Hdrp;
                if (script is { m_ClassName: "ForwardRendererData" or "LightweightForwardRendererData" }
                    && PlayerRenderPipelineSettings.IsLwrpNamespace(script.m_Namespace))
                    return RenderPipelineFamily.Lwrp;
            }
        }
        return RenderPipelineFamily.Unknown;
    }

    private MonoBehaviour? TryFindPipelineAssetFallback(
        SerializedFile[] files,
        List<CameraSource> sources,
        SerializedFile playerSettings,
        out MonoScript? script,
        out string chosenSource,
        List<ResolvedPipelineConflict> conflicts)
    {
        script = null;
        chosenSource = "Fallback";
        var candidates = DiscoverPipelineAssetCandidates(playerSettings, sceneFilesForFallback: files);
        if (candidates.Count == 0)
            return null;

        PipelineAssetCandidate? selected = null;
        var cameraFamily = InferPipelineFamilyFromActiveCameras(sources);
        if (cameraFamily != RenderPipelineFamily.Unknown)
        {
            selected = candidates.FirstOrDefault(c => c.Family == cameraFamily);
            if (selected is { Asset: not null })
                chosenSource = $"ActiveCameraAdditionalData ({cameraFamily}) -> {selected.Value.Asset.m_Name}";
        }

        if (selected is not { Asset: not null })
        {
            var refFamily = InferPipelineFamilyFromRendererOrGlobalReferences(files, playerSettings);
            if (refFamily != RenderPipelineFamily.Unknown)
            {
                selected = candidates.FirstOrDefault(c => c.Family == refFamily);
                if (selected is { Asset: not null })
                    chosenSource = $"RendererOrGlobalSettings ({refFamily}) -> {selected.Value.Asset.m_Name}";
            }
        }

        if (selected is not { Asset: not null })
        {
            selected = candidates.OrderBy(c => PipelineFallbackRank(c.Family)).First();
            chosenSource = $"AssetFallback ({selected.Value.Family}) -> {selected.Value.Asset.m_Name}";
        }

        var winner = selected.Value;
        foreach (var candidate in candidates)
        {
            if (ReferenceEquals(candidate.Asset.assetsFile, winner.Asset.assetsFile)
                && candidate.Asset.m_PathID == winner.Asset.m_PathID)
                continue;
            conflicts.Add(new ResolvedPipelineConflict(
                "CompetingPipelineAsset",
                $"Ignored competing {candidate.Family} pipeline asset '{candidate.Asset.m_Name}' in '{candidate.SourceFileName}' in favor of '{chosenSource}'.",
                ChosenSource: chosenSource,
                IgnoredSource: $"{candidate.SourceFileName}#{candidate.Asset.m_PathID} ({candidate.Asset.m_Name})"));
        }

        script = winner.Script;
        return winner.Asset;

        static int PipelineFallbackRank(RenderPipelineFamily family) => family switch
        {
            RenderPipelineFamily.Urp => 0,
            RenderPipelineFamily.Hdrp => 1,
            RenderPipelineFamily.Lwrp => 2,
            RenderPipelineFamily.CustomSrp => 3,
            _ => 4
        };
    }

    private PlayerSettingsMetadata ReadPlayerSettingsMetadata(SerializedFile playerSettings)
    {
        string colorSpaceName = "Unknown";
        int activeQualityIndex = 0;
        string activeQualityName = string.Empty;
        bool qualityOverrideActive = false;
        bool selectedFromQualitySettings = false;
        RenderPathKind builtInTierPath = RenderPathKind.Unknown;
        BuildTarget platform = playerSettings.m_TargetPlatform;
        SettingProvenance provenance = SettingProvenance.Default;

        try
        {
            var playerSnapshot = PlayerRenderPipelineSettings.ReadPlayerSettingsSnapshot(playerSettings);
            colorSpaceName = playerSnapshot.ActiveColorSpaceName;
            if (playerSnapshot.TargetPlatform != BuildTarget.NoTarget && playerSnapshot.TargetPlatform != BuildTarget.UnknownPlatform)
            {
                platform = playerSnapshot.TargetPlatform;
            }
            if (playerSnapshot.ColorSpaceProvenance == SettingProvenance.SerializedProven)
            {
                provenance = SettingProvenance.SerializedProven;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
        }

        try
        {
            var qualitySnapshot = PlayerRenderPipelineSettings.ReadQualitySettingsSnapshot(playerSettings, typeTrees, platform);
            if (qualitySnapshot.HasSerializedObject && qualitySnapshot.Provenance != SettingProvenance.Default)
            {
                activeQualityIndex = qualitySnapshot.ActiveQualityIndex;
                activeQualityName = qualitySnapshot.ActiveQualityName;
                qualityOverrideActive = qualitySnapshot.QualityOverrideActive;
                selectedFromQualitySettings = qualitySnapshot.QualityOverrideActive;
                provenance = SettingProvenance.SerializedProven;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
        }

        try
        {
            var graphicsSnapshot = PlayerRenderPipelineSettings.ReadGraphicsSettingsSnapshot(playerSettings, typeTrees, platform);
            var selectedTier = PlayerRenderPipelineSettings.SelectEffectiveTier(graphicsSnapshot.Tiers, platform);
            if (selectedTier != null && selectedTier.RenderingPath != RenderPathKind.Unknown)
            {
                builtInTierPath = selectedTier.RenderingPath;
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException)
        {
        }

        return new PlayerSettingsMetadata(
            colorSpaceName,
            activeQualityIndex,
            activeQualityName,
            qualityOverrideActive,
            builtInTierPath,
            platform,
            selectedFromQualitySettings,
            provenance);
    }

    private static bool ReadOptionalIntOrBoolFlag(IDictionary fields, string key, bool fallback)
    {
        if (!fields.Contains(key)) return fallback;
        return fields[key] switch
        {
            bool b => b,
            byte u8 => u8 != 0,
            sbyte s8 => s8 != 0,
            int i32 => i32 != 0,
            uint u32 => u32 != 0,
            _ => fallback
        };
    }

    private static RenderPathKind ResolvePrimaryBuiltInPath(Scene3DCameraInfo[] cameras, RenderPathKind tierPath)
    {
        for (int i = 0; i < cameras.Length; i++)
        {
            if (cameras[i].IsActive && cameras[i].IsMain && cameras[i].RenderingPath != RenderPathKind.Unknown)
                return cameras[i].RenderingPath;
        }
        for (int i = 0; i < cameras.Length; i++)
        {
            if (cameras[i].IsActive && cameras[i].RenderingPath != RenderPathKind.Unknown)
                return cameras[i].RenderingPath;
        }
        return tierPath != RenderPathKind.Unknown ? tierPath : RenderPathKind.Forward;
    }

    private static string ResolveUrpOrLwrpGeneration(
        MonoBehaviour pipelineAsset,
        bool isLightweightPipeline,
        PlayerRenderPipelineSettings.StrippedLightweightPipelineData? strippedLwrpData,
        IDictionary? pipelineFields = null,
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData = null)
    {
        var ver = pipelineAsset.assetsFile?.version;
        int major = ver is { Length: > 0 } ? ver[0] : 0;
        int minor = ver is { Length: > 1 } ? ver[1] : 0;
        if (isLightweightPipeline)
        {
            int lwrpCode = ResolveUrpOrLwrpGenerationCode(pipelineAsset, true, pipelineFields, strippedLwrpData, strippedPipelineData);
            return lwrpCode.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        if (major >= 7000) return "18.0";
        if (major >= 6000)
        {
            if (minor >= 7) return "17.7";
            if (minor >= 5) return "17.5";
            if (minor >= 3) return "17.3";
            return "17";
        }
        if (major == 2023) return minor >= 2 ? "16" : "15";
        if (major == 2022) return minor >= 2 ? "14" : "13";
        if (major == 2021) return "12";
        if (major == 2020) return minor >= 2 ? "10" : "8";
        if (major == 2019) return minor >= 3 ? "7" : (minor <= 1 ? "5" : "6");
        int fallbackCode = ResolveUrpOrLwrpGenerationCode(pipelineAsset, false, pipelineFields, strippedLwrpData, strippedPipelineData);
        return fallbackCode > 0 ? fallbackCode.ToString(System.Globalization.CultureInfo.InvariantCulture) : "7";
    }

    private static int ResolveUrpOrLwrpGenerationCode(
        MonoBehaviour pipelineAsset,
        bool isLightweightPipeline,
        IDictionary? pipelineFields,
        PlayerRenderPipelineSettings.StrippedLightweightPipelineData? strippedLwrpData,
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData)
    {
        var ver = pipelineAsset.assetsFile?.version;
        int major = ver is { Length: > 0 } ? ver[0] : 0;
        int minor = ver is { Length: > 1 } ? ver[1] : 0;
        int assetVersion = 0;
        if (pipelineFields != null && pipelineFields.Contains("k_AssetVersion") && pipelineFields["k_AssetVersion"] is int kv)
            assetVersion = kv;
        else if (strippedLwrpData.HasValue)
            assetVersion = strippedLwrpData.Value.AssetVersion;
        else if (strippedPipelineData.HasValue)
            assetVersion = strippedPipelineData.Value.AssetVersion;

        if (isLightweightPipeline)
        {
            if (major == 2018 || (major > 0 && major < 2018)) return 4;
            if (major == 2019) return minor <= 1 ? 5 : 6;
            if (assetVersion > 0)
            {
                if (assetVersion <= 4) return 4;
                if (assetVersion == 5) return 5;
                return 6;
            }
            return 6;
        }

        if (major >= 7000) return 18;
        if (major >= 6000) return 17;
        if (major == 2023) return minor >= 2 ? 16 : 15;
        if (major == 2022) return minor >= 2 ? 14 : 13;
        if (major == 2021) return 12;
        if (major == 2020) return minor >= 2 ? 10 : 8;
        if (major == 2019) return minor >= 3 ? 7 : (minor <= 1 ? 5 : 6);
        if (major > 0 && major < 2019) return assetVersion >= 4 ? 7 : 4;
        if (assetVersion >= 16) return 18;
        if (assetVersion >= 12) return 17;
        if (assetVersion >= 10) return 14;
        if (assetVersion >= 7) return 12;
        if (assetVersion >= 6) return 10;
        if (assetVersion >= 4) return 7;
        return 0;
    }

    private static string[] CollectSignatureFiles(SerializedFile[] sceneFiles, params SerializedFile?[] extras)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        void Add(SerializedFile? sf)
        {
            if (sf == null) return;
            string key = !string.IsNullOrWhiteSpace(sf.originalPath)
                ? sf.originalPath
                : (!string.IsNullOrWhiteSpace(sf.fullName) ? sf.fullName : sf.fileName);
            if (!string.IsNullOrWhiteSpace(key) && seen.Add(key))
                list.Add(key);
        }
        foreach (var sf in sceneFiles) Add(sf);
        foreach (var sf in extras) Add(sf);
        return list.ToArray();
    }

    private static SettingProvenance CombineProvenance(SettingProvenance a, SettingProvenance b) =>
        (SettingProvenance)Math.Min((byte)a, (byte)b);

    private Scene3DColorVolume? ReadUrpDefaultVolumeProfile(
        SerializedFile? playerSettings,
        MonoBehaviour pipelineAsset,
        IDictionary? pipelineFields,
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData,
        out string? profileName)
    {
        profileName = null;
        Scene3DColorVolume? defaultProfile = null;

        // 1. Global URP 17 DefaultVolumeProfile from UniversalRenderPipelineGlobalSettings.
        if (playerSettings != null)
        {
            try
            {
                var globalRef = PlayerRenderPipelineSettings.ReadGlobalSettings(
                    playerSettings, typeTrees, PlayerRenderPipelineSettings.UniversalPipelineType);
                if (globalRef is { IsNull: false })
                {
                    var globals = Resolve(playerSettings, globalRef);
                    var globalScript = Script(globals);
                    if (globalScript is { m_Namespace: Universal, m_ClassName: "UniversalRenderPipelineGlobalSettings" })
                    {
                        var globalProfilePtr = new PPtr<MonoBehaviour>(0, 0, globals.assetsFile);
                        if (TryReadFields(globals, globalScript, out var globalFields) && globalFields != null)
                        {
                            if (HdrpFrameSettings.FindManagedReferenceData(globalFields, "URPDefaultVolumeProfileSettings") is { } refData
                                && refData.Contains("m_VolumeProfile"))
                            {
                                globalProfilePtr = Pointer<MonoBehaviour>(refData["m_VolumeProfile"], globals.assetsFile);
                            }
                            else if (globalFields.Contains("m_DefaultVolumeProfile"))
                            {
                                globalProfilePtr = Pointer<MonoBehaviour>(globalFields["m_DefaultVolumeProfile"], globals.assetsFile);
                            }
                            else if (globalFields.Contains("m_VolumeProfile"))
                            {
                                globalProfilePtr = Pointer<MonoBehaviour>(globalFields["m_VolumeProfile"], globals.assetsFile);
                            }
                        }
                        else if (PlayerRenderPipelineSettings.TryReadStrippedUrpGlobalSettingsDefaultProfile(globals, globalScript, out var strippedPtr))
                        {
                            globalProfilePtr = strippedPtr;
                        }

                        if (!globalProfilePtr.IsNull)
                        {
                            var globalProfileObj = Resolve(globals.assetsFile, globalProfilePtr);
                            profileName = string.IsNullOrWhiteSpace(globalProfileObj.m_Name) ? profileName : globalProfileObj.m_Name;
                            defaultProfile = ReadProfile(globalProfileObj, weight: 1f, blendDistance: 0f);
                        }
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"URP global DefaultVolumeProfile skipped: {ex.Message}");
            }
        }

        // 2. Per-quality-level URP 17 UniversalRenderPipelineAsset.m_VolumeProfile override.
        try
        {
            PPtr<MonoBehaviour>? assetProfilePtr = null;
            if (pipelineFields != null && pipelineFields.Contains("m_VolumeProfile"))
            {
                assetProfilePtr = Pointer<MonoBehaviour>(pipelineFields["m_VolumeProfile"], pipelineAsset.assetsFile);
            }
            else if (strippedPipelineData?.DefaultVolumeProfile is { IsNull: false } strippedAssetProfile)
            {
                assetProfilePtr = strippedAssetProfile;
            }

            if (assetProfilePtr is { IsNull: false })
            {
                var assetProfileObj = Resolve(pipelineAsset.assetsFile, assetProfilePtr);
                if (!string.IsNullOrWhiteSpace(assetProfileObj.m_Name))
                    profileName = assetProfileObj.m_Name;
                var assetProfile = ReadProfile(assetProfileObj, weight: 1f, blendDistance: 0f);
                if (assetProfile != null)
                {
                    defaultProfile = defaultProfile == null
                        ? assetProfile
                        : MergeUrpColorVolumes(defaultProfile, assetProfile);
                }
            }
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
        {
            Logger.Warning($"URP pipeline asset VolumeProfile override skipped: {ex.Message}");
        }

        return defaultProfile;
    }

    private static Scene3DColorVolume MergeUrpColorVolumes(Scene3DColorVolume baseVolume, Scene3DColorVolume overlay) =>
        new(
            Weight: 1f,
            BlendDistance: 0f,
            Colliders: null,
            PostExposure: overlay.PostExposure ?? baseVolume.PostExposure,
            Contrast: overlay.Contrast ?? baseVolume.Contrast,
            Saturation: overlay.Saturation ?? baseVolume.Saturation,
            Tonemapping: overlay.Tonemapping ?? baseVolume.Tonemapping)
        {
            ColorFilter = overlay.ColorFilter ?? baseVolume.ColorFilter,
            HueShift = overlay.HueShift ?? baseVolume.HueShift,
            Bloom = MergeBloom(baseVolume.Bloom, overlay.Bloom),
            Vignette = MergeVignette(baseVolume.Vignette, overlay.Vignette),
            WhiteBalance = MergeWhiteBalance(baseVolume.WhiteBalance, overlay.WhiteBalance),
            LiftGammaGain = MergeLiftGammaGain(baseVolume.LiftGammaGain, overlay.LiftGammaGain),
            ShadowsMidtonesHighlights = MergeSmh(baseVolume.ShadowsMidtonesHighlights, overlay.ShadowsMidtonesHighlights)
        };

    private static Scene3DUrpBloomOverride? MergeBloom(Scene3DUrpBloomOverride? a, Scene3DUrpBloomOverride? b) =>
        a == null ? b : b == null ? a : new(
            Enabled: b.Enabled ?? a.Enabled,
            Threshold: b.Threshold ?? a.Threshold,
            Intensity: b.Intensity ?? a.Intensity,
            Scatter: b.Scatter ?? a.Scatter,
            Clamp: b.Clamp ?? a.Clamp,
            TintLinear: b.TintLinear ?? a.TintLinear);

    private static Scene3DUrpVignetteOverride? MergeVignette(Scene3DUrpVignetteOverride? a, Scene3DUrpVignetteOverride? b) =>
        a == null ? b : b == null ? a : new(
            Enabled: b.Enabled ?? a.Enabled,
            ColorLinear: b.ColorLinear ?? a.ColorLinear,
            Center: b.Center ?? a.Center,
            Intensity: b.Intensity ?? a.Intensity,
            Smoothness: b.Smoothness ?? a.Smoothness,
            Rounded: b.Rounded ?? a.Rounded);

    private static Scene3DUrpWhiteBalanceOverride? MergeWhiteBalance(Scene3DUrpWhiteBalanceOverride? a, Scene3DUrpWhiteBalanceOverride? b) =>
        a == null ? b : b == null ? a : new(
            Temperature: b.Temperature ?? a.Temperature,
            Tint: b.Tint ?? a.Tint);

    private static Scene3DUrpLiftGammaGainOverride? MergeLiftGammaGain(Scene3DUrpLiftGammaGainOverride? a, Scene3DUrpLiftGammaGainOverride? b) =>
        a == null ? b : b == null ? a : new(
            Lift: b.Lift ?? a.Lift,
            Gamma: b.Gamma ?? a.Gamma,
            Gain: b.Gain ?? a.Gain);

    private static Scene3DUrpShadowsMidtonesHighlightsOverride? MergeSmh(
        Scene3DUrpShadowsMidtonesHighlightsOverride? a,
        Scene3DUrpShadowsMidtonesHighlightsOverride? b) =>
        a == null ? b : b == null ? a : new(
            Shadows: b.Shadows ?? a.Shadows,
            Midtones: b.Midtones ?? a.Midtones,
            Highlights: b.Highlights ?? a.Highlights,
            ShadowsStart: b.ShadowsStart ?? a.ShadowsStart,
            ShadowsEnd: b.ShadowsEnd ?? a.ShadowsEnd,
            HighlightsStart: b.HighlightsStart ?? a.HighlightsStart,
            HighlightsEnd: b.HighlightsEnd ?? a.HighlightsEnd);

    private Scene3DHdrpDecalProjectorInfo[] ReadUrpDecalProjectors(
        List<(MonoBehaviour Component, MonoScript Script)> decalComponents)
    {
        var result = new List<Scene3DHdrpDecalProjectorInfo>(decalComponents.Count);
        foreach (var (component, script) in decalComponents)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var file = component.assetsFile;
                if (!TryReadUrpDecalProjectorData(component, script, out var data))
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
                string ownerName = !string.IsNullOrWhiteSpace(owner.m_Name) ? owner.m_Name : "URP Decal Projector";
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
                    AffectsTransparency: false,
                    ScaleMode: data.ScaleMode,
                    Size: data.Size,
                    Offset: data.Offset,
                    SourceFileName: normalizedSourceFile));
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"URP DecalProjector '{component.assetsFile.fileName}#{component.m_PathID}' could not be read: {ex.Message}");
            }
        }

        return result.Count > 0 ? result.ToArray() : Array.Empty<Scene3DHdrpDecalProjectorInfo>();
    }

    private bool TryReadUrpDecalProjectorData(MonoBehaviour component, MonoScript script, out ParsedDecalProjectorData parsed)
    {
        parsed = default;
        if (TryReadFields(component, script, out var fields) && fields != null)
        {
            var matPtr = fields.Contains("m_Material")
                ? Pointer<Material>(fields["m_Material"], component.assetsFile)
                : new PPtr<Material>(0, 0, component.assetsFile);
            uint renderingLayerMask = ReadLayerMaskField(fields, "m_RenderingLayerMask")
                ?? ReadLayerMaskField(fields, "m_DecalLayerMask")
                ?? 1u;
            int scaleMode = fields.Contains("m_ScaleMode") && fields["m_ScaleMode"] is int sm ? sm : 0;
            parsed = new ParsedDecalProjectorData(
                Material: matPtr,
                DrawDistance: ReadOptionalFloat(fields, "m_DrawDistance", 1000f),
                FadeScale: ReadOptionalFloat(fields, "m_FadeScale", 0.9f),
                StartAngleFade: ReadOptionalFloat(fields, "m_StartAngleFade", 180f),
                EndAngleFade: ReadOptionalFloat(fields, "m_EndAngleFade", 180f),
                UVScale: ReadVec2(fields, "m_UVScale", Vec2.One),
                UVBias: ReadVec2(fields, "m_UVBias", Vec2.Zero),
                AffectsTransparency: false,
                DecalLayerMask: renderingLayerMask,
                ScaleMode: scaleMode,
                Offset: ReadVec3(fields, "m_Offset", Vec3.Zero),
                Size: ReadVec3(fields, "m_Size", Vec3.One),
                FadeFactor: ReadOptionalFloat(fields, "m_FadeFactor", 1f));
            return true;
        }

        if (script is not { m_Namespace: Universal, m_ClassName: "DecalProjector" })
            return false;

        // Stripped IL2CPP URP DecalProjector: 76B (URP 12, no m_RenderingLayerMask) / 80B (URP 14) / 88B (URP 17),
        // plus structurally validated prefix/suffix fallback for minor-patch and newer builds (17.5/17.7/18+).
        var decoded = ReadBinaryBody(component, static (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            if (bodySize < 76)
                return (ParsedDecalProjectorData?)null;

            if (bodySize is 76 or 80 or 88)
            {
                if (TryReadUrpDecalAt(reader, bodyStart, end, hasRenderingLayerMask: bodySize != 76, hasTrailingVersionAndMask: bodySize == 88, out var exact))
                    return exact;
            }

            // Probe URP 14/17/18+ layout (with renderingLayerMask and optional trailing m_Version + legacyMask), then URP 12, then leading m_Version.
            if (bodySize >= 88 && TryReadUrpDecalAt(reader, bodyStart, end, hasRenderingLayerMask: true, hasTrailingVersionAndMask: true, out var ext17))
                return ext17;
            if (bodySize >= 80 && TryReadUrpDecalAt(reader, bodyStart, end, hasRenderingLayerMask: true, hasTrailingVersionAndMask: false, out var ext14))
                return ext14;
            if (TryReadUrpDecalAt(reader, bodyStart, end, hasRenderingLayerMask: false, hasTrailingVersionAndMask: false, out var ext12))
                return ext12;
            if (bodySize >= 84 && TryReadUrpDecalAt(reader, bodyStart + 4, end, hasRenderingLayerMask: true, hasTrailingVersionAndMask: false, out var verPrefixed))
                return verPrefixed;
            return null;
        });
        if (!decoded.HasValue)
            return false;
        parsed = decoded.Value;
        return true;

        static bool TryReadUrpDecalAt(
            ObjectReader reader,
            long start,
            long end,
            bool hasRenderingLayerMask,
            bool hasTrailingVersionAndMask,
            out ParsedDecalProjectorData result)
        {
            result = default;
            int required = 76 + (hasRenderingLayerMask ? 4 : 0) + (hasTrailingVersionAndMask ? 8 : 0);
            if (start < 0 || end - start < required)
                return false;
            reader.Position = start;
            var matPtr = new PPtr<Material>(reader);
            int maxFileId = reader.assetsFile?.m_Externals?.Count ?? 0;
            if (matPtr.m_FileID < 0 || matPtr.m_FileID > maxFileId || (matPtr.m_FileID != 0 && matPtr.m_PathID == 0))
                return false;
            float drawDistance = reader.ReadSingle();
            float fadeScale = reader.ReadSingle();
            float startAngleFade = reader.ReadSingle();
            float endAngleFade = reader.ReadSingle();
            var uvScale = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            var uvBias = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            uint layerMask = hasRenderingLayerMask ? reader.ReadUInt32() : 1u;
            int scaleMode = reader.ReadInt32();
            var offset = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var size = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            float fadeFactor = reader.ReadSingle();
            if (scaleMode is < 0 or > 1)
                return false;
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
            if (hasTrailingVersionAndMask)
            {
                _ = reader.ReadInt32(); // m_Version
                uint legacyMask = reader.ReadUInt32();
                if (layerMask == 0u && legacyMask != 0u)
                    layerMask = legacyMask;
            }
            result = new ParsedDecalProjectorData(
                matPtr, drawDistance, fadeScale, startAngleFade, endAngleFade,
                uvScale, uvBias, false, layerMask, scaleMode, offset, size, fadeFactor);
            return true;
        }

        static uint? ReadLayerMaskField(IDictionary fields, string name)
        {
            if (!fields.Contains(name)) return null;
            return fields[name] switch
            {
                uint u => u,
                int i => unchecked((uint)i),
                IDictionary d when d.Contains("m_Bits") && d["m_Bits"] is uint b => b,
                IDictionary d when d.Contains("m_Bits") && d["m_Bits"] is int bi => unchecked((uint)bi),
                _ => null
            };
        }
    }

    private static Vec4? ReadOptionalVec4Override(IDictionary fields, string name)
    {
        if (!fields.Contains(name) || fields[name] is not IDictionary param) return null;
        string overrideKey = param.Contains("m_OverrideState") ? "m_OverrideState" : "overrideState";
        if (!ReadOptionalFlag(param, overrideKey, false)) return null;
        object? rawVal = param.Contains("m_Value") ? param["m_Value"]
            : param.Contains("value") ? param["value"]
            : null;
        if (rawVal is not IDictionary v) return null;
        return new Vec4(
            ReadOptionalFloat(v, "x", 0f),
            ReadOptionalFloat(v, "y", 0f),
            ReadOptionalFloat(v, "z", 0f),
            ReadOptionalFloat(v, "w", 0f));
    }

    private static Vec4? ReadBinaryVec4Param(ObjectReader reader, long end)
    {
        RequireBytes(reader, end, 20);
        bool ov = ReadAlignedBool(reader, end);
        float x = reader.ReadSingle();
        float y = reader.ReadSingle();
        float z = reader.ReadSingle();
        float w = reader.ReadSingle();
        return ov ? new Vec4(x, y, z, w) : null;
    }

    private SerializedFile? FindPlayerSettings(SerializedFile scene)
    {
        const string managers = "globalgamemanagers";
        string? dataDir = PlayerBehaviourFields.FindDataDirectory(scene);
        string? path = dataDir != null
            ? Path.Combine(dataDir, File.Exists(Path.Combine(dataDir, managers)) ? managers : "data.unity3d")
            : (resolveDiskPath?.Invoke(managers) is { } resolved
                && (string.IsNullOrWhiteSpace(scene.originalPath) || UnityPlayerScope.IsSamePlayer(scene.originalPath, resolved))
                ? resolved
                : null);
        if (path != null && scene.assetsManager.TryFindSerializedFile(managers, path, out var loaded)) return loaded;
        if (dataDir != null && scene.assetsManager.TryFindSerializedFile(managers, Path.Combine(dataDir, managers), out var loadedInDir)) return loadedInDir;
        SerializedFile? scopedMatch = null;
        lock (scene.assetsManager.loadLock)
        {
            var files = scene.assetsManager.assetsFileList;
            for (int i = 0; i < files.Count; i++)
            {
                var file = files[i];
                if (file == null || !string.Equals(file.fileName, managers, StringComparison.OrdinalIgnoreCase)) continue;
                if (!string.IsNullOrWhiteSpace(scene.originalPath) && !string.IsNullOrWhiteSpace(file.originalPath)
                    && !UnityPlayerScope.IsSamePlayer(scene.originalPath, file.originalPath))
                {
                    continue;
                }
                if (scopedMatch != null)
                {
                    scopedMatch = null;
                    break;
                }
                scopedMatch = file;
            }
        }
        if (scopedMatch != null) return scopedMatch;
        return path == null ? null : Open(scene, managers, path);
    }

    private bool ReadHdrGrading(MonoBehaviour asset, PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedData, bool stripped, bool requireFields = true)
    {
        if (strippedData.HasValue)
            return strippedData.Value.SupportsHdr && strippedData.Value.ColorGradingMode == 1;
        if (stripped)
            return false;
        var fields = Fields(asset, Script(asset));
        if (!fields.Contains("m_ColorGradingMode") || fields["m_ColorGradingMode"] is not int mode || mode is not (0 or 1))
        {
            if (requireFields)
                throw Missing(asset, "m_ColorGradingMode");
            return false;
        }
        if (!fields.Contains("m_SupportsHDR"))
        {
            if (requireFields)
                throw Missing(asset, "m_SupportsHDR");
            return false;
        }
        return Flag(fields, "m_SupportsHDR") && mode == 1;
    }

    private bool HasNoTypeTreeSchema(MonoBehaviour behaviour) =>
        typeTrees.GetExactTypeTree(behaviour.serializedType)?.m_Nodes is not { Count: > 0 };

    private bool IsStrippedBehaviourWithoutSchema(MonoBehaviour behaviour) =>
        HasNoTypeTreeSchema(behaviour)
        && !behaviourFields.OpenManagedDirectory(behaviour.assetsFile);

    private static bool IsLegacyCoreRp7To9VolumeComponent(MonoBehaviour comp) =>
        comp.assetsFile?.version is { Length: >= 1 } v && v[0] > 0 && v[0] < 2020;

    private static bool TryReadSafeAlignedBool(ObjectReader reader, long end, out bool value)
    {
        value = false;
        if (end - reader.Position < 4)
            return false;
        byte b = reader.ReadByte();
        reader.AlignStream();
        if (b > 1)
            return false;
        value = b != 0;
        return true;
    }

    private static bool TryReadSafeAlignedBoolAt(ObjectReader reader, long offset, long end, out bool value)
    {
        value = false;
        if (offset < 0 || end - offset < 4)
            return false;
        reader.Position = offset;
        return TryReadSafeAlignedBool(reader, end, out value);
    }

    private static bool TryReadSafeFloatParam(ObjectReader reader, long end, out float? value)
    {
        value = null;
        if (end - reader.Position < 8 || !TryReadSafeAlignedBool(reader, end, out bool ov))
            return false;
        float f = reader.ReadSingle();
        if (!float.IsFinite(f))
            return false;
        value = ov ? f : null;
        return true;
    }

    private static bool TryReadSafeMinFloatParam8(ObjectReader reader, long end, out float? value, out float minValue)
    {
        value = null;
        minValue = 0f;
        if (end - reader.Position < 12 || !TryReadSafeAlignedBool(reader, end, out bool ov))
            return false;
        float f = reader.ReadSingle();
        float min = reader.ReadSingle();
        if (!float.IsFinite(f) || !float.IsFinite(min))
            return false;
        minValue = min;
        value = ov ? f : null;
        return true;
    }

    private static bool TryReadSafeClampedFloatParam8(
        ObjectReader reader,
        long end,
        out float? value,
        out float minValue,
        out float maxValue)
    {
        value = null;
        minValue = 0f;
        maxValue = 0f;
        if (end - reader.Position < 16 || !TryReadSafeAlignedBool(reader, end, out bool ov))
            return false;
        float f = reader.ReadSingle();
        float min = reader.ReadSingle();
        float max = reader.ReadSingle();
        if (!float.IsFinite(f) || !float.IsFinite(min) || !float.IsFinite(max) || min > max)
            return false;
        minValue = min;
        maxValue = max;
        value = ov ? f : null;
        return true;
    }

    private static bool TryReadSafeBoolParam(ObjectReader reader, long end, out bool? value)
    {
        value = null;
        if (end - reader.Position < 8
            || !TryReadSafeAlignedBool(reader, end, out bool ov)
            || !TryReadSafeAlignedBool(reader, end, out bool b))
        {
            return false;
        }
        value = ov ? b : null;
        return true;
    }

    private static bool TryReadSafeVec2Param(ObjectReader reader, long end, out Vec2? value)
    {
        value = null;
        if (end - reader.Position < 12 || !TryReadSafeAlignedBool(reader, end, out bool ov))
            return false;
        float x = reader.ReadSingle();
        float y = reader.ReadSingle();
        if (!float.IsFinite(x) || !float.IsFinite(y))
            return false;
        value = ov ? new Vec2(x, y) : null;
        return true;
    }

    private static bool TryReadSafeVec4Param(ObjectReader reader, long end, out Vec4? value)
    {
        value = null;
        if (end - reader.Position < 20 || !TryReadSafeAlignedBool(reader, end, out bool ov))
            return false;
        float x = reader.ReadSingle();
        float y = reader.ReadSingle();
        float z = reader.ReadSingle();
        float w = reader.ReadSingle();
        if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z) || !float.IsFinite(w))
            return false;
        value = ov ? new Vec4(x, y, z, w) : null;
        return true;
    }

    private static bool TryReadSafeColorRgbParam(ObjectReader reader, long end, out Vec3? value)
    {
        value = null;
        if (end - reader.Position < 20 || !TryReadSafeAlignedBool(reader, end, out bool ov))
            return false;
        float r = reader.ReadSingle();
        float g = reader.ReadSingle();
        float b = reader.ReadSingle();
        float a = reader.ReadSingle();
        if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b) || !float.IsFinite(a))
            return false;
        value = ov ? new Vec3(r, g, b) : null;
        return true;
    }

    private static bool TryReadSafeColorRgbParam8(ObjectReader reader, long end, out Vec3? value)
    {
        value = null;
        if (end - reader.Position < 32 || !TryReadSafeAlignedBool(reader, end, out bool ov))
            return false;
        float r = reader.ReadSingle();
        float g = reader.ReadSingle();
        float b = reader.ReadSingle();
        float a = reader.ReadSingle();
        if (!float.IsFinite(r) || !float.IsFinite(g) || !float.IsFinite(b) || !float.IsFinite(a))
            return false;
        if (!TryReadSafeAlignedBool(reader, end, out _)
            || !TryReadSafeAlignedBool(reader, end, out _)
            || !TryReadSafeAlignedBool(reader, end, out _))
        {
            return false;
        }
        value = ov ? new Vec3(r, g, b) : null;
        return true;
    }

    private static bool TryPeekNonEmptyDisplayName(ObjectReader reader, long offset, long end, out long afterOffset)
    {
        afterOffset = offset;
        if (offset < 0 || end - offset < 8)
            return false;
        reader.Position = offset;
        int len = reader.ReadInt32();
        if (len <= 0)
            return false;
        long padded = ((long)len + 3L) & ~3L;
        if (padded > end - reader.Position)
            return false;
        byte[] bytes = reader.ReadBytes(len);
        for (int i = 0; i < bytes.Length; i++)
        {
            byte ch = bytes[i];
            if (ch < 0x20 || ch == 0x7F)
                return false;
        }
        afterOffset = offset + 4 + padded;
        return true;
    }

    private static bool TrySkipOptionalDisplayName(ObjectReader reader, long offset, long end, out long afterOffset)
    {
        afterOffset = offset;
        if (offset < 0 || end - offset < 4)
            return false;
        reader.Position = offset;
        int len = reader.ReadInt32();
        if (len < 0)
            return false;
        long padded = ((long)len + 3L) & ~3L;
        if (padded > end - reader.Position)
            return false;
        if (len > 0)
        {
            byte[] bytes = reader.ReadBytes(len);
            for (int i = 0; i < bytes.Length; i++)
            {
                byte ch = bytes[i];
                if (ch < 0x20 || ch == 0x7F)
                    return false;
            }
        }
        afterOffset = offset + 4 + padded;
        return true;
    }

    private Scene3DVolumeCollider[] ReadLocalColliders(GameObject owner)
    {
        var world = World(TransformOf(owner));
        var colliders = new List<Scene3DVolumeCollider>();
        foreach (var ptr in owner.m_Components)
        {
            if (ptr.m_FileID != 0 || !owner.assetsFile.ObjectInfoDic.TryGetValue(ptr.m_PathID, out var info))
                continue;
            var type = (ClassIDType)info.classID;
            if (type is not (ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider or ClassIDType.MeshCollider))
                continue;
            if (type == ClassIDType.MeshCollider)
            {
                // Skip unsupported MeshCollider per-volume instead of throwing and wiping Volumes = null for the whole scene.
                Logger.Warning($"Skipping unsupported MeshCollider on local volume '{owner.m_Name}'.");
                continue;
            }
            if (!TryReadLocalColliderFieldsVersionSafe(ReaderFor(owner.assetsFile, info), typeTrees, out var fields) || fields == null)
            {
                Logger.Warning($"Skipping unrecognized {type} layout on local volume '{owner.m_Name}'.");
                continue;
            }
            if (!Flag(fields, "m_Enabled"))
                continue;
            try
            {
                colliders.Add(ReadColliderShape(world, type, fields));
            }
            catch (InvalidDataException ex)
            {
                Logger.Warning($"Skipping invalid {type} on local volume '{owner.m_Name}': {ex.Message}");
            }
        }
        return colliders.ToArray();
    }

    internal static bool TryReadLocalColliderFieldsVersionSafe(ObjectReader reader, TypeTreeStore typeTrees, out IDictionary? fields)
    {
        fields = null;
        try
        {
            fields = ReadLocalColliderFields(reader, typeTrees);
            return true;
        }
        catch (InvalidDataException)
        {
            // Fall through to Unity 2019-6000 version/size-based stripped collider decoding.
        }

        if (reader.type is not (ClassIDType.BoxCollider or ClassIDType.SphereCollider or ClassIDType.CapsuleCollider))
            return false;

        // Unity 2022.2-6000.x adds m_IncludeLayers(4), m_ExcludeLayers(4), m_LayerOverridePriority(4) (+12B -> 44B prefix).
        // Unity 2019-2022.1 has 32B prefix: GameObject(12), Material(12), m_IsTrigger(4B aligned), m_Enabled(4B aligned).
        int payloadSize = reader.type switch
        {
            ClassIDType.BoxCollider => 24,     // m_Size(12) + m_Center(12)
            ClassIDType.SphereCollider => 16,  // m_Radius(4) + m_Center(12)
            ClassIDType.CapsuleCollider => 24, // m_Radius(4) + m_Height(4) + m_Direction(4) + m_Center(12)
            _ => -1
        };
        if (payloadSize < 0)
            return false;

        int prefixBytes;
        if (reader.byteSize == 44 + payloadSize)
        {
            prefixBytes = 44;
        }
        else if (reader.byteSize == 32 + payloadSize)
        {
            prefixBytes = 32;
        }
        else
        {
            return false;
        }

        long enabledOffset = prefixBytes - 4;
        reader.Position = reader.byteStart + enabledOffset;
        byte enabled = reader.ReadByte();
        if (enabled > 1)
            return false;
        reader.Position = reader.byteStart + prefixBytes;

        var decoded = new Dictionary<string, object> { ["m_Enabled"] = enabled };
        if (reader.type == ClassIDType.BoxCollider)
        {
            if (!TryReadFiniteVector(reader, out var size)) return false;
            decoded["m_Size"] = size;
        }
        else
        {
            float radius = reader.ReadSingle();
            if (!float.IsFinite(radius) || radius < 0f) return false;
            decoded["m_Radius"] = radius;
            if (reader.type == ClassIDType.CapsuleCollider)
            {
                float height = reader.ReadSingle();
                int direction = reader.ReadInt32();
                if (!float.IsFinite(height) || height < 0f || direction is < 0 or > 2) return false;
                decoded["m_Height"] = height;
                decoded["m_Direction"] = direction;
            }
        }

        if (!TryReadFiniteVector(reader, out var center))
            return false;
        decoded["m_Center"] = center;
        fields = decoded;
        return true;

        static bool TryReadFiniteVector(ObjectReader r, out Dictionary<string, float> vec)
        {
            float x = r.ReadSingle();
            float y = r.ReadSingle();
            float z = r.ReadSingle();
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(z))
            {
                vec = null!;
                return false;
            }
            vec = new Dictionary<string, float> { ["x"] = x, ["y"] = y, ["z"] = z };
            return true;
        }
    }

    internal static IDictionary ReadLocalColliderFields(ObjectReader reader, TypeTreeStore typeTrees)
    {
        if (typeTrees.GetExactTypeTree(reader.serializedType, reader.version, reader.buildType) is { } tree)
        {
            var decoded = TypeTreeHelper.ReadType(tree, reader);
            if (reader.Position != reader.byteStart + reader.byteSize)
                throw new InvalidDataException($"The {reader.type} schema does not match '{reader.assetsFile.fileName}' #{reader.m_PathID}.");
            return decoded;
        }

        // Unity's native type hash identifies the release layout, including field order and alignment.
        string hash = Convert.ToHexString(reader.serializedType?.m_OldTypeHash ?? []);
        int size = (reader.type, hash) switch
        {
            (ClassIDType.BoxCollider, "0730F39EF0F79864D19173DEABE1150B") => 68,
            (ClassIDType.SphereCollider, "EA534A93F577AF78AFB6EAFC382CFB9E") => 60,
            (ClassIDType.CapsuleCollider, "2227297FEEB8CECDCAA6DB3AFC201430") => 68,
            (ClassIDType.MeshCollider, "8934B3D2ABD40A5397F3EDF8C2BFC16B") => 64,
            _ => throw new InvalidDataException($"A matching {reader.type} type tree is required for layout '{hash}' in '{reader.assetsFile.fileName}' #{reader.m_PathID}.")
        };
        if (reader.byteSize != size)
            throw new InvalidDataException($"Invalid {reader.type} in '{reader.assetsFile.fileName}' #{reader.m_PathID}: expected {size} bytes, found {reader.byteSize}.");

        // Two PPtrs, two layer masks and their priority, then the trigger and contact flags.
        reader.Position = reader.byteStart + 2 * (sizeof(int) + sizeof(long)) + 3 * sizeof(int) + 2;
        reader.AlignStream();
        var fields = new Dictionary<string, object> { ["m_Enabled"] = reader.ReadByte() };
        reader.AlignStream();
        if (reader.type == ClassIDType.MeshCollider)
            return fields;
        if (reader.type == ClassIDType.BoxCollider)
            fields["m_Size"] = ReadVector();
        else
        {
            fields["m_Radius"] = reader.ReadSingle();
            if (reader.type == ClassIDType.CapsuleCollider)
            {
                fields["m_Height"] = reader.ReadSingle();
                fields["m_Direction"] = reader.ReadInt32();
            }
        }
        fields["m_Center"] = ReadVector();
        return fields;

        Dictionary<string, float> ReadVector() => new()
        {
            ["x"] = reader.ReadSingle(), ["y"] = reader.ReadSingle(), ["z"] = reader.ReadSingle()
        };
    }

    private static Scene3DVolumeCollider ReadColliderShape(Matrix world, ClassIDType type, IDictionary fields)
    {
        if (!Matrix.Decompose(world, out var scale, out var rotation, out _))
            throw new InvalidDataException("The local volume collider has an unsupported transform.");
        scale = Vec3.Abs(scale);
        var center = Vec3.Transform(Vector("m_Center"), world);
        if (type == ClassIDType.BoxCollider)
            return new(center, rotation, Vec3.Abs(Vector("m_Size")) * scale * 0.5f, 0f);
        float radius = EffectPreviewAssets.Float(fields, "m_Radius");
        if (type == ClassIDType.SphereCollider)
            return new(center, rotation, Vec3.Zero, radius * Math.Max(scale.X, Math.Max(scale.Y, scale.Z)));
        if (fields["m_Direction"] is not int axis || axis is < 0 or > 2)
            throw new InvalidDataException("Invalid direction on the local volume's capsule collider.");
        radius *= Math.Max(scale[(axis + 1) % 3], scale[(axis + 2) % 3]);
        float height = EffectPreviewAssets.Float(fields, "m_Height");
        var extents = Vec3.Zero;
        extents[axis] = Math.Max(0f, height * scale[axis] * 0.5f - radius);
        return new(center, rotation, extents, radius);

        Vec3 Vector(string name)
        {
            var vector = EffectPreviewAssets.Fields(fields, name);
            return new(EffectPreviewAssets.Float(vector, "x"), EffectPreviewAssets.Float(vector, "y"), EffectPreviewAssets.Float(vector, "z"));
        }
    }

    private bool IsActive(GameObject owner) => owner.m_IsActive &&
        Scene3DSceneBuilder.ResolveEffectiveActive(owner, TransformOf(owner), active);

    private static Transform TransformOf(GameObject owner) => Scene3DSceneBuilder.ResolveTransform(owner)
        ?? throw Missing(owner, "Transform");

    private Matrix World(Transform transform) => Scene3DSceneBuilder.ResolveWorldMatrix(transform, matrices, visiting);

    private static bool Flag(IDictionary fields, string name) => fields[name] switch {
        bool flag => flag, byte b when b <= 1 => b != 0,
        _ => throw new InvalidDataException($"Invalid boolean field '{name}'.")
    };

    private MonoScript Script(MonoBehaviour behaviour)
    {
        var ptr = behaviour.m_Script;
        var file = Target(behaviour.assetsFile, ptr);
        var key = (file, ptr.m_PathID);
        if (!scripts.TryGetValue(key, out var script))
            scripts.Add(key, script = ObjectAt<MonoScript>(file, ptr.m_PathID));
        return script;
    }

    private IDictionary Fields(MonoBehaviour behaviour, MonoScript script) => behaviourFields.Read(behaviour, script);

    internal static PPtr<T> Pointer<T>(object? value, SerializedFile owner) where T : AssetStudio.Object =>
        value is IDictionary ptr && ptr["m_FileID"] is int file && ptr["m_PathID"] is long id
            ? new(file, id, owner) : throw new InvalidDataException($"Invalid {typeof(T).Name} reference in '{owner.fileName}'.");

    private T Resolve<T>(SerializedFile owner, PPtr<T> ptr) where T : AssetStudio.Object =>
        ObjectAt<T>(Target(owner, ptr), ptr.m_PathID);

    private SerializedFile Target<T>(SerializedFile owner, PPtr<T> ptr) where T : AssetStudio.Object
    {
        if (ptr.TryGetAssetsFile(out var target))
            return target;
        if (ptr.m_FileID <= 0 || ptr.m_FileID > owner.m_Externals.Count)
            throw MissingReference(owner, ptr.m_FileID, ptr.m_PathID);
        var external = owner.m_Externals[ptr.m_FileID - 1];
        return Open(owner, external.fileName, owner.GetStandaloneExternalPath(external));
    }

    private SerializedFile Open(SerializedFile owner, string name, string? path)
    {
        if (owner.assetsManager.TryFindSerializedFile(name, path, out var loaded))
            return loaded;
        if (TryFindPreopenedSerializedFile(name, path, out var preopened))
            return preopened;
        path ??= resolveDiskPath?.Invoke(name);
        if (string.IsNullOrEmpty(path))
            throw new InvalidDataException($"Cannot locate '{name}' referenced by '{owner.fileName}'.");
        if (TryFindPreopenedSerializedFile(name, path, out preopened))
            return preopened;
        string normalizedPath = NormalizeDiskPath(path);
        if (preopenedScopes.TryGetValue(normalizedPath, out var preopenedScope))
            return FindSerializedFileInScope(preopenedScope, name, path);
        if (!scopes.TryGetValue(normalizedPath, out var scope))
        {
            scope = Scene3DEphemeralBundleReader.Open(
                path,
                owner.assetsManager.ProjectRoot,
                owner.assetsManager.SpecifyUnityVersion,
                typeTrees,
                serializedFilesOnly: true,
                lazyBlockDecompression: true,
                lazyFallbackWhenPartialSkipped: true)
                ?? throw new InvalidDataException($"Cannot open the render pipeline dependency '{name}'.");
            scopes.Add(normalizedPath, scope);
        }
        return FindSerializedFileInScope(scope, name, path);
    }

    private bool TryFindPreopenedSerializedFile(string name, string? path, out SerializedFile result)
    {
        string? leaf = string.IsNullOrEmpty(name) ? null : Path.GetFileName(name);
        if (!string.IsNullOrEmpty(path))
        {
            for (int i = 0; i < preopenedFiles.Count; i++)
            {
                var candidate = preopenedFiles[i];
                if ((string.IsNullOrEmpty(leaf) || string.Equals(candidate.fileName, leaf, StringComparison.OrdinalIgnoreCase))
                    && (IsSameDiskPath(candidate.originalPath, path) || IsSameDiskPath(candidate.fullName, path)))
                {
                    result = candidate;
                    return true;
                }
            }
        }
        else if (!string.IsNullOrEmpty(name))
        {
            for (int i = 0; i < preopenedFiles.Count; i++)
            {
                var candidate = preopenedFiles[i];
                if (string.Equals(candidate.fileName, name, StringComparison.OrdinalIgnoreCase)
                    || (!string.IsNullOrEmpty(leaf) && string.Equals(candidate.fileName, leaf, StringComparison.OrdinalIgnoreCase)))
                {
                    result = candidate;
                    return true;
                }
            }
        }

        for (int i = 0; i < preopenedManagers.Count; i++)
        {
            if (preopenedManagers[i].TryFindSerializedFile(name, path, out var found))
            {
                result = found;
                return true;
            }
        }

        result = null!;
        return false;
    }

    private static SerializedFile FindSerializedFileInScope(Scene3DEphemeralBundleScope scope, string name, string path) =>
        scope.SerializedFiles.SingleOrDefault(f => string.Equals(f.fileName, name, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidDataException($"Missing serialized file '{name}' in '{path}'.");

    private static Dictionary<string, Scene3DEphemeralBundleScope> BuildPreopenedScopes(Scene3DEphemeralBundleScope? alreadyOpenScope)
    {
        var map = new Dictionary<string, Scene3DEphemeralBundleScope>(StringComparer.OrdinalIgnoreCase);
        if (alreadyOpenScope != null && !string.IsNullOrWhiteSpace(alreadyOpenScope.DiskPath))
        {
            map[NormalizeDiskPath(alreadyOpenScope.DiskPath)] = alreadyOpenScope;
        }
        return map;
    }

    private static List<SerializedFile> BuildPreopenedFiles(
        Scene3DEphemeralBundleScope? alreadyOpenScope,
        IEnumerable<SerializedFile?>? alreadyOpenFiles)
    {
        var files = new List<SerializedFile>();
        var seen = new HashSet<SerializedFile>(ReferenceEqualityComparer.Instance);
        if (alreadyOpenScope != null)
        {
            for (int i = 0; i < alreadyOpenScope.SerializedFiles.Count; i++)
            {
                var sf = alreadyOpenScope.SerializedFiles[i];
                if (sf != null && seen.Add(sf))
                    files.Add(sf);
            }
        }
        if (alreadyOpenFiles != null)
        {
            foreach (var sf in alreadyOpenFiles)
            {
                if (sf != null && seen.Add(sf))
                    files.Add(sf);
            }
        }
        return files;
    }

    private static List<AssetsManager> BuildPreopenedManagers(
        Scene3DEphemeralBundleScope? alreadyOpenScope,
        IEnumerable<SerializedFile?>? alreadyOpenFiles)
    {
        var managers = new List<AssetsManager>();
        var seen = new HashSet<AssetsManager>(ReferenceEqualityComparer.Instance);
        void AddFrom(SerializedFile? sf)
        {
            if (sf?.assetsManager != null && seen.Add(sf.assetsManager))
                managers.Add(sf.assetsManager);
        }
        if (alreadyOpenScope != null)
        {
            for (int i = 0; i < alreadyOpenScope.SerializedFiles.Count; i++)
                AddFrom(alreadyOpenScope.SerializedFiles[i]);
        }
        if (alreadyOpenFiles != null)
        {
            foreach (var sf in alreadyOpenFiles)
                AddFrom(sf);
        }
        return managers;
    }

    private static string NormalizeDiskPath(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path;
        }
    }

    private static bool IsSameDiskPath(string? a, string? b)
    {
        if (string.IsNullOrWhiteSpace(a) || string.IsNullOrWhiteSpace(b))
            return false;
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        if (string.Equals(a, b, comparison))
            return true;
        return string.Equals(NormalizeDiskPath(a), NormalizeDiskPath(b), comparison);
    }

    private T ObjectAt<T>(SerializedFile file, long id) where T : AssetStudio.Object
    {
        if (file.TryGetObject(id, out var obj) && obj is T loaded)
            return loaded;
        if (!file.ObjectInfoDic.TryGetValue(id, out var info))
            throw MissingReference(file, 0, id);
        return AssetsManager.CreateObjectFromReader(ReaderFor(file, info)) as T
            ?? throw new InvalidDataException($"Expected {typeof(T).Name} at '{file.fileName}' #{id}.");
    }

    private ObjectReader ReaderFor(SerializedFile file, ObjectInfo info)
    {
        if (!readers.TryGetValue(file, out var reader))
            readers.Add(file, reader = file.reader.Clone());
        return new ObjectReader(reader, file, info);
    }

    private static InvalidDataException Missing(AssetStudio.Object obj, string field) =>
        new($"Cannot read '{field}' from '{obj.assetsFile.fileName}' #{obj.m_PathID}.");

    private static InvalidDataException MissingReference(SerializedFile file, int fileId, long id) =>
        new($"Unresolved render pipeline reference {fileId}:{id} in '{file.fileName}'.");

    public void Dispose()
    {
        foreach (var reader in readers.Values)
            reader.Dispose();
        foreach (var scope in scopes.Values)
            scope.Dispose();
        behaviourFields.Dispose();
    }
}
