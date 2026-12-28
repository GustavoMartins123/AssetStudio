using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Linq;
using Mono.Cecil;

namespace AssetStudio.Analysis;

// Keep player settings and their dependencies alive only while the scene is being written.
internal sealed class UnitySceneExportPipelineReader : IDisposable
{
    private readonly Stack<IDisposable> opened = new();
    private readonly Dictionary<string, SerializedFile> files = new(StringComparer.OrdinalIgnoreCase);
    private readonly AssetsManager manager;
    private readonly string? dataDirectory;
    private readonly PlayerBehaviourFields fields;
    private BundleFile? bundle;

    private UnitySceneExportPipelineReader(SerializedFile scene, string? dataDirectory)
    {
        manager = scene.assetsManager;
        this.dataDirectory = dataDirectory;
        fields = new PlayerBehaviourFields(manager.TypeTreeStore);
    }

    internal MonoBehaviour? Pipeline { get; private set; }
    internal string? Error { get; private set; }

    internal static UnitySceneExportPipelineReader? Open(SerializedFile? scene, Func<string, string?>? resolvePath = null)
    {
        if (scene?.assetsManager == null) return null;
        const string managers = "globalgamemanagers";
        var directory = PlayerBehaviourFields.FindDataDirectory(scene)
            ?? Path.GetDirectoryName(resolvePath?.Invoke(managers));
        var scope = new UnitySceneExportPipelineReader(scene, directory);
        try
        {
            var settings = scope.OpenFile(managers);
            if (settings != null)
            {
                var pointer = PlayerRenderPipelineSettings.ReadActivePipeline(settings, scope.manager.TypeTreeStore);
                if (pointer is { IsNull: false })
                {
                    var asset = scope.Resolve(settings, pointer.m_FileID, pointer.m_PathID) as MonoBehaviour
                        ?? throw new InvalidDataException("The active render pipeline asset could not be resolved.");
                    var script = scope.Resolve(asset.assetsFile, asset.m_Script.m_FileID, asset.m_Script.m_PathID) as MonoScript
                        ?? throw new InvalidDataException("The active render pipeline script could not be resolved.");
                    if (script is { m_Namespace: PlayerRenderPipelineSettings.UniversalNamespace, m_ClassName: "UniversalRenderPipelineAsset" })
                    {
                        scope.Pipeline = asset;
                        return scope;
                    }
                }
            }
            scope.Dispose();
            return null;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException)
        {
            scope.Error = ex.Message;
            return scope;
        }
        catch
        {
            scope.Dispose();
            throw;
        }
    }

