#nullable enable
using System;
using System.IO;
using System.Threading;

namespace AssetStudio.Editing;

public static class BundleTextAssetEditor
{
    public static void WriteUncompressedCopy(string sourcePath, string serializedFile, long pathId,
        ReadOnlySpan<byte> content, string outputPath) =>
        WriteRepackedCopy(sourcePath, serializedFile, pathId, content, outputPath, UnityFsCompressionMode.None);

    public static void WriteUncompressedCopy(string sourcePath, string serializedFile, long pathId,
        ReadOnlyMemory<byte> content, string outputPath, CancellationToken cancellationToken = default) =>
        WriteRepackedCopy(sourcePath, serializedFile, pathId, content, outputPath, UnityFsCompressionMode.None, cancellationToken);

    public static UnityFsRepackResult WriteRepackedCopy(string sourcePath, string serializedFile, long pathId,
        ReadOnlySpan<byte> content, string outputPath, UnityFsCompressionMode compression)
    {
        return WriteRepackedCopy(sourcePath, serializedFile, pathId, (ReadOnlyMemory<byte>)content.ToArray(), outputPath, (UnityFsCompressionMode?)compression);
    }

    public static UnityFsRepackResult WriteRepackedCopy(string sourcePath, string serializedFile, long pathId,
        ReadOnlySpan<byte> content, string outputPath, UnityFsCompressionMode? compression = null)
    {
        return WriteRepackedCopy(sourcePath, serializedFile, pathId, (ReadOnlyMemory<byte>)content.ToArray(), outputPath, compression);
    }

    public static UnityFsRepackResult WriteRepackedCopy(string sourcePath, string serializedFile, long pathId,
        ReadOnlyMemory<byte> content, string outputPath, UnityFsCompressionMode compression,
        CancellationToken cancellationToken = default)
    {
        return WriteRepackedCopy(sourcePath, serializedFile, pathId, content, outputPath, (UnityFsCompressionMode?)compression, cancellationToken);
    }

    public static UnityFsRepackResult WriteRepackedCopy(string sourcePath, string serializedFile, long pathId,
        ReadOnlyMemory<byte> content, string outputPath, UnityFsCompressionMode? compression = null,
        CancellationToken cancellationToken = default)
    {
        using var input = new ReadOnlyMemoryStream(content);
        return WriteRepackedCopy(sourcePath, serializedFile, pathId, input, outputPath, compression, cancellationToken);
    }

    public static UnityFsRepackResult WriteRepackedCopy(string sourcePath, string serializedFile, long pathId,
        Stream content, string outputPath, UnityFsCompressionMode compression,
        CancellationToken cancellationToken = default)
    {
        return WriteRepackedCopy(sourcePath, serializedFile, pathId, content, outputPath, (UnityFsCompressionMode?)compression, cancellationToken);
    }

    public static UnityFsRepackResult WriteRepackedCopy(string sourcePath, string serializedFile, long pathId,
        Stream content, string outputPath, UnityFsCompressionMode? compression = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var staging = Directory.CreateTempSubdirectory("AssetStudioText-");
        try
        {
            return BundleRepackDispatcher.RepackBundleStreaming(sourcePath, outputPath, bundle =>
            {
                var target = UnityFsEditEntries.SerializedNode(bundle, serializedFile);
                string original = Path.Combine(staging.FullName, "original.assets");
                string edited = Path.Combine(staging.FullName, "edited.assets");
                using (var entry = new SubStream(bundle.BlocksStream!, target.offset, target.size))
                using (var file = new FileStream(original, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                    StreamCopyHelper.CopyPooled(entry, file, cancellationToken);

                TextAssetEditor.WriteEditedCopy(original, pathId, content, edited, cancellationToken);
                return new[] { UnityFsStreamEntryMutation.FromFile(serializedFile, edited) };
            }, compression, cancellationToken: cancellationToken);
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }
    }
}
