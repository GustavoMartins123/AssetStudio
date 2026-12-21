using System;
using System.IO;
using AssetStudio.Containers;

namespace AssetStudio;

/// <summary>Reads candidate metadata without registering assets or retaining their backing streams.</summary>
internal static class TypeTreeSourceProbe
{
    internal static void Probe(AssetsManager manager, string path, TypeTreeStore store)
    {
        try
        {
            if (!ArchiveContainerReader.TrySplitVirtualPath(path, out var container, out var entryPath))
            {
                using var reader = AssetInputReader.Open(path);
                ReadMetadata(manager, reader, store);
            }
            else if (!HasArchiveHeader(container)
                && ChunkedCatalogVfsRegistry.TryOpenVirtualEntry(path, out var stream, out _))
            {
                using var reader = AssetInputReader.OpenOwned(path, stream);
                ReadMetadata(manager, reader, store);
            }
            else if (ArchiveContainerReader.IsSupportedArchiveExtension(container))
            {
                using var archive = ArchiveContainerReader.Open(container);
                if (archive.TryGetEntry(entryPath, out var entry) && entry != null)
                {
                    using var reader = archive.OpenEntryReader(entry);
                    ReadMetadata(manager, reader, store);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException and not OutOfMemoryException)
        {
            // Candidate sources may have disappeared or be unreadable. Only exact trees
            // registered by SerializedFile can satisfy a pending type.
        }
    }

    // A ZIP-family entry already identifies its physical owner. Probing VFS roots here would
    // enumerate unrelated catalog trees above the package. Custom chunk extensions remain valid.
    private static bool HasArchiveHeader(string container)
    {
        if (!ArchiveContainerReader.IsSupportedArchiveExtension(container))
            return false;

        using var stream = File.Open(container, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        Span<byte> header = stackalloc byte[sizeof(uint)];
        return stream.ReadAtLeast(header, header.Length, throwOnEndOfStream: false) == header.Length
            && ArchiveContainerReader.HasZipMagic(header);
    }

    private static void ReadMetadata(AssetsManager manager, FileReader reader, TypeTreeStore store)
    {
        if (reader.FileType == FileType.AssetsFile)
        {
            _ = new SerializedFile(reader, manager, false, limits: manager.ReaderLimits, typeTreeStore: store);
            return;
        }
        if (reader.FileType != FileType.BundleFile)
            return;

        var directory = manager.EffectiveCacheDirectory;
        using var cacheScope = BundleFile.PushCacheDirectoryScope(directory);
        using var bundle = new BundleFile(
            reader,
            decompressionCache: null,
            allowParallelDecompression: false,
            lowMemoryThresholdOverride: null,
            serializedFilesOnly: true,
            lazyBlockDecompression: true,
            limits: manager.ReaderLimits,
            memoryBudget: null,
            readLargeBundlesInPlace: false,
            cacheDirectoryOverride: directory);
        foreach (var entry in bundle.fileList)
        {
            if (AssetsManager.IsKnownResourceFileName(entry.fileName ?? entry.path))
                continue;

            using var entryReader = AssetInputReader.OpenOwned(entry.path, entry.stream);
            if (entryReader.FileType == FileType.AssetsFile)
                _ = new SerializedFile(entryReader, manager, false, limits: manager.ReaderLimits, typeTreeStore: store);
        }
    }
}