    private SerializedFile? OpenFile(string name)
    {
        if (files.TryGetValue(name, out var known)) return known;
        if (string.IsNullOrEmpty(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new InvalidDataException("Invalid serialized file name in the render pipeline.");
        string? path = dataDirectory == null ? null : Path.Combine(dataDirectory, name);
        if (manager.TryFindSerializedFile(name, path, out var loaded))
            return files[name] = loaded;
        if (dataDirectory == null || path == null) return null;
        FileReader reader;
        if (File.Exists(path))
        {
            reader = new FileReader(path);
        }
        else
        {
            var packedPath = Path.Combine(dataDirectory, "data.unity3d");
            if (!File.Exists(packedPath)) return null;
            if (bundle == null)
            {
                var source = new FileReader(packedPath);
                opened.Push(source);
                bundle = new BundleFile(source, null, false, lazyBlockDecompression: true);
                opened.Push(bundle);
            }
            var entry = bundle.fileList.FirstOrDefault(e => string.Equals(e.fileName, name, StringComparison.OrdinalIgnoreCase));
            if (entry == null) return null;
            reader = new FileReader(path, entry.stream);
        }
        opened.Push(reader);
        if (reader.FileType != FileType.AssetsFile)
            throw new InvalidDataException($"'{name}' is not a Unity serialized file.");
        return files[name] = new SerializedFile(reader, manager);
    }

    internal AssetStudio.Object? Resolve(SerializedFile owner, int fileId, long pathId)
    {
        if (pathId == 0) return null;
        var file = Target(owner, fileId);
        if (file == null) return null;
        if (file.TryGetObject(pathId, out var cached)) return cached;
        if (!file.ObjectInfoDic.TryGetValue(pathId, out var info)) return null;
        using var reader = file.reader.Clone();
        var asset = AssetsManager.CreateObjectFromReader(new ObjectReader(reader, file, info));
        asset?.DetachTemporaryReader();
        return asset;
    }

    private SerializedFile? Target(SerializedFile owner, int fileId) =>
        fileId == 0 ? owner : fileId > 0 && fileId <= owner.m_Externals.Count
            ? OpenFile(owner.m_Externals[fileId - 1].fileName) : null;

    internal string? ReadShaderName(SerializedFile owner, int fileId, long pathId)
    {
        if (pathId == 0 || Target(owner, fileId) is not { } file
            || !file.TryGetObjectClassId(pathId, out int classId) || classId != (int)ClassIDType.Shader)
            return null;
        if (file.TryGetObject(pathId, out var cached) && cached is Shader shader) return shader.DisplayName;
        using var reader = file.reader.Clone();
        return Shader.ReadDisplayName(new ObjectReader(reader, file, file.ObjectInfoDic[pathId]));
    }

    internal OrderedDictionary? ReadFields(MonoBehaviour asset, MonoScript script)
    {
        if (manager.TypeTreeStore.GetExactTypeTree(asset.serializedType)?.m_Nodes is { Count: > 0 }
            || fields.OpenManagedDirectory(asset.assetsFile))
        {
            try
            {
                return (OrderedDictionary)fields.Read(asset, script);
            }
            catch (AssemblyResolutionException ex)
            {
                throw new InvalidDataException($"Cannot read serialized fields of '{script.m_ClassName}' from '{script.m_AssemblyName}'.", ex);
            }
        }
        if (script.m_Namespace != PlayerRenderPipelineSettings.UniversalNamespace) return null;
        if (script.m_ClassName == "UniversalRenderPipelineAsset"
            && PlayerRenderPipelineSettings.TryReadStrippedUniversalPipeline(asset, script, out var pipeline))
        {
            var result = new OrderedDictionary
            {
                ["m_RendererDataList"] = Array.ConvertAll(pipeline.Renderers, Pointer),
                ["m_DefaultRendererIndex"] = pipeline.DefaultRendererIndex,
                ["m_RequireDepthTexture"] = pipeline.RequireDepthTexture,
                ["m_RequireOpaqueTexture"] = pipeline.RequireOpaqueTexture,
                ["m_SupportsHDR"] = pipeline.SupportsHdr,
                ["m_ColorGradingMode"] = pipeline.ColorGradingMode,
                ["m_ReflectionProbeBlending"] = pipeline.ReflectionProbeBlending,
                ["m_ReflectionProbeBoxProjection"] = pipeline.ReflectionProbeBoxProjection,
                ["m_ReflectionProbeAtlas"] = pipeline.ReflectionProbeAtlas,
                ["m_AdditionalLightsRenderingMode"] = pipeline.AdditionalLightsRenderingMode,
                ["m_SupportsLightLayers"] = pipeline.UseRenderingLayers
            };
            if (pipeline.AssetVersion > 0) result["k_AssetVersion"] = pipeline.AssetVersion;
            if (pipeline.DefaultVolumeProfile is { IsNull: false } profile) result["m_VolumeProfile"] = Pointer(profile);
            return result;
        }
        if (script.m_ClassName is "UniversalRendererData" or "ForwardRendererData" or "Renderer2DData"
            && PlayerRenderPipelineSettings.TryReadStrippedUniversalRendererDetails(asset, script, out var renderer))
        {
            return new OrderedDictionary
            {
                ["m_RendererFeatures"] = Array.ConvertAll(renderer.RendererFeatures, Pointer),
                ["m_RendererFeatureMap"] = renderer.RendererFeatureMap,
                ["m_RenderingMode"] = renderer.RenderingMode,
                ["m_AccurateGbufferNormals"] = renderer.AccurateGbufferNormals,
                ["m_IntermediateTextureMode"] = renderer.IntermediateTextureMode
            };
        }
        if (script.m_ClassName == "UniversalAdditionalCameraData"
            && PlayerRenderPipelineSettings.TryReadStrippedUniversalCameraData(asset, script, out var camera))
        {
            var result = new OrderedDictionary
            {
                ["m_CameraType"] = camera.IsOverlay ? 1 : 0,
                ["m_RendererIndex"] = camera.RendererIndex,
                ["m_VolumeLayerMask"] = new OrderedDictionary { ["m_Bits"] = camera.VolumeLayerMask },
                ["m_RenderPostProcessing"] = camera.RenderPostProcessing,
                ["m_RenderShadows"] = camera.RenderShadows,
                ["m_RequiresDepthTextureOption"] = camera.RequiresDepthTextureOption,
                ["m_RequiresColorTextureOption"] = camera.RequiresOpaqueTextureOption,
                ["m_StopNaN"] = camera.StopNaN,
                ["m_Antialiasing"] = camera.AntialiasingMode,
                ["m_AntialiasingQuality"] = camera.AntialiasingQuality,
                ["m_ClearDepth"] = camera.ClearDepth
            };
            if (camera.VolumeTrigger != null) result["m_VolumeTrigger"] = Pointer(camera.VolumeTrigger);
            if (camera.OverlayCameras != null) result["m_Cameras"] = Array.ConvertAll(camera.OverlayCameras, Pointer);
            return result;
        }
        if (PlayerRenderPipelineSettings.TryReadStrippedUrpDecalRendererFeature(asset, script, out var decal))
        {
            return new OrderedDictionary
            {
                ["m_Active"] = decal.Active,
                ["m_Settings"] = new OrderedDictionary
                {
                    ["technique"] = decal.Technique,
                    ["maxDrawDistance"] = decal.MaxDrawDistance,
                    ["decalLayers"] = decal.DecalLayers,
                    ["dBufferSettings"] = new OrderedDictionary { ["surfaceData"] = decal.DBufferSurfaceData },
                    ["screenSpaceSettings"] = new OrderedDictionary { ["normalBlend"] = decal.ScreenSpaceNormalBlend }
                }
            };
        }
        if (PlayerRenderPipelineSettings.TryReadStrippedUrpSsaoFeature(asset, script, out var ssao))
        {
            var settings = new OrderedDictionary
            {
                ["Downsample"] = ssao.Downsample,
                ["AfterOpaque"] = ssao.AfterOpaque,
                ["Source"] = ssao.Source,
                ["NormalSamples"] = ssao.NormalSamples,
                ["Intensity"] = ssao.Intensity,
                ["DirectLightingStrength"] = ssao.DirectLightingStrength,
                ["Radius"] = ssao.Radius
            };
            if (asset.version[0] >= 2022)
            {
                settings["AOMethod"] = ssao.AOMethod;
                if (ssao.SampleCount is 4 or 8 or 12)
                    settings["Samples"] = ssao.SampleCount switch { 12 => 0, 8 => 1, _ => 2 };
            }
            else if (ssao.SampleCount > 0)
                settings["SampleCount"] = ssao.SampleCount;
            return new OrderedDictionary { ["m_Active"] = ssao.Active, ["m_Settings"] = settings };
        }
        return null;
    }

    private static OrderedDictionary Pointer<T>(PPtr<T> pointer) where T : AssetStudio.Object =>
        new() { ["m_FileID"] = pointer.m_FileID, ["m_PathID"] = pointer.m_PathID };

    public void Dispose()
    {
        fields.Dispose();
        while (opened.TryPop(out var item)) item.Dispose();
    }
}
