using System;
using System.Buffers.Binary;
using System.Collections;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.IO;
using System.Threading;

namespace AssetStudio;

public sealed partial class UnityProjectExporterService
{
    private static void RegisterSourceUrpAssets(ExportState state, CancellationToken token)
    {
        DiscoverSourceUrpAssets(state, token);
        state.UrpAssets?.DiscoverSceneDependencies(token);
        RegisterSourceUrpScripts(state);
    }

    private static void DiscoverSourceUrpAssets(ExportState state, CancellationToken token)
    {
        if (state.Options.SourceUrpPipeline is not { } pipeline
            || state.Options.TargetRenderPipeline is not (UnityProjectRenderPipelineMode.Urp or UnityProjectRenderPipelineMode.Auto))
            return;

        var assets = new SourceUrpAssets(state);
        state.UrpAssets = assets;
        assets.Discover(pipeline, token);
    }

    private static void RegisterSourceUrpScripts(ExportState state)
    {
        if (state.Options.SourcePipelineReadError is { } error)
            state.RecordAssetPartial("RenderPipeline", null, null, 0, "SourcePipelineUnavailable", "m_CustomRenderPipeline", error);
        state.UrpAssets?.RegisterScripts();
    }

    private sealed class SourceUrpAssets(ExportState state)
    {
        private const long MainFileId = 11400000;
        private sealed record SourceAsset(MonoBehaviour Object, string Guid, long FileId, string ScriptGuid, MonoScript? Script)
        {
            internal List<SourceAsset>? Features { get; set; }
            internal long[]? FeatureIds { get; set; }
        }

        private readonly Dictionary<(string File, long PathId), SourceAsset> assets = new();
        private readonly Dictionary<(string File, long PathId), string> shaderNames = new();
        private readonly Queue<SourceAsset> pending = new();
        private readonly HashSet<(string Assembly, string Namespace)> featureNamespaces = new();
        private readonly HashSet<string> customScriptGuids = new(StringComparer.Ordinal);
        internal string PipelineGuid { get; private set; } = string.Empty;

        internal void Discover(MonoBehaviour pipeline, CancellationToken token)
        {
            PipelineGuid = Register(pipeline, null, MainFileId).Guid;
            DiscoverDependencies(token);
        }

        internal void DiscoverSceneDependencies(CancellationToken token, ISet<string>? referencedGuids = null)
        {
            if (featureNamespaces.Count == 0) return;

            // Runtime components can reference profiles which are not referenced by the renderer itself.
            foreach (var node in state.SceneNodes)
            {
                token.ThrowIfCancellationRequested();
                foreach (var component in node.Components)
                {
                    if (component.SourceObject is not MonoBehaviour mb || component.MonoScriptGuid == null
                        || !state.ScriptUsage.TryGetValue(component.MonoScriptGuid, out var usage)
                        || !featureNamespaces.Contains((usage.Assembly, usage.Namespace)))
                        continue;
                    customScriptGuids.Add(component.MonoScriptGuid);
                    if (ReadComponentFields(component, mb, report: false) is { } fields)
                        Scan(fields, mb.assetsFile, token, referencedGuids);
                }
            }
            DiscoverDependencies(token);
        }

        internal OrderedDictionary? ReadComponentFields(ExportedComponentRecord component, MonoBehaviour mb, bool report)
        {
            if (component.MonoScriptGuid is { } guid && state.ScriptUsage.TryGetValue(guid, out var usage)
                && (featureNamespaces.Contains((usage.Assembly, usage.Namespace))
                    || usage is { Namespace: "UnityEngine.Rendering.Universal", ClassName: "UniversalAdditionalCameraData" }))
            {
                return ReadFields(mb, usage.SampleScript, report);
            }
            return ReadMonoBehaviourFields(mb, state, report, component.OwnerGameObjectName);
        }

