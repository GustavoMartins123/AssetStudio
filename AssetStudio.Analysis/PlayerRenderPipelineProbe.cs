using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Mono.Cecil;

namespace AssetStudio.Analysis;

// Follow only the player settings, the chosen pipeline asset and its renderer scripts.
internal static class PlayerRenderPipelineProbe
{
    internal static string Read(string dataDirectory, HashSet<string> signatureFiles, List<string> warnings)
    {
        var manager = new AssetsManager();
        using var fields = new PlayerBehaviourFields(manager.TypeTreeStore);
        var files = new Dictionary<string, SerializedFile>(StringComparer.OrdinalIgnoreCase);
        var opened = new Stack<IDisposable>();
        BundleFile? bundle = null;
        string? pipeline = null;
        try
        {
            string packed = Path.Combine(dataDirectory, "data.unity3d");
            if (!File.Exists(Path.Combine(dataDirectory, "globalgamemanagers")) && File.Exists(packed))
            {
                signatureFiles.Add(packed);
                var source = new FileReader(packed);
                opened.Push(source);
                bundle = new BundleFile(source, null, false, lazyBlockDecompression: true);
                opened.Push(bundle);
            }
            var player = Open("globalgamemanagers");
            var pointer = PlayerRenderPipelineSettings.ReadActivePipeline(player, manager.TypeTreeStore)
                ?? throw new InvalidDataException($"Unrecognized pipeline settings in Unity {player.unityVersion}.");
            if (pointer.IsNull) return "Built-in";
            var asset = Resolve(player, pointer);
            var script = Resolve(asset.assetsFile, asset.m_Script);
            pipeline = PlayerRenderPipelineSettings.PipelineName(script);
            if (pipeline != "URP") return pipeline;
            var (renderers, index) = PlayerRenderPipelineSettings.ReadRendererList(asset, fields.Read(asset, script));
            var renderer = Resolve(asset.assetsFile, renderers[index]);
            return $"{pipeline} · {PlayerRenderPipelineSettings.RendererName(Resolve(renderer.assetsFile, renderer.m_Script))}";
        }
        catch (Exception e) when (e is IOException or InvalidDataException or NotSupportedException or UnauthorizedAccessException
            or ArgumentException or OverflowException or AssemblyResolutionException)
        {
            warnings.Add($"Render pipeline detection: {e.Message}");
            return pipeline ?? "Unknown";
        }
        finally
        {
            while (opened.TryPop(out var stream)) stream.Dispose();
            manager.Clear(resetSharedState: false);
        }

        SerializedFile Open(string name)
        {
            if (files.TryGetValue(name, out var file)) return file;
            if (string.IsNullOrWhiteSpace(name) || name is "." or ".." || name.IndexOfAny(['/', '\\', ':']) >= 0)
                throw new InvalidDataException($"Invalid player settings dependency '{name}'.");
            string path = Path.Combine(dataDirectory, name);
            FileReader reader;
            if (bundle != null)
            {
                var entry = bundle.fileList.FirstOrDefault(f => string.Equals(f.fileName, name, StringComparison.OrdinalIgnoreCase))
                    ?? throw new InvalidDataException($"Missing '{name}' in data.unity3d.");
                reader = new FileReader(path, entry.stream);
            }
            else
            {
                signatureFiles.Add(path);
                reader = new FileReader(path);
            }
            opened.Push(reader);
            if (reader.FileType != FileType.AssetsFile)
                throw new InvalidDataException($"'{name}' is not readable as a Unity serialized file.");
            file = new SerializedFile(reader, manager);
            files.Add(name, file);
            return file;
        }

        T Resolve<T>(SerializedFile owner, PPtr<T> pointer) where T : AssetStudio.Object
        {
            if (pointer.m_FileID < 0 || pointer.m_FileID > owner.m_Externals.Count || pointer.IsNull)
                throw new InvalidDataException($"Invalid {typeof(T).Name} reference in '{owner.fileName}'.");
            var target = pointer.m_FileID == 0 ? owner : Open(owner.m_Externals[pointer.m_FileID - 1].fileName);
            if (!target.ObjectInfoDic.TryGetValue(pointer.m_PathID, out var info) ||
                AssetsManager.CreateObjectFromReader(new ObjectReader(target.reader, target, info)) is not T value)
                throw new InvalidDataException($"Missing {typeof(T).Name} at '{target.fileName}' #{pointer.m_PathID}.");
            return value;
        }
    }
}
