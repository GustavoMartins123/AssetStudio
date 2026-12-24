#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.Editing;

/// <summary>Access only the entries needed by object writers. Keep all other nodes in the lazy block stream.</summary>
internal static class UnityFsEditEntries
{
    internal static UnityFsRepackResult Repack(string sourcePath, string outputPath,
        Func<BundleFile, IReadOnlyList<UnityFsEntryMutation>> buildMutations, UnityFsCompressionMode? compression = null,
        CancellationToken cancellationToken = default) =>
        BundleRepackDispatcher.RepackBundleStreaming(sourcePath, outputPath,
            bundle => UnityFsBundleRepacker.ConvertToStreamMutations(buildMutations(bundle)),
            compression, cancellationToken: cancellationToken);

    internal static UnityFsRepackResult RepackStreaming(string sourcePath, string outputPath,
        Func<BundleFile, IReadOnlyList<UnityFsStreamEntryMutation>> buildMutations, UnityFsCompressionMode? compression = null,
        bool overwriteOutput = false, CancellationToken cancellationToken = default) =>
        BundleRepackDispatcher.RepackBundleStreaming(sourcePath, outputPath, buildMutations,
            compression, overwriteOutput: overwriteOutput, cancellationToken: cancellationToken);

    internal static BundleFile.Node FindNode(BundleFile bundle, string name)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("Bundle entry name is required.", nameof(name));
        return bundle.DirectoryNodes.SingleOrDefault(n => n.path == name)
            ?? throw new InvalidDataException($"No bundle entry named '{name}'.");
    }

    internal static bool IsSerializedNode(BundleFile bundle, BundleFile.Node node)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(node);
        return bundle.IsLegacyWebOrRawBundle
            ? !IsStreamingResourcePath(node.path)
            : (node.flags & 4) != 0;
    }

    internal static BundleFile.Node SerializedNode(BundleFile bundle, string name)
    {
        var entry = FindNode(bundle, name);
        if (!IsSerializedNode(bundle, entry))
            throw new InvalidDataException($"Bundle entry '{name}' is not marked as serialized.");
        return entry;
    }

    private static bool IsStreamingResourcePath(string path) =>
        path.EndsWith(".resS", StringComparison.OrdinalIgnoreCase)
        || path.EndsWith(".resource", StringComparison.OrdinalIgnoreCase);

    internal static Stream OpenEntryStream(BundleFile bundle, BundleFile.Node node)
    {
        ArgumentNullException.ThrowIfNull(bundle);
        ArgumentNullException.ThrowIfNull(node);
        var blocks = bundle.BlocksStream
            ?? throw new InvalidDataException("UnityFS bundle payload stream is unavailable.");
        return new SubStream(blocks, node.offset, node.size);
    }

    internal static Stream OpenEntryStream(BundleFile bundle, string name) =>
        OpenEntryStream(bundle, FindNode(bundle, name));

    internal static Stream? OpenResourceStream(BundleFile bundle, string resourceName) =>
        FindResource(bundle, resourceName) is { } node ? OpenEntryStream(bundle, node) : null;

    internal static void CopyEntryToStream(BundleFile bundle, BundleFile.Node node, Stream destination,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(destination);
        using var entry = OpenEntryStream(bundle, node);
        StreamCopyHelper.CopyExactPooled(entry, destination, node.size, cancellationToken);
    }

    internal static void CopyEntryToStream(BundleFile bundle, string name, Stream destination,
        CancellationToken cancellationToken = default) =>
        CopyEntryToStream(bundle, FindNode(bundle, name), destination, cancellationToken);

    internal static void ExtractEntryToFile(BundleFile bundle, BundleFile.Node node, string outputFilePath,
        bool overwrite = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(outputFilePath))
            throw new ArgumentException("Output file path is required.", nameof(outputFilePath));
        string fullOutput = Path.GetFullPath(outputFilePath);
        string? dir = Path.GetDirectoryName(fullOutput);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        bool created = false;
        try
        {
            using (var output = new FileStream(
                fullOutput,
                overwrite ? FileMode.Create : FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                UnityFsBundleRepacker.DefaultChunkSize,
                FileOptions.SequentialScan))
            {
                created = true;
                CopyEntryToStream(bundle, node, output, cancellationToken);
                output.Flush();
            }
        }
        catch
        {
            if (created)
            {
                try { if (File.Exists(fullOutput)) File.Delete(fullOutput); } catch { }
            }
            throw;
        }
    }

    internal static string ExtractEntryToTempFile(BundleFile bundle, BundleFile.Node node,
        string? tempDirectory = null, CancellationToken cancellationToken = default)
    {
        string targetDir = string.IsNullOrWhiteSpace(tempDirectory)
            ? AssetStudio.Storage.TempStorageRouter.Default.ResolveTempDirectory(requiredBytes: Math.Max(0L, node.size), requireFreeSpace: node.size > 0)
            : Path.GetFullPath(tempDirectory);
        Directory.CreateDirectory(targetDir);
        string tempPath = Path.Combine(targetDir, $"as-entry-{Guid.NewGuid():N}.tmp");
        ExtractEntryToFile(bundle, node, tempPath, overwrite: false, cancellationToken);
        return tempPath;
    }

    internal static string ExtractEntryToTempFile(BundleFile bundle, string name,
        CancellationToken cancellationToken = default) =>
        ExtractEntryToTempFile(bundle, FindNode(bundle, name), tempDirectory: null, cancellationToken);

    internal static string ExtractEntryToTempFile(BundleFile bundle, string name, string? tempDirectory,
        CancellationToken cancellationToken = default) =>
        ExtractEntryToTempFile(bundle, FindNode(bundle, name), tempDirectory, cancellationToken);

    internal static string? ExtractResourceToTempFile(BundleFile bundle, string resourceName,
        string? tempDirectory = null, CancellationToken cancellationToken = default) =>
        FindResource(bundle, resourceName) is { } node
            ? ExtractEntryToTempFile(bundle, node, tempDirectory, cancellationToken)
            : null;

    internal static byte[] Read(BundleFile bundle, BundleFile.Node node)
    {
        if (node.size > Array.MaxLength)
            throw new NotSupportedException($"UnityFS entry '{node.path}' cannot fit in the byte array required by this editor.");
        var bytes = new byte[checked((int)node.size)];
        using var entry = OpenEntryStream(bundle, node);
        entry.ReadExactly(bytes);
        return bytes;
    }

    internal static BundleFile.Node? FindResource(BundleFile bundle, string resourceName)
    {
        string name = Path.GetFileName(resourceName);
        BundleFile.Node? match = null;
        foreach (var node in bundle.DirectoryNodes)
        {
            if (!string.Equals(Path.GetFileName(node.path), name, StringComparison.OrdinalIgnoreCase))
                continue;
            if ((node.flags & 4) != 0 || match != null)
                throw new InvalidDataException($"Ambiguous or invalid UnityFS resource '{resourceName}'.");
            match = node;
        }
        return match;
    }

    internal static byte[]? ReadResource(BundleFile bundle, string name) =>
        FindResource(bundle, name) is { } node ? Read(bundle, node) : null;
}