        private SourceAsset Register(MonoBehaviour asset, SourceAsset? renderer, long fileId)
        {
            var key = (asset.assetsFile.fileName, asset.m_PathID);
            if (assets.TryGetValue(key, out var existing)) return existing;
            var script = Resolve(asset.assetsFile, asset.m_Script.m_FileID, asset.m_Script.m_PathID) as MonoScript;
            string scriptGuid = string.Empty;
            if (script != null)
            {
                bool official = TryResolveOfficialSrpScriptGuid(script.m_Namespace, script.m_ClassName,
                    UnityProjectRenderPipelineMode.Urp, out scriptGuid);
                if (!official)
                {
                    scriptGuid = ComputeMonoScriptGuid(script.m_AssemblyName, script.m_Namespace, script.m_ClassName);
                    customScriptGuids.Add(scriptGuid);
                    if (renderer != null)
                        featureNamespaces.Add((script.m_AssemblyName, script.m_Namespace));
                }
            }
            string guid = renderer?.Guid ?? ComputeUnityAssetGuid("srp-asset", key.fileName, key.m_PathID, asset.m_Name);
            var entry = new SourceAsset(asset, guid, fileId, scriptGuid, script);
            assets.Add(key, entry);
            pending.Enqueue(entry);
            if (renderer != null) (renderer.Features ??= []).Add(entry);
            return entry;
        }

        internal void RegisterScripts()
        {
            foreach (var asset in assets.Values)
            {
                var mb = asset.Object;
                if (asset.Script == null)
                {
                    state.RecordMissingAsset("MonoScript", mb.m_Script.m_PathID,
                        ResolvePPtrFileName(mb.assetsFile, mb.m_Script.m_FileID), mb.m_Name);
                    continue;
                }
                ComponentRegistration.RecordScriptUsage(state, mb, asset.Script, asset.ScriptGuid,
                    !customScriptGuids.Contains(asset.ScriptGuid));
            }
        }

        private AssetStudio.Object? Resolve(SerializedFile owner, int fileId, long pathId)
        {
            if (fileId < 0 || pathId == 0) return null;
            return state.Options.PipelineObjectResolver is { } resolve
                ? resolve(owner, fileId, pathId)
                : ResolveExternalOrLocalObject(owner, fileId, pathId, state);
        }

        private OrderedDictionary? ReadFields(MonoBehaviour mb, MonoScript? script, bool report)
        {
            try
            {
                if (state.Options.PipelineFieldProvider is not { } read)
                    return ReadMonoBehaviourFields(mb, state, recordDiagnostics: report);
                if (script == null)
                    throw new InvalidDataException($"Missing script for '{mb.m_Name}'.");
                return read(mb, script)
                    ?? throw new InvalidDataException($"Serialized fields for '{script.m_ClassName}' are unavailable.");
            }
            catch (Exception ex) when (ex is InvalidDataException or IOException or NotSupportedException or ArgumentException)
            {
                if (report)
                    state.RecordAssetPartial("MonoBehaviour", mb.m_Name, mb.assetsFile.fileName, mb.m_PathID,
                        "UrpAssetFieldsUnavailable", "serializedFields", ex.Message);
                return null;
            }
        }

        private void DiscoverDependencies(CancellationToken token)
        {
            while (pending.TryDequeue(out var asset))
            {
                token.ThrowIfCancellationRequested();
                var fields = ReadFields(asset.Object, asset.Script, report: false);
                if (fields == null) continue;
                if (fields["m_RendererFeatures"] is IList features)
                    RegisterFeatures(asset, features, fields["m_RendererFeatureMap"] as IList, token);
                Scan(fields, asset.Object.assetsFile, token);
            }
        }

