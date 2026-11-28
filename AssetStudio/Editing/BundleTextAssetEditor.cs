#nullable enable
using System;
using System.IO;
using System.Linq;

namespace AssetStudio.Editing;

public static class BundleTextAssetEditor
{
    /// <summary>Repackages a standalone UnityFS bundle into a new uncompressed bundle. All entry names are exact.</summary>
    public static void WriteUncompressedCopy(string sourcePath, string serializedFile, long pathId,
        ReadOnlySpan<byte> content, string outputPath)
    {
        WriteRepackedCopy(sourcePath, serializedFile, pathId, content, outputPath, UnityFsCompressionMode.None);
    }

    /// <summary>Repackages a standalone UnityFS bundle with one replaced TextAsset using None, LZ4, or LZ4HC compression.</summary>
    public static UnityFsRepackResult WriteRepackedCopy(
        string sourcePath,
        string serializedFile,
        long pathId,
        ReadOnlySpan<byte> content,
        string outputPath,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None)
    {
        byte[] replacementContent = content.ToArray();
        return UnityFsBundleRepacker.RepackBundle(
            sourcePath,
            outputPath,
            (bundle, payload) =>
            {
                var target = bundle.DirectoryNodes.SingleOrDefault(n => n.path == serializedFile)
                    ?? throw new InvalidDataException($"No UnityFS entry named '{serializedFile}'.");
                if ((target.flags & 4) == 0)
                {
                    throw new InvalidDataException("The selected entry is not marked as serialized.");
                }

                int start = checked((int)target.offset);
                int size = checked((int)target.size);
                byte[] replacedSerialized = TextAssetEditor.ReplacePayload(
                    payload.Slice(start, size).ToArray(),
                    pathId,
                    replacementContent);

                return new[] { new UnityFsEntryMutation(serializedFile, replacedSerialized) };
            },
            compression);
    }
}
