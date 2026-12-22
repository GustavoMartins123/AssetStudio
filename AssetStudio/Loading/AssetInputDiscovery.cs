using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Containers;

namespace AssetStudio;

internal static class AssetInputDiscovery
{
    internal static string NormalizeInputPathKey(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        try
        {
            return ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(path);
        }
        catch
        {
            return path;
        }
    }

    internal static string? TryGetPhysicalDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return null;
        }

        try
        {
            string physical = ArchiveContainerReader.TrySplitVirtualPath(path, out string containerPath, out _)
                ? containerPath
                : path;
            return Path.GetDirectoryName(Path.GetFullPath(physical));
        }
        catch
        {
            return null;
        }
    }

    internal static bool IsSameAssetSource(string? left, string? right)
    {
        if (string.IsNullOrEmpty(left) || string.IsNullOrEmpty(right))
        {
            return false;
        }

        try
        {
            return string.Equals(
                ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(left),
                ArchiveContainerReader.NormalizeVirtualOrPhysicalPath(right),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return string.Equals(left, right, StringComparison.OrdinalIgnoreCase);
        }
    }

    internal static bool TryOpenChunkedVfsRoot(
        string rootPath,
        IReadOnlyList<string> discoveredFiles,
        out ChunkedCatalogVfsReader? reader,
        CancellationToken cancellationToken)
    {
        reader = null;
        if (string.IsNullOrWhiteSpace(rootPath) || !Directory.Exists(rootPath))
        {
            return false;
        }

        var profiles = ChunkedCatalogVfsRegistry.GetRegisteredProfiles();
        for (int i = 0; i < profiles.Count; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (profiles[i].Enabled
                && ChunkedCatalogVfsReader.TryOpen(rootPath, profiles[i], discoveredFiles, out reader, cancellationToken))
            {
                return true;
            }
        }

        cancellationToken.ThrowIfCancellationRequested();
        return ChunkedCatalogVfsReader.TryOpen(
            rootPath,
            ChunkedCatalogVfsProfile.CreatePlaintextDefault(),
            discoveredFiles,
            out reader,
            cancellationToken);
    }

    internal static string[] ExpandChunkedVfsFolderFiles(
        string rootPath,
        string[] physicalFiles,
        CancellationToken cancellationToken)
    {
        if (!TryOpenChunkedVfsRoot(rootPath, physicalFiles, out var vfsReader, cancellationToken) || vfsReader == null)
        {
            return physicalFiles;
        }

        using (vfsReader)
        {
            var consumed = vfsReader.ConsumedPhysicalFiles;
            var expanded = new List<string>(physicalFiles.Length + Math.Min(vfsReader.EntryCount, 65536));
            for (int i = 0; i < physicalFiles.Length; i++)
            {
                if (!consumed.Contains(ChunkedCatalogVfsReader.NormalizePathKey(physicalFiles[i])))
                {
                    expanded.Add(physicalFiles[i]);
                }
            }

            var profile = vfsReader.Profile;
            int entryCount = vfsReader.EntryCount;
            for (int i = 0; i < entryCount; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!vfsReader.IsEntryBackedOnDisk(i))
                {
                    continue;
                }

                string relPath = vfsReader.GetRelativePath(i);
                string ext = Path.GetExtension(relPath);
                if (!profile.IsUnityBundleExtension(ext)
                    && !ext.Equals(".assets", StringComparison.OrdinalIgnoreCase)
                    && !ext.Equals(".sharedAssets", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                expanded.Add(vfsReader.GetVirtualPath(i));
            }

            return expanded.ToArray();
        }
    }


    internal static IEnumerable<string> SplitDirectories(IEnumerable<string> paths, bool onlySplitFiles)
    {
        var comparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        return paths
            .Where(f => (!onlySplitFiles || f.EndsWith(".split0", StringComparison.OrdinalIgnoreCase))
                && !ArchiveContainerReader.TrySplitVirtualPath(f, out _, out _))
            .Select(static f => TryGetPhysicalDirectory(f))
            .OfType<string>()
            .Where(static d => d.Length != 0)
            .Distinct(comparer);
    }

    internal static string[] EnumerateFolder(string path, CancellationToken cancellationToken)
        => EnumerateFolder(path, cancellationToken, mergeSplitAssets: false);

    internal static string[] EnumerateFolder(string path, CancellationToken cancellationToken, bool mergeSplitAssets)
    {
        var physical = ImportHelper.GetFilesSafe(path, "*.*", true);
        if (mergeSplitAssets)
        {
            cancellationToken.ThrowIfCancellationRequested();
            ImportHelper.MergeSplitAssetsFromDiscoveredFiles(physical);
        }
        var files = ExpandChunkedVfsFolderFiles(Path.GetFullPath(path), physical, cancellationToken);
        return ImportHelper.ProcessingSplitFiles(files);
    }
}