        private void RegisterFeatures(SourceAsset renderer, IList features, IList? map, CancellationToken token)
        {
            var ids = renderer.FeatureIds = new long[features.Count];
            var used = new HashSet<long> { MainFileId, 0 };
            for (int i = 0; i < features.Count; i++)
            {
                token.ThrowIfCancellationRequested();
                if (features[i] is not IDictionary pointer || !TryReadPointer(pointer, out int file, out long path)
                    || path == 0 || Resolve(renderer.Object.assetsFile, file, path) is not MonoBehaviour feature)
                    continue;
                long id = path;
                if (map is byte[] bytes && bytes.Length / sizeof(long) > i)
                    id = BinaryPrimitives.ReadInt64LittleEndian(bytes.AsSpan(i * sizeof(long)));
                else if (map != null && i < map.Count && TryConvertLong(map[i], out long storedId))
                    id = storedId;
                if (!used.Add(id))
                {
                    id = path;
                    while (!used.Add(id)) id = checked(id + 1);
                }
                ids[i] = Register(feature, renderer, id).FileId;
            }
        }

        private static bool TryReadPointer(IDictionary fields, out int file, out long path)
        {
            file = 0;
            path = 0;
            return fields.Count == 2 && fields.Contains("m_FileID") && fields.Contains("m_PathID")
                && TryConvertInt(fields["m_FileID"], out file) && TryConvertLong(fields["m_PathID"], out path);
        }

        private void Scan(object? value, SerializedFile owner, CancellationToken token, ISet<string>? referencedGuids = null)
        {
            if (value is IDictionary dict)
            {
                if (TryReadPointer(dict, out int fileId, out long pathId))
                {
                    var key = (ResolvePPtrFileName(owner, fileId), pathId);
                    if (pathId == 0 || shaderNames.ContainsKey(key)) return;
                    if (assets.TryGetValue(key, out var known))
                    {
                        referencedGuids?.Add(known.Guid);
                        return;
                    }
                    token.ThrowIfCancellationRequested();
                    if (state.Options.PipelineShaderNameProvider?.Invoke(owner, fileId, pathId) is { } shaderName)
                    {
                        shaderNames.Add(key, shaderName);
                        return;
                    }
                    var dependency = Resolve(owner, fileId, pathId);
                    if (dependency is MonoBehaviour mb && (mb.m_GameObject == null || mb.m_GameObject.IsNull))
                    {
                        var registered = Register(mb, null, MainFileId);
                        referencedGuids?.Add(registered.Guid);
                    }
                    else if (dependency is Material mat && state.Options.ExportMaterials)
                        RegisterMaterialAsset(mat, state, pipelineDependency: true);
                    else if (dependency is Shader shader)
                        shaderNames.Add(key, shader.DisplayName);
                    else
                        RegisterDiscoveredReferencedAsset(dependency, state);
                    return;
                }
                foreach (DictionaryEntry field in dict)
                    if (field.Key is string key && !MonoBehaviourHeaderFields.Contains(key))
                        Scan(field.Value, owner, token, referencedGuids);
            }
            else if (value is IList list && value is not byte[])
            {
                for (int i = 0; i < list.Count; i++) Scan(list[i], owner, token, referencedGuids);
            }
        }

