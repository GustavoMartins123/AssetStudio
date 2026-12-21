using System;
using System.Collections.Generic;
using System.IO;

namespace AssetStudio;

internal static class TypeTreeProbeCandidates
{
    // The caller removes a class as soon as all its requested hashes are resolved.
    internal static IEnumerable<string> Enumerate(
        AssetIndexArena arena,
        IReadOnlyList<SerializedFile> requestedFiles,
        IReadOnlySet<int> missingClasses,
        Func<AssetHandle, string?>? resolveSourcePath,
        Func<bool> isCurrent)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var file in requestedFiles)
        {
            if (file == null)
                continue;
            if (!string.IsNullOrWhiteSpace(file.originalPath))
                seen.Add(AssetInputDiscovery.NormalizeInputPathKey(file.originalPath));
            if (!string.IsNullOrWhiteSpace(file.fullName))
                seen.Add(AssetInputDiscovery.NormalizeInputPathKey(file.fullName));
        }

        var origins = new HashSet<(int Origin, int Class)>();
        int generation = arena.Generation;
        int count = arena.Count;
        for (int i = 0; i < count && missingClasses.Count > 0; i++)
        {
            if (!arena.TryGetTypeAndOrigin(i, generation, out var type, out var origin))
                yield break;
            int classId = (int)type;
            if (!missingClasses.Contains(classId))
                continue;

            if (!origins.Add((origin.OriginId, classId)))
                continue;

            string? path = origin.OriginalPath;
            if (string.IsNullOrWhiteSpace(path) && resolveSourcePath != null)
            {
                if (!arena.TryMaterializeHandle(i, out var handle) || handle == null
                    || generation != arena.Generation || !isCurrent())
                    yield break;
                path = resolveSourcePath(handle);
            }
            if (string.IsNullOrWhiteSpace(path) || ExternalTypeTreeLoader.IsStandaloneSerializedFilePath(path))
                continue;

            string normalized = AssetInputDiscovery.NormalizeInputPathKey(path);
            if (!string.IsNullOrEmpty(normalized) && seen.Add(normalized) && Exists(normalized))
                yield return normalized;
        }
    }

    private static bool Exists(string path)
    {
        try
        {
            if (ArchiveContainerReader.TrySplitVirtualPath(path, out string containerPath, out _))
            {
                return !string.IsNullOrWhiteSpace(containerPath) && File.Exists(Path.GetFullPath(containerPath));
            }

            return File.Exists(Path.GetFullPath(path));
        }
        catch
        {
            return false;
        }
    }
}
