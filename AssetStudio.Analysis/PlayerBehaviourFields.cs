using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using Mono.Cecil;

namespace AssetStudio.Analysis;

internal sealed class PlayerBehaviourFields(TypeTreeStore typeTrees) : IDisposable
{
    private readonly Dictionary<(MonoScript, string), TypeTree> trees = new();
    private readonly MyAssemblyResolver assemblies = new();
    private string? managedDirectory;

    internal IDictionary Read(MonoBehaviour behaviour, MonoScript script)
    {
        var tree = typeTrees.GetExactTypeTree(behaviour.serializedType);
        if (tree?.m_Nodes is not { Count: > 0 })
        {
            var key = (script, behaviour.assetsFile.unityVersion);
            if (!trees.TryGetValue(key, out tree))
            {
                if (!OpenManagedDirectory(behaviour.assetsFile))
                    throw new InvalidDataException($"'{script.m_ClassName}' needs a serialized type tree or the player's Managed assemblies.");
                tree = behaviour.ConvertToTypeTree(script, (assembly, name) => FindManagedType(assembly, name)
                    ?? throw new InvalidDataException($"Missing managed type '{name}' in '{assembly}'."));
                trees.Add(key, tree);
            }
        }
        return behaviour.ToType(tree) ?? throw new InvalidDataException($"Cannot read '{script.m_ClassName}' in '{behaviour.assetsFile.fileName}'.");
    }

    internal bool OpenManagedDirectory(SerializedFile file)
    {
        if (managedDirectory != null) return true;
        if (FindDataDirectory(file) is not { } data) return false;
        string candidate = Path.Combine(data, "Managed");
        if (Directory.Exists(Path.Combine(data, "il2cpp_data")) && Path.GetFileName(data).EndsWith("_Data", StringComparison.OrdinalIgnoreCase))
        {
            var player = Path.GetFileName(data)[..^5];
            candidate = Path.Combine(Path.GetDirectoryName(data)!, player + ProjectRuntimeDetector.UnityBackupFolderSuffix, "Managed");
        }
        if (!Directory.Exists(candidate)) return false;
        managedDirectory = candidate;
        foreach (var search in assemblies.GetSearchDirectories()) assemblies.RemoveSearchDirectory(search);
        assemblies.AddSearchDirectory(candidate);
        return true;
    }

    internal TypeDefinition? FindManagedType(string assembly, string name)
    {
        if (string.IsNullOrEmpty(assembly) || assembly.IndexOfAny(['/', '\\', ':']) >= 0)
            throw new InvalidDataException($"Invalid managed assembly for '{name}'.");
        string module = assembly.EndsWith(".dll", StringComparison.OrdinalIgnoreCase) ? assembly[..^4] : assembly;
        return File.Exists(Path.Combine(managedDirectory!, module + ".dll"))
            ? assemblies.Resolve(new AssemblyNameReference(module, null)).MainModule.GetType(name) : null;
    }

    internal static string? FindDataDirectory(SerializedFile file)
    {
        for (var path = Path.GetDirectoryName(file.originalPath); !string.IsNullOrEmpty(path); path = Path.GetDirectoryName(path))
            if (File.Exists(Path.Combine(path, "globalgamemanagers")) || File.Exists(Path.Combine(path, "data.unity3d")))
                return path;
        return null;
    }

    public void Dispose() => assemblies.Dispose();
}
