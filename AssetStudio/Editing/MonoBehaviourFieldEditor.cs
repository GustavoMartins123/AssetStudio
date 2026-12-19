#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace AssetStudio.Editing;

public sealed record MonoBehaviourFieldPatch(string FieldPath, string ValueText);

public sealed record MonoBehaviourEditResult(
    string OutputFilePath,
    long PathId,
    int PatchedFieldCount,
    UnityFsRepackResult? BundleRepackResult = null);

/// <summary>
/// TypeTree-driven verified MonoBehaviour field editor supporting scalar, string, nested struct,
/// and indexed array/vector fields across standalone SerializedFiles (formats 22/23) and UnityFS bundles.
/// </summary>
public static class MonoBehaviourFieldEditor
{
    public static MonoBehaviourEditResult WriteStandaloneEditedCopy(
        string sourcePath,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        string outputPath,
        TypeTree? externalTypeTree = null)
    {
        ValidatePatches(patches);
        sourcePath = Path.GetFullPath(sourcePath);
        outputPath = Path.GetFullPath(outputPath);
        if (File.Exists(outputPath))
        {
            throw new IOException($"Output already exists: '{outputPath}'.");
        }

        byte[] original = ReadBoundedFile(sourcePath);
        byte[] edited = PatchSerializedFileBytes(original, pathId, patches, externalTypeTree);
        TextAssetEditor.WriteNewFile(outputPath, edited);

        return new MonoBehaviourEditResult(outputPath, pathId, patches.Count);
    }

    public static MonoBehaviourEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        string outputBundlePath,
        UnityFsCompressionMode compression = UnityFsCompressionMode.None,
        TypeTree? externalTypeTree = null)
    {
        ValidatePatches(patches);
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            throw new ArgumentException("Serialized entry name is required.", nameof(serializedEntryName));
        }

        var repack = UnityFsBundleRepacker.RepackBundle(
            sourceBundlePath,
            outputBundlePath,
            (bundle, payload) =>
            {
                var target = bundle.DirectoryNodes.SingleOrDefault(n => n.path == serializedEntryName)
                    ?? throw new InvalidDataException($"No UnityFS entry named '{serializedEntryName}'.");
                if ((target.flags & 4) == 0)
                {
                    throw new InvalidDataException("The selected entry is not marked as serialized.");
                }

                byte[] serializedBytes = payload.Slice(checked((int)target.offset), checked((int)target.size)).ToArray();
                byte[] editedSerialized = PatchSerializedFileBytes(serializedBytes, pathId, patches, externalTypeTree);
                return new[] { new UnityFsEntryMutation(serializedEntryName, editedSerialized) };
            },
            compression);

        return new MonoBehaviourEditResult(outputBundlePath, pathId, patches.Count, repack);
    }

    internal static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        TypeTree? externalTypeTree = null)
    {
        ValidatePatches(patches);
        var genericPatches = patches
            .Select(static p => new GenericSerializedFieldPatch(NormalizePath(p.FieldPath), p.ValueText))
            .ToArray();

        return TypeTreeFieldPatcher.PatchSerializedFileBytes(
            originalSerializedBytes,
            pathId,
            ClassIDType.MonoBehaviour,
            genericPatches,
            externalTypeTree);
    }

    /// <summary>
    /// Applies a verified SerializeReference registry edit through the same
    /// MonoBehaviour editing surface used by scalar and structured fields.
    /// </summary>
    public static byte[] PatchManagedReferenceSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        ManagedReferenceEditSpec spec,
        TypeTree? externalTypeTree = null)
    {
        return ManagedReferenceEditor.PatchSerializedFileBytes(
            originalSerializedBytes,
            pathId,
            ClassIDType.MonoBehaviour,
            spec,
            externalTypeTree);
    }

    private static void ValidatePatches(IReadOnlyList<MonoBehaviourFieldPatch> patches)
    {
        if (patches == null || patches.Count == 0)
        {
            throw new ArgumentException("At least one field patch is required.", nameof(patches));
        }

        foreach (var patch in patches)
        {
            if (patch == null || string.IsNullOrWhiteSpace(patch.FieldPath))
            {
                throw new ArgumentException("Every MonoBehaviour field patch must specify a non-empty field path.", nameof(patches));
            }
        }
    }

    private static string NormalizePath(string path) => path.Trim();

    private static byte[] ReadBoundedFile(string path)
    {
        using var fs = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (fs.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB editing limit.");
        }
        byte[] bytes = new byte[checked((int)fs.Length)];
        fs.ReadExactly(bytes);
        return bytes;
    }
}
