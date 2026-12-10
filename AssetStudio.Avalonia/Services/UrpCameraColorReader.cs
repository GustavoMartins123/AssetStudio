using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Mono.Cecil;
using Matrix = System.Numerics.Matrix4x4;
using Quat = System.Numerics.Quaternion;
using Vec3 = System.Numerics.Vector3;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services;

internal sealed record SceneCameraData(Scene3DCameraInfo[] Cameras, Scene3DCameraVolumeStack? Volumes,
    Scene3DNearestGroupSelector[] Selectors, Dictionary<string, Vec4> ShaderVectors, string? ShaderError = null,
    string DefaultRenderer = "", string? ActiveRenderPipeline = null, Scene3DHdrpFrameSettings? HdrpSettings = null,
    Scene3DHeightFog? HeightFog = null, Scene3DHdrpVolumeStack? HdrpVolumes = null,
    Scene3DHdrpDecalProjectorInfo[]? HdrpDecalProjectors = null);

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
        PPtr<MonoBehaviour>[] renderers = [];
        int defaultIndex = 0;
        bool strippedUniversalPipeline = false;
        PlayerRenderPipelineSettings.StrippedUniversalPipelineData? strippedPipelineData = null;
        var rendererNames = new Dictionary<int, string>();
        if (settings != null && PlayerRenderPipelineSettings.ReadActivePipeline(settings, typeTrees) is { } pipeline)
        {
            if (pipeline.IsNull) return new(cameras, null, [], [], ActiveRenderPipeline: "Built-in");
            pipelineAsset = Resolve(settings, pipeline);
            var pipelineScript = Script(pipelineAsset);
            if (PlayerRenderPipelineSettings.PipelineName(pipelineScript) == PlayerRenderPipelineSettings.HighDefinition)
                return ReadHdrpScene(files, sources, cameras, sceneLights, reflectionProbes, settings, pipelineAsset, pipelineScript);
            if (pipelineScript is not { m_Namespace: Universal, m_ClassName: "UniversalRenderPipelineAsset" })
                return new(cameras, null, [], [], ActiveRenderPipeline: PlayerRenderPipelineSettings.PipelineName(pipelineScript));
            try
            {
                (renderers, defaultIndex) = PlayerRenderPipelineSettings.ReadRendererList(pipelineAsset, Fields(pipelineAsset, pipelineScript));
            }
            catch (InvalidDataException) when (IsStrippedBehaviourWithoutSchema(pipelineAsset))
            {
                strippedUniversalPipeline = true;
                if (PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(pipelineAsset, out var decoded))
                {
                    strippedPipelineData = decoded;
                    renderers = decoded.Renderers;
                    defaultIndex = decoded.DefaultRendererIndex;
                }
            }
        }
        string RendererAt(int index)
        {
            if (pipelineAsset == null) return string.Empty;
            if (strippedUniversalPipeline && renderers.Length == 0)
                return PlayerRenderPipelineSettings.UniversalRenderer;
            if ((uint)index >= (uint)renderers.Length || renderers[index].IsNull)
            {
                if (strippedUniversalPipeline)
                    return PlayerRenderPipelineSettings.UniversalRenderer;
                throw new InvalidDataException($"Missing URP renderer at index {index} in '{pipelineAsset.m_Name}'.");
            }
            if (!rendererNames.TryGetValue(index, out var name))
            {
                try
                {
                    name = PlayerRenderPipelineSettings.RendererName(Script(Resolve(pipelineAsset.assetsFile, renderers[index])));
                }
                catch (Exception ex) when (strippedUniversalPipeline && ex is InvalidDataException or IOException)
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
        for (int i = 0; i < sources.Count; i++)
        {
            token.ThrowIfCancellationRequested();
            var source = sources[i];
            var (overlay, grading, hasData, rendererIndex) = ReadAdditionalCameraData(source.Owner, source.Transform);
            hasUrpCamera |= hasData;
            cameras[i] = source.Info with { IsOverlay = overlay, Grading = grading,
                Renderer = rendererIndex is null or -1 ? defaultRenderer : RendererAt(rendererIndex.Value) };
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
        bool hdr = post && ReadHdrGrading(pipelineAsset, strippedPipelineData, strippedUniversalPipeline);
        var selectors = new List<Scene3DNearestGroupSelector>();
        var volumes = new List<MonoBehaviour>();
        var vectors = new Dictionary<string, Vec4>(StringComparer.Ordinal);
        foreach (var file in files)
            CollectSceneComponents(file, layers != 0, volumes, selectors, vectors);
        var stack = new Scene3DCameraVolumeStack(hdr, inspection?.Grading, ReadVolumes(layers, volumes));
        if (selectors.Count > 0)
        {
            var grouped = new List<Scene3DLightInfo>(sceneLights);
            ApplyLightGroups(grouped, files);
            for (int i = 0; i < grouped.Count; i++) sceneLights[i] = grouped[i];
        }
        return new(cameras, stack, selectors.ToArray(), vectors, DefaultRenderer: defaultRenderer, ActiveRenderPipeline: PlayerRenderPipelineSettings.Universal);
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
            if (data.m_Enabled == 0 || data.m_Script.IsNull ||
                Script(data) is not { m_Namespace: Universal, m_ClassName: "UniversalAdditionalCameraData" } script) continue;
            IDictionary fields;
            try
            {
                fields = Fields(data, script);
            }
            catch (InvalidDataException) when (IsStrippedBehaviourWithoutSchema(data))
            {
                if (PlayerRenderPipelineSettings.TryReadStrippedUniversalCameraData(data, out var cameraData))
                    return (cameraData.IsOverlay, null, true, cameraData.RendererIndex);
                return (false, null, true, null);
            }
            if (fields["m_CameraType"] is not int kind || kind is not (0 or 1)) throw Missing(data, "m_CameraType");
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
            var (groups, bindings) = GetLayouts(file, script);
            if (!isVolume && groups == null && bindings.Length == 0) continue;
            component ??= ObjectAt<MonoBehaviour>(file, info.m_PathID);
            if (component.m_Enabled == 0 || component.m_GameObject.IsNull) continue;
            if (isVolume)
                volumes.Add(component);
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
            var file = behaviour.assetsFile;
            var owner = Resolve(file, behaviour.m_GameObject);
            if ((uint)owner.m_Layer >= 32 || (layers & (1u << owner.m_Layer)) == 0)
                continue;
            var activation = ReadActivation(owner);
            if (!activation.Active) continue;
            IDictionary fields;
            try
            {
                fields = Fields(behaviour, Script(behaviour));
            }
            catch (InvalidDataException) when (IsStrippedBehaviourWithoutSchema(behaviour))
            {
                continue;
            }
            float weight = Math.Clamp(EffectPreviewAssets.Float(fields, "weight"), 0f, 1f);
            var profile = Pointer<MonoBehaviour>(fields["sharedProfile"], file);
            if (weight == 0 || profile.IsNull) continue;
            var volume = ReadProfile(Resolve(file, profile), weight, EffectPreviewAssets.Float(fields, "blendDistance"));
            if (volume == null) continue;
            // Volume.isGlobal is serialized directly in older SRP packages; newer ones serialize its backing field.
            if (!Flag(fields, fields.Contains("isGlobal") ? "isGlobal" : "m_IsGlobal"))
                volume = volume with { Colliders = ReadLocalColliders(owner) };
            volumes.Add((EffectPreviewAssets.Float(fields, "priority"), volume with { Layer = owner.m_Layer, Groups = activation.Groups }));
        }

        // OrderBy is stable. Unity applies volumes of equal priority in registration order.
        return volumes.OrderBy(v => v.Priority).Select(v => v.Volume).ToArray();
    }

    private Scene3DColorVolume? ReadProfile(MonoBehaviour profile, float weight, float blendDistance)
    {
        float? exposure = null, contrast = null, saturation = null;
        Scene3DTonemapping? tonemapping = null;
        if (Script(profile) is not { m_Namespace: Rendering, m_ClassName: "VolumeProfile" } script)
            throw Missing(profile, "VolumeProfile.components");
        IDictionary profileFields;
        try
        {
            profileFields = Fields(profile, script);
        }
        catch (InvalidDataException) when (IsStrippedBehaviourWithoutSchema(profile))
        {
            return null;
        }
        if (profileFields["components"] is not IList components)
            throw Missing(profile, "VolumeProfile.components");
        foreach (var value in components)
        {
            var ptr = Pointer<MonoBehaviour>(value, profile.assetsFile);
            if (ptr.IsNull)
                continue;
            var component = Resolve(profile.assetsFile, ptr);
            var kind = Script(component);
            if (kind.m_Namespace != Universal || kind.m_ClassName is not ("ColorAdjustments" or "Tonemapping"))
                continue;
            IDictionary fields;
            try
            {
                fields = Fields(component, kind);
            }
            catch (InvalidDataException) when (IsStrippedBehaviourWithoutSchema(component))
            {
                continue;
            }
            if (!Flag(fields, "active"))
                continue;
            if (kind.m_ClassName == "ColorAdjustments")
            {
                exposure = ReadOverride(fields, "postExposure");
                contrast = ReadOverride(fields, "contrast");
                saturation = ReadOverride(fields, "saturation");
            }
            else
            {
                var mode = EffectPreviewAssets.Fields(fields, "mode");
                if (Flag(mode, "m_OverrideState"))
                {
                    if (mode["m_Value"] is not int valueMode || !Enum.IsDefined((Scene3DTonemapping)valueMode))
                        throw Missing(component, "Tonemapping.mode");
                    tonemapping = (Scene3DTonemapping)valueMode;
                }
            }
        }
        return exposure == null && contrast == null && saturation == null && tonemapping == null
            ? null : new(weight, blendDistance, null, exposure, contrast, saturation, tonemapping);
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

    private bool IsStrippedBehaviourWithoutSchema(MonoBehaviour behaviour) =>
        typeTrees.GetExactTypeTree(behaviour.serializedType)?.m_Nodes is not { Count: > 0 }
        && !behaviourFields.OpenManagedDirectory(behaviour.assetsFile);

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
            var fields = ReadLocalColliderFields(ReaderFor(owner.assetsFile, info), typeTrees);
            if (!Flag(fields, "m_Enabled"))
                continue;
            if (type == ClassIDType.MeshCollider)
                throw new NotSupportedException($"Distance to the MeshCollider of local volume '{owner.m_Name}' is unsupported.");
            colliders.Add(ReadColliderShape(world, type, fields));
        }
        return colliders.ToArray();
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

    private static float? ReadOverride(IDictionary fields, string name)
    {
        var parameter = EffectPreviewAssets.Fields(fields, name);
        return Flag(parameter, "m_OverrideState") ? EffectPreviewAssets.Float(parameter, "m_Value") : null;
    }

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
