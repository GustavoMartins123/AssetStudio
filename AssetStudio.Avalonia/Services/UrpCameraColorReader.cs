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

internal sealed record SceneCameraData(Scene3DCameraInfo[] Cameras, Scene3DCameraVolumeStack? Volumes,
    Scene3DNearestGroupSelector[] Selectors, Dictionary<string, Vec4> ShaderVectors, string? ShaderError = null,
    string DefaultRenderer = "", string? ActiveRenderPipeline = null, Scene3DHdrpFrameSettings? HdrpSettings = null,
    Scene3DHeightFog? HeightFog = null, Scene3DHdrpVolumeStack? HdrpVolumes = null,
    Scene3DHdrpDecalProjectorInfo[]? HdrpDecalProjectors = null,
    Scene3DUrpRendererSettings? UrpSettings = null,
    Scene3DHdrpDecalProjectorInfo[]? UrpDecalProjectors = null);

/// <summary>Reads native viewpoints and dispatches the active player pipeline while its assets are open.</summary>
internal sealed partial class SceneCameraReader(Func<string, string?>? resolveDiskPath, TypeTreeStore typeTrees, CancellationToken token,
    Func<SerializedFile?, int, long, Scene3DAssetRef>? resolveAssetRef = null,
    Func<SerializedFile?, int, long, ResolvedHdrpMaterialMetadata>? resolveMaterialMeta = null,
    Scene3DEphemeralBundleScope? alreadyOpenScope = null,
    IEnumerable<SerializedFile?>? alreadyOpenFiles = null) : IDisposable
{
    private const string Universal = "UnityEngine.Rendering.Universal";
    private const string Rendering = "UnityEngine.Rendering";
    private const ushort MainCameraTag = 5;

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
        IEnumerable<SerializedFile?>? alreadyOpenFiles = null)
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
            return reader.ReadSceneRendering(files, sources, cameras, sceneLights, reflectionProbes);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or AssemblyResolutionException)
        {
            // The native viewpoints remain usable in inspection mode. Authored rendering requires all its settings.
            return new(cameras, null, [], [], ex.Message);
        }
    }

    private SceneCameraData ReadSceneRendering(SerializedFile[] files, List<CameraSource> sources,
        Scene3DCameraInfo[] cameras, List<Scene3DLightInfo> sceneLights, List<Scene3DReflectionProbeInfo>? reflectionProbes)
    {
        // The player's active quality level selects the render pipeline even for an additive scene
        // without a camera. A camera component alone can also be left over from a different pipeline.
        var settings = FindPlayerSettings(files[0]);
        MonoBehaviour? pipelineAsset = null;
        MonoScript? pipelineScript = null;
        IDictionary? pipelineFields = null;
        PPtr<MonoBehaviour>[] renderers = [];
        int defaultIndex = 0;
        bool strippedUniversalPipeline = false;
        bool isLightweightPipeline = false;
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData = null;
        PlayerRenderPipelineSettings.StrippedLightweightPipelineData? strippedLwrpData = null;
        var rendererNames = new Dictionary<int, string>();
        var activePipelinePtr = settings != null
            ? PlayerRenderPipelineSettings.ReadActivePipeline(settings, typeTrees)
            : null;
        if (settings != null && activePipelinePtr == null && settings.version is [>= 7000, ..])
        {
            pipelineAsset = TryFindPipelineAssetFallback(files, settings, out pipelineScript);
        }
        if (settings != null && activePipelinePtr is { } pipeline)
        {
            if (pipeline.IsNull) return new(cameras, null, [], [], ActiveRenderPipeline: "Built-in");
            pipelineAsset = Resolve(settings, pipeline);
            pipelineScript = Script(pipelineAsset);
        }
        if (settings != null && pipelineAsset != null && pipelineScript != null)
        {
            if (PlayerRenderPipelineSettings.PipelineName(pipelineScript) == PlayerRenderPipelineSettings.HighDefinition)
                return ReadHdrpScene(files, sources, cameras, sceneLights, reflectionProbes, settings, pipelineAsset, pipelineScript);
            isLightweightPipeline = pipelineScript is { m_ClassName: "LightweightRenderPipelineAsset" }
                && PlayerRenderPipelineSettings.IsLwrpNamespace(pipelineScript.m_Namespace);
            if (!isLightweightPipeline && pipelineScript is not { m_Namespace: Universal, m_ClassName: "UniversalRenderPipelineAsset" })
                return new(cameras, null, [], [], ActiveRenderPipeline: PlayerRenderPipelineSettings.PipelineName(pipelineScript));
            try
            {
                pipelineFields = Fields(pipelineAsset, pipelineScript);
                if (pipelineFields.Contains("m_RendererDataList"))
                {
                    (renderers, defaultIndex) = PlayerRenderPipelineSettings.ReadRendererList(pipelineAsset, pipelineFields);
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
        bool hasUrpCamera = false;
        uint layers = 0;
        bool post = false;
        int? inspectionRendererIndex = null;
        for (int i = 0; i < sources.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sources[i];
            var (overlay, grading, hasData, rendererIndex) = ReadAdditionalCameraData(source.Owner, source.Transform);
            hasUrpCamera |= hasData;
            cameras[i] = source.Info with { IsOverlay = overlay, Grading = grading,
                Renderer = rendererIndex is null or -1 ? defaultRenderer : RendererAt(rendererIndex.Value, allowFallbackToDefault: true) };
            if (source.Info.IsActive && !overlay && rendererIndex is >= 0
                && (uint)rendererIndex.Value < (uint)renderers.Length && !renderers[rendererIndex.Value].IsNull)
            {
                if (source.Info.IsMain || !inspectionRendererIndex.HasValue)
                    inspectionRendererIndex = rendererIndex.Value;
            }
            if (grading.HasValue)
            {
                layers |= grading.Value.LayerMask;
                post = true;
            }
        }
        if (pipelineAsset == null)
        {
            if (hasUrpCamera)
                throw new InvalidDataException("Cannot determine the active URP pipeline from this player's QualitySettings and GraphicsSettings.");
            return new(cameras, null, [], []);
        }

        var bases = cameras.Where(c => c.IsActive && !c.IsOverlay).ToArray();
        var tagged = bases.Where(c => c.IsMain).ToArray();
        var inspection = tagged.Length == 1 ? tagged[0] : bases.Length == 1 ? bases[0] : null;
        bool hdr = post && !isLightweightPipeline && ReadHdrGrading(pipelineAsset, strippedPipelineData, strippedUniversalPipeline);
        var urpSettings = isLightweightPipeline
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
                ReflectionProbeAtlas: false)
            : ReadUrpRendererSettings(
                pipelineAsset,
                pipelineFields,
                strippedPipelineData,
                renderers,
                inspectionRendererIndex ?? defaultIndex);
        var defaultVolumeProfile = isLightweightPipeline
            ? null
            : ReadUrpDefaultVolumeProfile(settings, pipelineAsset, pipelineFields, strippedPipelineData);

        var selectors = new List<Scene3DNearestGroupSelector>();
        var volumes = new List<MonoBehaviour>();
        var urpDecalComponents = new List<(MonoBehaviour Component, MonoScript Script)>();
        var vectors = new Dictionary<string, Vec4>(StringComparer.Ordinal);
        foreach (var file in files)
            CollectSceneComponents(file, layers != 0, volumes, urpDecalComponents, selectors, vectors);
        var stack = isLightweightPipeline
            ? null
            : new Scene3DCameraVolumeStack(hdr, inspection?.Grading, ReadVolumes(layers, volumes))
            {
                DefaultProfile = defaultVolumeProfile
            };
        var urpDecalProjectors = urpDecalComponents.Count > 0
            ? ReadUrpDecalProjectors(urpDecalComponents)
            : null;
        if (selectors.Count > 0)
        {
            var grouped = new List<Scene3DLightInfo>(sceneLights);
            ApplyLightGroups(grouped, files);
            for (int i = 0; i < grouped.Count; i++) sceneLights[i] = grouped[i];
        }
        _ = strippedLwrpData;
        return new(cameras, stack, selectors.ToArray(), vectors,
            DefaultRenderer: defaultRenderer,
            ActiveRenderPipeline: isLightweightPipeline
                ? PlayerRenderPipelineSettings.Lightweight
                : PlayerRenderPipelineSettings.Universal,
            UrpSettings: urpSettings,
            UrpDecalProjectors: urpDecalProjectors);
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
                    new(camera.m_SensorSize.X, camera.m_SensorSize.Y), new(camera.m_LensShift.X, camera.m_LensShift.Y), camera.m_GateFitMode) : null;
                var viewpoint = new Scene3DCameraInfo(new(file.fileName, camera.m_PathID, AssetHandle.BuildUniqueID(file, camera.m_PathID)), owner.m_Name,
                    MirrorX(position), MirrorX(forward), MirrorX(up), camera.m_NearClipPlane, camera.m_FarClipPlane, camera.m_FieldOfView,
                    camera.m_Orthographic ? camera.m_OrthographicSize : null, camera.m_CullingMask, camera.Enabled && IsActive(owner),
                    owner.m_Tag == MainCameraTag, false, lens, null);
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

    private (bool Overlay, Scene3DCameraGrading? Grading, bool HasData, int? RendererIndex) ReadAdditionalCameraData(GameObject owner, Transform transform)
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
                        return (false, null, true, lwrpCam.RendererIndex);
                    if (IsStrippedBehaviourWithoutSchema(data))
                        return (false, null, true, null);
                    throw;
                }
                if (PlayerRenderPipelineSettings.TryReadStrippedUniversalCameraData(data, script, out var cameraData))
                {
                    Scene3DCameraGrading? strippedGrading = null;
                    if (cameraData.RenderPostProcessing)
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
                        strippedGrading = new(cameraData.VolumeLayerMask, strippedTrigger);
                    }
                    return (cameraData.IsOverlay, strippedGrading, true, cameraData.RendererIndex);
                }
                if (IsStrippedBehaviourWithoutSchema(data))
                    return (false, null, true, null);
                throw;
            }
            if (isLwrpCam)
            {
                int? lwrpRendererIndex = fields.Contains("m_RendererIndex") ? fields["m_RendererIndex"] as int? : null;
                return (false, null, true, lwrpRendererIndex);
            }
            int kind = 0;
            if (fields.Contains("m_CameraType"))
            {
                if (fields["m_CameraType"] is not int parsedKind || parsedKind is not (0 or 1))
                    throw Missing(data, "m_CameraType");
                kind = parsedKind;
            }
            int? rendererIndex = fields["m_RendererIndex"] as int?;
            if (fields.Contains("m_RendererIndex") && rendererIndex == null) throw Missing(data, "m_RendererIndex");
            if (!Flag(fields, "m_RenderPostProcessing")) return (kind == 1, null, true, rendererIndex);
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
            return (kind == 1, new(layers, fixedTrigger), true, rendererIndex);
        }
        return default;
    }

    private void CollectSceneComponents(SerializedFile file, bool post, List<MonoBehaviour> volumes,
        List<(MonoBehaviour Component, MonoScript Script)> urpDecals,
        List<Scene3DNearestGroupSelector> selectors, Dictionary<string, Vec4> vectors)
    {
        var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
        foreach (var info in file.m_Objects)
        {
            if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
            token.ThrowIfCancellationRequested();
            var script = ComponentScript(file, info, scriptsByType, out var component);
            if (script == null) continue;
            bool isVolume = post && script is { m_Namespace: Rendering, m_ClassName: "Volume" };
            bool isUrpDecal = script is { m_Namespace: Universal, m_ClassName: "DecalProjector" };
            var (groups, bindings) = GetLayouts(file, script);
            if (!isVolume && !isUrpDecal && groups == null && bindings.Length == 0) continue;
            component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
            if (component.m_Enabled == 0 || component.m_GameObject.IsNull) continue;
            if (isVolume)
                volumes.Add(component);
            if (isUrpDecal && IsActive(Resolve(file, component.m_GameObject)))
                urpDecals.Add((component, script));
            if ((groups != null || bindings.Length > 0) && IsActive(Resolve(file, component.m_GameObject)))
            {
                if (groups != null) ReadGroupSelector(component, script, groups, selectors);
                if (bindings.Length > 0) ReadShaderVectors(component, script, bindings, vectors);
            }
        }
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

    private Scene3DColorVolume[] ReadVolumes(uint layers, List<MonoBehaviour> components)
    {
        var volumes = new List<(float Priority, Scene3DColorVolume Volume)>();
        foreach (var behaviour in components)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var file = behaviour.assetsFile;
                var owner = Resolve(file, behaviour.m_GameObject);
                if ((uint)owner.m_Layer >= 32 || (layers & (1u << owner.m_Layer)) == 0)
                    continue;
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

        // Stripped IL2CPP Volume (28B across URP 10-17):
        // isGlobal(4B), priority(4F), blendDistance(4F), weight(4F), sharedProfile(12B PPtr).
        var parsed = ReadBinaryBody(behaviour, static (reader, end) =>
        {
            if (end - reader.Position != 28)
                return ((bool IsGlobal, float Priority, float BlendDistance, float Weight, PPtr<MonoBehaviour> Profile)?)null;
            bool g = ReadAlignedBool(reader, end);
            float p = reader.ReadSingle();
            float bd = reader.ReadSingle();
            float w = reader.ReadSingle();
            var prof = new PPtr<MonoBehaviour>(reader);
            return (g, p, bd, w, prof);
        });
        if (!parsed.HasValue)
            return false;
        (isGlobal, priority, blendDistance, weight, sharedProfile) = parsed.Value;
        return true;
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
                if (count < 0 || count > 256 || (long)count * 12 > end - reader.Position)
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
            ShadowsMidtonesHighlights = smh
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
        // URP 7-9 (Core RP 7-9): active(4), displayName(str), postExposure(8), contrast(16), colorFilter(32), hueShift(16), saturation(16).
        // URP 12-17 (56B): active(4), postExposure(8), contrast(8), colorFilter(20), hueShift(8), saturation(8).
        // URP 10 (84B-96B): ClampedFloatParameter includes min/max (+8B each), ColorParameter includes flags.
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        var parsed = ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            if (bodySize < 56)
                return ((float? Pe, float? Ct, Vec3? Cf, float? Hs, float? Sat)?)null;
            if (!ReadAlignedBool(reader, end))
                return null;

            if (isLegacyCoreRp && bodySize >= 96)
            {
                SkipBinaryString(reader, end); // displayName
                if (end - reader.Position == 88)
                {
                    float? pe = ReadBinaryFloatParam(reader, end);
                    float? ct = ReadBinaryClampedFloatParam8(reader, end);
                    Vec3? cf = ReadBinaryColorRgbParam8(reader, end);
                    float? hs = ReadBinaryClampedFloatParam8(reader, end);
                    float? sat = ReadBinaryClampedFloatParam8(reader, end);
                    return (pe, ct, cf, hs, sat);
                }
                reader.Position = bodyStart + 4;
            }

            if (bodySize == 56)
            {
                float? pe = ReadBinaryFloatParam(reader, end);
                float? ct = ReadBinaryFloatParam(reader, end);
                Vec3? cf = ReadBinaryColorRgbParam(reader, end);
                float? hs = ReadBinaryFloatParam(reader, end);
                float? sat = ReadBinaryFloatParam(reader, end);
                return (pe, ct, cf, hs, sat);
            }

            if (bodySize is >= 84 and <= 104)
            {
                float? pe = ReadBinaryFloatParam(reader, end);
                float? ct = ReadBinaryFloatParam(reader, end);
                float ctMin = reader.ReadSingle();
                float ctMax = reader.ReadSingle();
                if (MathF.Abs(ctMin - (-100f)) > 1e-3f || MathF.Abs(ctMax - 100f) > 1e-3f)
                    return null;
                Vec3? cf = ReadBinaryColorRgbParam(reader, end);
                // Jump to trailing hueShift(16B) + saturation(16B) at end - 32 to handle 84B/92B/96B URP 10 variants.
                reader.Position = end - 32;
                float? hs = ReadBinaryFloatParam(reader, end);
                float hsMin = reader.ReadSingle();
                float hsMax = reader.ReadSingle();
                float? sat = ReadBinaryFloatParam(reader, end);
                float satMin = reader.ReadSingle();
                float satMax = reader.ReadSingle();
                if (MathF.Abs(hsMin - (-180f)) > 1e-3f || MathF.Abs(hsMax - 180f) > 1e-3f
                    || MathF.Abs(satMin - (-100f)) > 1e-3f || MathF.Abs(satMax - 100f) > 1e-3f)
                {
                    return null;
                }
                return (pe, ct, cf, hs, sat);
            }

            return null;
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

        // Stripped IL2CPP Tonemapping: URP 7-9 (+displayName), 12B (URP 12), or 76B (URP 14-17).
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (bodySize < 12 || bodySize > 160)
                return (Scene3DTonemapping?)null;
            if (!ReadAlignedBool(reader, end))
                return null;
            if (isLegacyCoreRp && bodySize >= 16)
            {
                SkipBinaryString(reader, end); // displayName
            }
            return ReadBinaryEnumParam<Scene3DTonemapping>(reader, end);
        });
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
                TintLinear: ReadColorRgbSrgbToLinearOverride(fields, "tint"));
            return ov.Threshold.HasValue || ov.Intensity.HasValue || ov.Scatter.HasValue || ov.Clamp.HasValue || ov.TintLinear.HasValue
                ? ov : null;
        }

        // Stripped IL2CPP Bloom:
        // URP 7-9 (Core RP 7-9): active(4), displayName(str), threshold(12), intensity(12), scatter(16), clamp(12), tint(32), ...
        // URP 12 (100B): active(4), threshold(8), intensity(8), scatter(8), clamp(8), tint(20), highQualityFiltering(8), skipIterations(8), dirtTexture(20), dirtIntensity(8).
        // URP 14/17.0 (116B) & URP 17.3-17.4 (124B, adds filter(8) after highQualityFiltering):
        //   active(4), skipIterations(8), threshold(8), intensity(8), scatter(8), clamp(8), tint(20), ...
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodyStart = reader.Position;
            long bodySize = end - bodyStart;
            if (isLegacyCoreRp && bodySize >= 92)
            {
                if (!ReadAlignedBool(reader, end))
                    return null;
                SkipBinaryString(reader, end); // displayName
                if (end - reader.Position >= 84)
                {
                    float? lThreshold = ReadBinaryMinFloatParam8(reader, end);
                    float? lIntensity = ReadBinaryMinFloatParam8(reader, end);
                    float? lScatter = ReadBinaryClampedFloatParam8(reader, end);
                    float? lClamp = ReadBinaryMinFloatParam8(reader, end);
                    Vec3? lTint = ReadBinaryColorRgbSrgbToLinearParam8(reader, end);
                    if (!lThreshold.HasValue && !lIntensity.HasValue && !lScatter.HasValue && !lClamp.HasValue && !lTint.HasValue)
                        return null;
                    return new Scene3DUrpBloomOverride(true, lThreshold, lIntensity, lScatter, lClamp, lTint);
                }
                reader.Position = bodyStart;
            }
            if (bodySize is not (100 or 116 or 124))
                return null;
            if (!ReadAlignedBool(reader, end))
                return null;
            if (bodySize is 116 or 124)
            {
                SkipBytes(reader, end, 8); // obsolete skipIterations
            }
            float? threshold = ReadBinaryFloatParam(reader, end);
            float? intensity = ReadBinaryFloatParam(reader, end);
            float? scatter = ReadBinaryFloatParam(reader, end);
            float? clamp = ReadBinaryFloatParam(reader, end);
            Vec3? tintLinear = ReadBinaryColorRgbSrgbToLinearParam(reader, end);
            if (!threshold.HasValue && !intensity.HasValue && !scatter.HasValue && !clamp.HasValue && !tintLinear.HasValue)
                return null;
            return new Scene3DUrpBloomOverride(true, threshold, intensity, scatter, clamp, tintLinear);
        });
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
        // URP 7-9: active(4), displayName(str), color(32), center(12), intensity(16), smoothness(16), rounded(8).
        // URP 12-17 (60B): active(4), color(20), center(12), intensity(8), smoothness(8), rounded(8).
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (isLegacyCoreRp && bodySize >= 92)
            {
                if (!ReadAlignedBool(reader, end))
                    return null;
                SkipBinaryString(reader, end); // displayName
                if (end - reader.Position != 84)
                    return null;
                Vec3? lColor = ReadBinaryColorRgbSrgbToLinearParam8(reader, end);
                Vec2? lCenter = ReadBinaryVec2Param(reader, end);
                float? lIntensity = ReadBinaryClampedFloatParam8(reader, end);
                float? lSmoothness = ReadBinaryClampedFloatParam8(reader, end);
                bool? lRounded = ReadBinaryBoolParam(reader, end);
                if (!lColor.HasValue && !lCenter.HasValue && !lIntensity.HasValue && !lSmoothness.HasValue && !lRounded.HasValue)
                    return null;
                return new Scene3DUrpVignetteOverride(true, lColor, lCenter, lIntensity, lSmoothness, lRounded);
            }
            if (bodySize != 60)
                return null;
            if (!ReadAlignedBool(reader, end))
                return null;
            Vec3? colorLinear = ReadBinaryColorRgbSrgbToLinearParam(reader, end);
            Vec2? center = ReadBinaryVec2Param(reader, end);
            float? intensity = ReadBinaryFloatParam(reader, end);
            float? smoothness = ReadBinaryFloatParam(reader, end);
            bool? rounded = ReadBinaryBoolParam(reader, end);
            if (!colorLinear.HasValue && !center.HasValue && !intensity.HasValue && !smoothness.HasValue && !rounded.HasValue)
                return null;
            return new Scene3DUrpVignetteOverride(true, colorLinear, center, intensity, smoothness, rounded);
        });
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
        // URP 7-9: active(4), displayName(str), temperature(16), tint(16).
        // URP 12-17 (20B): active(4), temperature(8), tint(8).
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (isLegacyCoreRp && bodySize >= 40)
            {
                if (!ReadAlignedBool(reader, end))
                    return null;
                SkipBinaryString(reader, end); // displayName
                if (end - reader.Position != 32)
                    return null;
                var lov = new Scene3DUrpWhiteBalanceOverride(
                    ReadBinaryClampedFloatParam8(reader, end),
                    ReadBinaryClampedFloatParam8(reader, end));
                return lov.HasAnyOverride ? lov : null;
            }
            if (bodySize != 20)
                return null;
            if (!ReadAlignedBool(reader, end))
                return null;
            var ov = new Scene3DUrpWhiteBalanceOverride(
                ReadBinaryFloatParam(reader, end),
                ReadBinaryFloatParam(reader, end));
            return ov.HasAnyOverride ? ov : null;
        });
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
        // URP 7-9: active(4), displayName(str), lift(20), gamma(20), gain(20).
        // URP 12-17 (64B): active(4), lift(20), gamma(20), gain(20).
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (isLegacyCoreRp && bodySize >= 68)
            {
                if (!ReadAlignedBool(reader, end))
                    return null;
                SkipBinaryString(reader, end); // displayName
                if (end - reader.Position != 60)
                    return null;
                var lov = new Scene3DUrpLiftGammaGainOverride(
                    ReadBinaryVec4Param(reader, end),
                    ReadBinaryVec4Param(reader, end),
                    ReadBinaryVec4Param(reader, end));
                return lov.HasAnyOverride ? lov : null;
            }
            if (bodySize != 64)
                return null;
            if (!ReadAlignedBool(reader, end))
                return null;
            var ov = new Scene3DUrpLiftGammaGainOverride(
                ReadBinaryVec4Param(reader, end),
                ReadBinaryVec4Param(reader, end),
                ReadBinaryVec4Param(reader, end));
            return ov.HasAnyOverride ? ov : null;
        });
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
        // URP 7-9: active(4), displayName(str), shadows(20), midtones(20), highlights(20), 4x MinFloat(12).
        // URP 12-17 (96B): active(4), shadows(20), midtones(20), highlights(20), shadowsStart(8), shadowsEnd(8), highlightsStart(8), highlightsEnd(8).
        bool isLegacyCoreRp = IsLegacyCoreRp7To9VolumeComponent(comp);
        return ReadBinaryBody(comp, (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (isLegacyCoreRp && bodySize >= 116)
            {
                if (!ReadAlignedBool(reader, end))
                    return null;
                SkipBinaryString(reader, end); // displayName
                if (end - reader.Position != 108)
                    return null;
                var lov = new Scene3DUrpShadowsMidtonesHighlightsOverride(
                    ReadBinaryVec4Param(reader, end),
                    ReadBinaryVec4Param(reader, end),
                    ReadBinaryVec4Param(reader, end),
                    ReadBinaryMinFloatParam8(reader, end),
                    ReadBinaryMinFloatParam8(reader, end),
                    ReadBinaryMinFloatParam8(reader, end),
                    ReadBinaryMinFloatParam8(reader, end));
                return lov.HasAnyOverride ? lov : null;
            }
            if (bodySize != 96)
                return null;
            if (!ReadAlignedBool(reader, end))
                return null;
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

    private Scene3DUrpRendererSettings ReadUrpRendererSettings(
        MonoBehaviour pipelineAsset,
        IDictionary? pipelineFields,
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData,
        PPtr<MonoBehaviour>[] renderers,
        int activeRendererIndex)
    {
        bool probeBlending = true;
        bool probeBoxProjection = true;
        bool probeAtlas = false;
        if (pipelineFields != null)
        {
            if (pipelineFields.Contains("m_ReflectionProbeBlending"))
                probeBlending = ReadOptionalFlag(pipelineFields, "m_ReflectionProbeBlending", true);
            if (pipelineFields.Contains("m_ReflectionProbeBoxProjection"))
                probeBoxProjection = ReadOptionalFlag(pipelineFields, "m_ReflectionProbeBoxProjection", true);
            if (pipelineFields.Contains("m_ReflectionProbeAtlas"))
                probeAtlas = ReadOptionalFlag(pipelineFields, "m_ReflectionProbeAtlas", false);
        }
        else if (strippedPipelineData.HasValue)
        {
            probeBlending = strippedPipelineData.Value.ReflectionProbeBlending;
            probeBoxProjection = strippedPipelineData.Value.ReflectionProbeBoxProjection;
            probeAtlas = strippedPipelineData.Value.ReflectionProbeAtlas;
        }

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

        if ((uint)activeRendererIndex < (uint)renderers.Length && !renderers[activeRendererIndex].IsNull)
        {
            try
            {
                var rendererObj = Resolve(pipelineAsset.assetsFile, renderers[activeRendererIndex]);
                var rendererScript = Script(rendererObj);
                var featurePtrs = new List<PPtr<MonoBehaviour>>();

                if (TryReadFields(rendererObj, rendererScript, out var rendererFields) && rendererFields != null)
                {
                    if (rendererFields.Contains("m_RenderingMode") && rendererFields["m_RenderingMode"] is int mode && mode is >= 0 and <= 2)
                        renderingMode = mode;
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
                    if (PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererData(rendererObj, rendererScript, out var strippedRenderer))
                    {
                        renderingMode = strippedRenderer.RenderingMode;
                        foreach (var ptr in strippedRenderer.RendererFeatures)
                        {
                            if (!ptr.IsNull) featurePtrs.Add(ptr);
                        }
                        decodedAny = true;
                    }

                    // URP 17.0+ UniversalRendererData adds a 108B debugShaders + probeVolumeResources header ahead of m_RendererFeatures;
                    // fall back to LegacySrpStrippedDecoders whenever feature discovery came back empty or failed.
                    if (!decodedAny || featurePtrs.Count == 0)
                    {
                        byte[] rendererBody = ReadBinaryBody(rendererObj, static (reader, end) => reader.ReadBytes(checked((int)(end - reader.Position))));
                        if (LegacySrpStrippedDecoders.TryDecodeLegacyForwardRendererData(rendererBody, out var decodedRenderer))
                        {
                            if (!decodedAny || (renderingMode == 0 && decodedRenderer.RenderingMode != 0))
                                renderingMode = decodedRenderer.RenderingMode;
                            if (featurePtrs.Count == 0 && decodedRenderer.RendererFeatures.Count > 0)
                            {
                                foreach (var fref in decodedRenderer.RendererFeatures)
                                {
                                    if (!fref.IsNull)
                                        featurePtrs.Add(new PPtr<MonoBehaviour>(fref.FileId, fref.PathId, rendererObj.assetsFile));
                                }
                            }
                        }
                    }
                }

                if (renderingMode == 2 && !probeAtlas)
                {
                    probeAtlas = true;
                }

                foreach (var featurePtr in featurePtrs)
                {
                    token.ThrowIfCancellationRequested();
                    try
                    {
                        var featureObj = Resolve(rendererObj.assetsFile, featurePtr);
                        var featureScript = Script(featureObj);
                        if (featureScript is { m_Namespace: Universal, m_ClassName: "DecalRendererFeature" })
                        {
                            ReadUrpDecalRendererFeature(
                                featureObj,
                                featureScript,
                                ref decalTechnique,
                                ref dBufferSurfaceData,
                                ref decalLayers,
                                ref decalNormalBlend,
                                ref decalMaxDrawDistance);
                        }
                        else if (featureScript is { m_Namespace: Universal, m_ClassName: "ScreenSpaceAmbientOcclusion" })
                        {
                            ReadUrpSsaoFeature(
                                featureObj,
                                featureScript,
                                ref ssaoEnabled,
                                ref ssaoIntensity,
                                ref ssaoRadius,
                                ref ssaoDirectLightingStrength);
                        }
                    }
                    catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
                    {
                        Logger.Warning($"URP RendererFeature skipped: {ex.Message}");
                    }
                }
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException)
            {
                Logger.Warning($"URP UniversalRendererData metadata skipped: {ex.Message}");
            }
        }

        return new Scene3DUrpRendererSettings(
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
            ReflectionProbeAtlas: probeAtlas);
    }

    private void ReadUrpDecalRendererFeature(
        MonoBehaviour feature,
        MonoScript script,
        ref int decalTechnique,
        ref int dBufferSurfaceData,
        ref bool decalLayers,
        ref int decalNormalBlend,
        ref float decalMaxDrawDistance)
    {
        if (TryReadFields(feature, script, out var fields) && fields != null)
        {
            bool active = !fields.Contains("m_Active") || ReadOptionalFlag(fields, "m_Active", true);
            if (!active) return;
            var settingsDict = fields.Contains("m_Settings") && fields["m_Settings"] is IDictionary s ? s : fields;
            int rawTech = settingsDict.Contains("technique") && settingsDict["technique"] is int t ? t : 0;
            // URP Automatic(0) resolves to DBuffer(1) on desktop DX11.
            decalTechnique = rawTech == 2 ? 2 : 1;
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
            return;
        }

        if (PlayerRenderPipelineSettings.TryReadStrippedUrpDecalRendererFeature(feature, script, out var stripped)
            && stripped.Active)
        {
            decalTechnique = stripped.Technique == 2 ? 2 : 1;
            decalMaxDrawDistance = stripped.MaxDrawDistance > 0f ? stripped.MaxDrawDistance : 1000f;
            decalLayers = stripped.DecalLayers;
            dBufferSurfaceData = stripped.DBufferSurfaceData;
            decalNormalBlend = stripped.ScreenSpaceNormalBlend;
            return;
        }

        byte[] decalBody = ReadBinaryBody(feature, static (reader, end) => reader.ReadBytes(checked((int)(end - reader.Position))));
        if (LegacySrpStrippedDecoders.TryDecodeUrpDecalRendererFeature(
                decalBody, out bool lActive, out int lTech, out float lDist, out bool lLayers, out int lSurf, out int lNorm)
            && lActive)
        {
            decalTechnique = lTech == 2 ? 2 : 1;
            decalMaxDrawDistance = lDist > 0f ? lDist : 1000f;
            decalLayers = lLayers;
            dBufferSurfaceData = lSurf;
            decalNormalBlend = lNorm;
        }
    }

    private void ReadUrpSsaoFeature(
        MonoBehaviour feature,
        MonoScript script,
        ref bool ssaoEnabled,
        ref float ssaoIntensity,
        ref float ssaoRadius,
        ref float ssaoDirectLightingStrength)
    {
        if (TryReadFields(feature, script, out var fields) && fields != null)
        {
            bool active = !fields.Contains("m_Active") || ReadOptionalFlag(fields, "m_Active", true);
            if (!active) return;
            var s = fields.Contains("m_Settings") && fields["m_Settings"] is IDictionary d ? d : fields;
            float intensity = ReadOptionalFloat(s, s.Contains("Intensity") ? "Intensity" : "m_Intensity", 0.5f);
            float radius = ReadOptionalFloat(s, s.Contains("Radius") ? "Radius" : "m_Radius", 0.35f);
            float direct = ReadOptionalFloat(s, s.Contains("DirectLightingStrength") ? "DirectLightingStrength" : "m_DirectLightingStrength", 0.25f);
            ssaoEnabled = true;
            ssaoIntensity = float.IsFinite(intensity) ? Math.Clamp(intensity, 0f, 4f) : 0.5f;
            ssaoRadius = float.IsFinite(radius) ? Math.Clamp(radius, 0.01f, 5f) : 0.35f;
            ssaoDirectLightingStrength = float.IsFinite(direct) ? Math.Clamp(direct, 0f, 1f) : 0.25f;
            return;
        }

        if (PlayerRenderPipelineSettings.TryReadStrippedUrpSsaoFeature(feature, script, out var stripped)
            && stripped.Active)
        {
            ssaoEnabled = true;
            ssaoIntensity = Math.Clamp(stripped.Intensity, 0f, 4f);
            ssaoRadius = Math.Clamp(stripped.Radius, 0.01f, 5f);
            ssaoDirectLightingStrength = Math.Clamp(stripped.DirectLightingStrength, 0f, 1f);
            return;
        }

        byte[] ssaoBody = ReadBinaryBody(feature, static (reader, end) => reader.ReadBytes(checked((int)(end - reader.Position))));
        if (LegacySrpStrippedDecoders.TryDecodeUrpSsaoFeature(
                ssaoBody, out bool lActive, out float lIntensity, out float lRadius, out float lDirect)
            && lActive)
        {
            ssaoEnabled = true;
            ssaoIntensity = Math.Clamp(lIntensity, 0f, 4f);
            ssaoRadius = Math.Clamp(lRadius, 0.01f, 5f);
            ssaoDirectLightingStrength = Math.Clamp(lDirect, 0f, 1f);
        }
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
                legacy.ColorGradingMode);
            return true;
        }

        data = default;
        return false;
    }

    private MonoBehaviour? TryFindPipelineAssetFallback(SerializedFile[] files, SerializedFile playerSettings, out MonoScript? script)
    {
        script = null;
        var seen = new HashSet<SerializedFile>();
        var candidates = new List<SerializedFile>();
        void AddFile(SerializedFile? sf)
        {
            if (sf != null && seen.Add(sf)) candidates.Add(sf);
        }
        AddFile(playerSettings);
        if (playerSettings.assetsManager?.assetsFileList is { } loaded)
        {
            foreach (var sf in loaded) AddFile(sf);
        }
        foreach (var sf in files) AddFile(sf);

        foreach (var sf in candidates)
        {
            var scriptsByType = new Dictionary<SerializedType, MonoScript?>();
            foreach (var info in sf.m_Objects)
            {
                if (info.classID != (int)ClassIDType.MonoBehaviour) continue;
                token.ThrowIfCancellationRequested();
                var candidateScript = ComponentScript(sf, info, scriptsByType, out var loadedObj);
                if (candidateScript == null) continue;
                bool isKnownPipeline =
                    (candidateScript is { m_Namespace: Universal, m_ClassName: "UniversalRenderPipelineAsset" })
                    || (candidateScript is { m_ClassName: "HDRenderPipelineAsset" }
                        && candidateScript.m_Namespace is "UnityEngine.Rendering.HighDefinition" or "UnityEngine.Experimental.Rendering.HDPipeline")
                    || (candidateScript is { m_ClassName: "LightweightRenderPipelineAsset" }
                        && PlayerRenderPipelineSettings.IsLwrpNamespace(candidateScript.m_Namespace));
                if (isKnownPipeline)
                {
                    script = candidateScript;
                    return loadedObj ?? ObjectAt<MonoBehaviour>(sf, info.m_PathID);
                }
            }
        }
        return null;
    }

    private Scene3DColorVolume? ReadUrpDefaultVolumeProfile(
        SerializedFile? playerSettings,
        MonoBehaviour pipelineAsset,
        IDictionary? pipelineFields,
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData)
    {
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
                            defaultProfile = ReadProfile(Resolve(globals.assetsFile, globalProfilePtr), weight: 1f, blendDistance: 0f);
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
                var assetProfile = ReadProfile(Resolve(pipelineAsset.assetsFile, assetProfilePtr), weight: 1f, blendDistance: 0f);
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

        // Stripped IL2CPP URP DecalProjector: 76B (URP 12, no m_RenderingLayerMask) / 80B (URP 14) / 88B (URP 17).
        // m_Material(12), drawDistance(4), fadeScale(4), startAngleFade(4), endAngleFade(4),
        // uvScale(8), uvBias(8), [renderingLayerMask/decalLayerMask(4U) in URP 14+], scaleMode(4), offset(12), size(12), fadeFactor(4)
        // (+ URP 17 tail: version(4), decalLayerMask(4U)).
        var decoded = ReadBinaryBody(component, static (reader, end) =>
        {
            long bodySize = end - reader.Position;
            if (bodySize is not (76 or 80 or 88))
                return (ParsedDecalProjectorData?)null;
            var matPtr = new PPtr<Material>(reader);
            float drawDistance = reader.ReadSingle();
            float fadeScale = reader.ReadSingle();
            float startAngleFade = reader.ReadSingle();
            float endAngleFade = reader.ReadSingle();
            var uvScale = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            var uvBias = new Vec2(reader.ReadSingle(), reader.ReadSingle());
            uint layerMask = bodySize == 76 ? 1u : reader.ReadUInt32();
            int scaleMode = reader.ReadInt32();
            var offset = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            var size = new Vec3(reader.ReadSingle(), reader.ReadSingle(), reader.ReadSingle());
            float fadeFactor = reader.ReadSingle();
            if (bodySize == 88)
            {
                _ = reader.ReadInt32(); // m_Version
                uint legacyMask = reader.ReadUInt32();
                if (layerMask == 0u && legacyMask != 0u)
                    layerMask = legacyMask;
            }
            if (scaleMode is < 0 or > 1)
                return null;
            return new ParsedDecalProjectorData(
                matPtr, drawDistance, fadeScale, startAngleFade, endAngleFade,
                uvScale, uvBias, false, layerMask, scaleMode, offset, size, fadeFactor);
        });
        if (!decoded.HasValue)
            return false;
        parsed = decoded.Value;
        return true;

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
        if (!ReadOptionalFlag(param, "m_OverrideState", false)) return null;
        if (!param.Contains("m_Value") || param["m_Value"] is not IDictionary v) return null;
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
        string? path = PlayerBehaviourFields.FindDataDirectory(scene) is { } dir
            ? Path.Combine(dir, File.Exists(Path.Combine(dir, managers)) ? managers : "data.unity3d")
            : resolveDiskPath?.Invoke(managers);
        if (scene.assetsManager.TryFindSerializedFile(managers, path, out var loaded)) return loaded;
        return path == null ? null : Open(scene, managers, path);
    }

    private bool ReadHdrGrading(MonoBehaviour asset, PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedData, bool stripped)
    {
        if (strippedData.HasValue)
            return strippedData.Value.SupportsHdr && strippedData.Value.ColorGradingMode == 1;
        if (stripped)
            return false;
        var fields = Fields(asset, Script(asset));
        if (fields["m_ColorGradingMode"] is not int mode || mode is not (0 or 1))
            throw Missing(asset, "m_ColorGradingMode");
        return Flag(fields, "m_SupportsHDR") && mode == 1;
    }

    private bool HasNoTypeTreeSchema(MonoBehaviour behaviour) =>
        typeTrees.GetExactTypeTree(behaviour.serializedType)?.m_Nodes is not { Count: > 0 };

    private bool IsStrippedBehaviourWithoutSchema(MonoBehaviour behaviour) =>
        HasNoTypeTreeSchema(behaviour)
        && !behaviourFields.OpenManagedDirectory(behaviour.assetsFile);

    private static bool IsLegacyCoreRp7To9VolumeComponent(MonoBehaviour comp) =>
        comp.assetsFile?.version is { Length: >= 2 } v && v[0] > 0 && (v[0] < 2020 || (v[0] == 2020 && v[1] <= 1));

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
