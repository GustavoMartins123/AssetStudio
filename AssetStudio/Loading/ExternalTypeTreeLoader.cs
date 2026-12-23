using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace AssetStudio;

internal sealed class ExternalTypeTreeLoader(AssetsManager manager, Action<string> logWarning)
{
    private readonly object learningLock = new();

    internal int LoadExternalTypeTreeSchema(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            throw new ArgumentException("Schema path must not be empty.", nameof(path));
        }

        int loadedCount;
        if (Directory.Exists(path))
        {
            loadedCount = manager.TypeTreeStore.LoadExternalSchemaDirectory(path);
        }
        else if (File.Exists(path))
        {
            loadedCount = manager.TypeTreeStore.LoadExternalSchemaFile(path);
        }
        else
        {
            throw new FileNotFoundException($"External TypeTree schema path not found: '{path}'.", path);
        }

        if (loadedCount > 0)
        {
            ResolveExternalTypeTrees(Array.Empty<SerializedFile>(), manager.RecordDiagnostic);
        }

        return loadedCount;
    }

    internal static bool IsStandaloneSerializedFilePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        string fileName = ArchiveContainerReader.TrySplitVirtualPath(path, out _, out _)
            ? ArchiveContainerReader.GetVirtualFileName(path)
            : Path.GetFileName(path);

        if (string.IsNullOrEmpty(fileName))
        {
            return false;
        }

        return fileName.EndsWith(".assets", StringComparison.OrdinalIgnoreCase)
            || fileName.EndsWith(".sharedAssets", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("globalgamemanagers", StringComparison.OrdinalIgnoreCase)
            || fileName.StartsWith("mainData", StringComparison.OrdinalIgnoreCase)
            || (fileName.StartsWith("level", StringComparison.OrdinalIgnoreCase)
                && fileName.Length > 5
                && char.IsDigit(fileName[5]));
    }

    internal int EnsureLearnedTypeTreesForStrippedFiles(
        IReadOnlyList<SerializedFile>? files,
        IReadOnlyCollection<ClassIDType>? targetClassIds = null,
        Func<AssetHandle, string?>? resolveSourcePath = null)
    {
        if (files == null || files.Count == 0 || manager.ProjectIndex.Arena.Count == 0)
        {
            return 0;
        }

        HashSet<int>? allowed = null;
        if (targetClassIds is { Count: > 0 })
        {
            allowed = new HashSet<int>(targetClassIds.Count);
            foreach (var classId in targetClassIds)
                allowed.Add((int)classId);
        }

        var store = manager.TypeTreeStore;
        long generation = manager.SessionGeneration;
        bool IsCurrent() => generation == manager.SessionGeneration && ReferenceEquals(store, manager.TypeTreeStore);

        // Keep the hot path lock free for already resolved or previously probed handles.
        if (!FindMissingTypes(store, files, allowed, null))
            return 0;

        lock (learningLock)
        {
            var missing = new List<(SerializedType Type, TypeTreeSchemaContext Context)>();
            if (!FindMissingTypes(store, files, allowed, missing) || !IsCurrent())
                return 0;

            var missingClasses = new HashSet<int>();
            foreach (var item in missing)
                missingClasses.Add(item.Type.classID);

            int beforeCount = store.LearnedTypeTreeCount;
            foreach (var path in TypeTreeProbeCandidates.Enumerate(
                manager.ProjectIndex.Arena, files, missingClasses, resolveSourcePath, IsCurrent))
            {
                if (!IsCurrent())
                    return 0;
                TypeTreeSourceProbe.Probe(manager, path, store);
                missingClasses.Clear();
                foreach (var item in missing)
                {
                    if (StillMissing(store, item.Type, item.Context))
                        missingClasses.Add(item.Type.classID);
                }
                if (missingClasses.Count == 0)
                    break;
            }

            if (!IsCurrent())
                return 0;
            foreach (var file in files)
                file?.ResolveExternalTypeTrees(store);

            foreach (var item in missing)
            {
                if (StillMissing(store, item.Type, item.Context))
                    store.MarkUnlearnedProbeAttempted(item.Type.classID, item.Type.m_OldTypeHash, item.Context);
            }
            return Math.Max(0, store.LearnedTypeTreeCount - beforeCount);
        }
    }

    private static bool StillMissing(TypeTreeStore store, SerializedType type, TypeTreeSchemaContext schemaContext) =>
        type.m_Type?.m_Nodes is not { Count: > 0 }
        && type.m_OldTypeHash is { Length: 16 } hash
        && !store.TryGetLearnedTypeTree(type.classID, hash, schemaContext, out _);

    private static bool FindMissingTypes(
        TypeTreeStore store,
        IReadOnlyList<SerializedFile> files,
        HashSet<int>? allowedClassIds,
        List<(SerializedType Type, TypeTreeSchemaContext Context)>? result)
    {
        for (int f = 0; f < files.Count; f++)
        {
            var file = files[f];
            if (file == null || file.IsTypeTreeEnabled || file.m_Types is not { Count: > 0 } || file.m_Objects is not { Count: > 0 })
                continue;

            var schemaContext = TypeTreeSchemaContext.FromSerializedFile(file);
            HashSet<int>? presentClassIds = null;
            foreach (var type in file.m_Types)
            {
                if (type == null || type.HasEmbeddedTypeTree || type.m_Type?.m_Nodes is { Count: > 0 }
                    || type.m_OldTypeHash is not { Length: 16 } hash || !hash.AsSpan().ContainsAnyExcept((byte)0)
                    || (allowedClassIds != null && !allowedClassIds.Contains(type.classID)))
                    continue;

                if (store.TryGetLearnedTypeTree(type.classID, hash, schemaContext, out var learned))
                {
                    Interlocked.CompareExchange(ref type.m_Type, learned, null);
                    continue;
                }
                if (store.IsUnlearnedProbeAttempted(type.classID, hash, schemaContext))
                    continue;

                if (result == null)
                    return true;

                if (presentClassIds == null)
                {
                    presentClassIds = new HashSet<int>();
                    var scratch = new ObjectInfo();
                    for (int o = 0; o < file.m_Objects.Count; o++)
                        presentClassIds.Add(file.m_Objects.ReadForIndex(o, scratch).classID);
                }
                if (presentClassIds.Contains(type.classID))
                    result.Add((type, schemaContext));
            }
        }
        return result is { Count: > 0 };
    }

    internal void ResolveExternalTypeTrees(IEnumerable<SerializedFile> filesBeingRead, Action<AssetDiagnostic> report)
    {
        var store = manager.TypeTreeStore;
        var loaded = manager.SnapshotAssetsFiles();
        bool hasAnySchemas = store.HasAnySchemas;
        foreach (var file in loaded)
        {
            if (file.ExternalTypeTreeCount > 0 || hasAnySchemas)
            {
                file.ResolveExternalTypeTrees(store);
            }
        }
        foreach (var file in filesBeingRead)
        {
            if (file.ExternalTypeTreeCount > 0)
            {
                var message = $"{file.fileName}: {file.ExternalTypeTreeCount} type(s) keep their TypeTree in a separate TypeTree data archive (Unity ExtractTypeTree build). Open that archive together with the bundles to read script fields.";
                logWarning(message);
                var warning = new AssetDiagnostic(
                    AssetDiagnosticCode.TypeTreeMissing,
                    AssetOperationStage.Read,
                    AssetDiagnosticSeverity.Warning,
                    message,
                    FilePath: file.originalPath ?? file.fullName,
                    EngineVersion: string.IsNullOrWhiteSpace(file.unityVersion) ? null : file.unityVersion);
                report(warning);
            }
        }
    }
}