        // URP renderer and post-processing resources are package assets, independent of scene materials.
        private static string? PackageShaderGuid(string name) => name switch
        {
            "Hidden/TerrainEngine/Details/UniversalPipeline/BillboardWavingDoublePass" => "29868e73b638e48ca99a19ea58c48d90",
            "Hidden/TerrainEngine/Details/UniversalPipeline/Vertexlit" => "f6783ab646d374f94b199774402a5144",
            "Hidden/TerrainEngine/Details/UniversalPipeline/WavingDoublePass" => "e507fdfead5ca47e8b9a768b51c291a1",
            "Hidden/Universal Render Pipeline/Blit" => "c17132b1f77d20942aa75f8429c0f8bc",
            "Hidden/Universal Render Pipeline/Bloom" => "5f1864addb451f54bae8c86d230f736e",
            "Hidden/Universal Render Pipeline/BokehDepthOfField" => "2aed67ad60045d54ba3a00c91e2d2631",
            "Hidden/Universal Render Pipeline/CameraMotionBlur" => "1edcd131364091c46a17cbff0b1de97a",
            "Hidden/Universal Render Pipeline/CameraMotionVectors" => "c56b7e0d4c7cb484e959caeeedae9bbf",
            "Hidden/Universal Render Pipeline/CopyDepth" => "d6dae50ee9e1bfa4db75f19f99355220",
            "Hidden/Universal Render Pipeline/DBufferClear" => "f056d8bd2a1c7e44e9729144b4c70395",
            "Hidden/Universal Render Pipeline/Debug/DebugReplacement" => "cf852408f2e174538bcd9b7fda1c5ae7",
            "Hidden/Universal Render Pipeline/Edge Adaptive Spatial Upsampling" => "562b7ae4f629f144aa97780546fce7c6",
            "Hidden/Universal Render Pipeline/FallbackError" => "e6e9a19c3678ded42a3bc431ebef7dbd",
            "Hidden/Universal Render Pipeline/FallbackLoading" => "7f888aff2ac86494babad1c2c5daeee2",
            "Hidden/Universal Render Pipeline/FinalPost" => "c49e63ed1bbcb334780a3bd19dfed403",
            "Hidden/Universal Render Pipeline/GaussianDepthOfField" => "5e7134d6e63e0bc47a1dd2669cedb379",
            "Hidden/Universal Render Pipeline/LensFlareDataDriven" => "6cda457ac28612740adb23da5d39ea92",
            "Hidden/Universal Render Pipeline/LutBuilderHdr" => "ec9fec698a3456d4fb18cf8bacb7a2bc",
            "Hidden/Universal Render Pipeline/LutBuilderLdr" => "65df88701913c224d95fc554db28381a",
            "Hidden/Universal Render Pipeline/MaterialError" => "5fd9a8feb75a4b5894c241777f519d4e",
            "Hidden/Universal Render Pipeline/ObjectMotionVectors" => "7b3ede40266cd49a395def176e1bc486",
            "Hidden/Universal Render Pipeline/PaniniProjection" => "a15b78cf8ca26ca4fb2090293153c62c",
            "Hidden/Universal Render Pipeline/Sampling" => "04c410c9937594faa893a11dceb85f7e",
            "Hidden/Universal Render Pipeline/Scaling Setup" => "e8ee25143a34b8c4388709ea947055d1",
            "Hidden/Universal Render Pipeline/StencilDeferred" => "e9155b26e1bc55942a41e518703fe304",
            "Hidden/Universal Render Pipeline/Stop NaN" => "1121bb4e615ca3c48b214e79e841e823",
            "Hidden/Universal Render Pipeline/SubpixelMorphologicalAntialiasing" => "63eaba0ebfb82cc43bde059b4a8c65f6",
            "Hidden/Universal Render Pipeline/TemporalAA" => "131f1b93a4ebd459ba87b6bad055fb33",
            "Hidden/Universal Render Pipeline/UberPost" => "e7857e9d0c934dc4f83f270f8447b006",
            "Hidden/Universal Render Pipeline/XR/XRMirrorView" => "d5a307c014552314b9f560906d708772",
            "Hidden/Universal Render Pipeline/XR/XROcclusionMesh" => "4431b1f1f743fbf4eb310a967890cbea",
            "Hidden/Universal/BlitHDROverlay" => "a89bee29cffa951418fc1e2da94d1959",
            "Hidden/Universal/CoreBlit" => "93446b5c5339d4f00b85c159e1159b7c",
            "Hidden/Universal/CoreBlitColorAndDepth" => "d104b2fc1ca6445babb8e90b0758136b",
            "Hidden/Universal/HDRDebugView" => "573620ae32aec764abd4d728906d2587",
            _ => UrpPackageShaders.TryGetValue(name, out var materialShader) ? materialShader.Guid : null
        };

        internal bool TryWriteReference(StreamWriter sw, SerializedFile? owner, int fileId, long pathId, in YamlSerializationContext ctx)
        {
            var key = (ResolvePPtrFileName(owner, fileId), pathId);
            if (shaderNames.TryGetValue(key, out var shaderName))
            {
                if (PackageShaderGuid(shaderName) is { } guid)
                {
                    sw.Write("{fileID: 4800000, guid: ");
                    sw.Write(guid);
                    sw.Write(", type: 3}");
                }
                else
                {
                    ctx.RecordUnresolvedPPtr(fileId, pathId, key.Item1, $"Shader '{shaderName}'");
                    sw.Write("{fileID: 0}");
                }
                return true;
            }
            if (!assets.TryGetValue(key, out var asset)) return false;
            sw.Write("{fileID: ");
            WriteInvariant(sw, asset.FileId);
            if (asset.Guid != ctx.AssetGuid)
            {
                sw.Write(", guid: ");
                sw.Write(asset.Guid);
                sw.Write(", type: 2");
            }
            sw.Write('}');
            return true;
        }

        internal void WriteAssets(CancellationToken token)
        {
            string directory = EnsureConfinedDirectory(state.RootDirWithSep,
                Path.Combine(state.RootDirWithSep, "Assets", "Settings"));
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var asset in assets.Values)
            {
                token.ThrowIfCancellationRequested();
                if (asset.FileId != MainFileId) continue;
                var fileName = asset.Guid == PipelineGuid ? "ExportedUrpAsset" : asset.Object.m_Name;
                string name = state.AllocateUniqueAssetName(names, fileName, "RenderPipeline", asset.Object.m_PathID);
                string path = EnsureConfinedPath(state.RootDirWithSep, Path.Combine(directory, name + ".asset"));
                using var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, SmallFileStreamBufferSize);
                using var sw = new StreamWriter(stream, Utf8NoBom, SmallStreamWriterCharBufferSize) { NewLine = "\n" };
                sw.WriteLine("%YAML 1.1");
                sw.WriteLine("%TAG !u! tag:unity3d.com,2011:");
                WriteObject(sw, asset);
                if (asset.Features != null)
                    foreach (var feature in asset.Features)
                    {
                        token.ThrowIfCancellationRequested();
                        WriteObject(sw, feature);
                    }
                WriteNativeAssetMetaFile(EnsureConfinedPath(state.RootDirWithSep, path + ".meta"), asset.Guid);
            }
        }

        private void WriteObject(StreamWriter sw, SourceAsset asset)
        {
            var fields = ReadFields(asset.Object, asset.Script, report: true);
            if (fields != null && asset.FeatureIds is { } ids)
            {
                var serialized = new byte[checked(ids.Length * sizeof(long))];
                for (int i = 0; i < ids.Length; i++)
                    BinaryPrimitives.WriteInt64LittleEndian(serialized.AsSpan(i * sizeof(long)), ids[i]);
                var original = fields;
                fields = new OrderedDictionary(original.Count + 1);
                foreach (DictionaryEntry field in original)
                    fields.Add(field.Key, field.Value);
                fields["m_RendererFeatureMap"] = serialized;
            }
            WriteMonoBehaviourYaml(sw, new ExportedComponentRecord
            {
                Kind = ExportedComponentKind.MonoBehaviour,
                FileId = asset.FileId,
                OwnerGameObjectFileId = 0,
                SourceObject = asset.Object,
                MonoScriptGuid = asset.ScriptGuid
            }, state, fields, asset.Guid);
        }

        internal bool IsSourceScript(string guid) => customScriptGuids.Contains(guid);

        internal void ReportUnavailableScripts()
        {
            foreach (var guid in customScriptGuids)
            {
                if (!state.ScriptUsage.TryGetValue(guid, out var usage)
                    || usage.RecoveryKind is ScriptRecoveryKind.RecoveredSource or ScriptRecoveryKind.ApproximateDecompiled)
                    continue;
                state.RecordAssetPartial("MonoScript", usage.ClassName, usage.SampleScript?.assetsFile.fileName,
                    usage.SampleScript?.m_PathID ?? 0, "UrpScriptUnavailable", "m_Script",
                    $"The source for '{usage.Namespace}.{usage.ClassName}' in '{usage.Assembly}' was not exported. Unity needs the original script with GUID {guid}.");
            }
        }
    }
}
