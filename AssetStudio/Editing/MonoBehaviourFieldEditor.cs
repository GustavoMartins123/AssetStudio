#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.Editing;

public sealed record MonoBehaviourFieldPatch(string FieldPath, string ValueText);

public sealed record MonoBehaviourEditResult(
    string OutputFilePath,
    long PathId,
    int PatchedFieldCount,
    UnityFsRepackResult? BundleRepackResult = null);

/// <summary>
/// TypeTree-driven verified MonoBehaviour field editor supporting scalar, string, nested struct,
/// and indexed array/vector fields across standalone SerializedFiles (formats 2-3, 5-23, 26, 28)
/// and UnityFS, UnityWeb, and UnityRaw bundles.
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

        var genericPatches = ToGenericPatches(patches);
        TypeTreeFieldPatcher.PatchSingleObjectFile(
            sourcePath,
            outputPath,
            pathId,
            ClassIDType.MonoBehaviour,
            genericPatches,
            externalTypeTree);

        return new MonoBehaviourEditResult(outputPath, pathId, patches.Count);
    }

    public static MonoBehaviourEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        string outputBundlePath,
        UnityFsCompressionMode compression,
        TypeTree? externalTypeTree = null) =>
        WriteBundleEditedCopy(
            sourceBundlePath,
            serializedEntryName,
            pathId,
            patches,
            outputBundlePath,
            (UnityFsCompressionMode?)compression,
            externalTypeTree);

    public static MonoBehaviourEditResult WriteBundleEditedCopy(
        string sourceBundlePath,
        string serializedEntryName,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        string outputBundlePath,
        UnityFsCompressionMode? compression = null,
        TypeTree? externalTypeTree = null)
    {
        ValidatePatches(patches);
        if (string.IsNullOrWhiteSpace(serializedEntryName))
        {
            throw new ArgumentException("Serialized entry name is required.", nameof(serializedEntryName));
        }

        var genericPatches = ToGenericPatches(patches);
        var staging = Directory.CreateTempSubdirectory("AssetStudioMono-");
        try
        {
            var repack = BundleRepackDispatcher.RepackBundleStreaming(
                sourceBundlePath,
                outputBundlePath,
                bundle =>
                {
                    var target = UnityFsEditEntries.SerializedNode(bundle, serializedEntryName);
                    string original = Path.Combine(staging.FullName, "original.assets");
                    string edited = Path.Combine(staging.FullName, "edited.assets");
                    using (var entry = new SubStream(bundle.BlocksStream!, target.offset, target.size))
                    using (var file = new FileStream(original, FileMode.CreateNew, FileAccess.Write, FileShare.None, UnityFsBundleRepacker.DefaultChunkSize, FileOptions.SequentialScan))
                    {
                        StreamCopyHelper.CopyPooled(entry, file);
                    }

                    TypeTreeFieldPatcher.PatchSingleObjectFile(
                        original,
                        edited,
                        pathId,
                        ClassIDType.MonoBehaviour,
                        genericPatches,
                        externalTypeTree);
                    return new[] { UnityFsStreamEntryMutation.FromFile(serializedEntryName, edited) };
                },
                compression);

            return new MonoBehaviourEditResult(outputBundlePath, pathId, patches.Count, repack);
        }
        finally
        {
            try { staging.Delete(recursive: true); } catch { }
        }
    }

    internal static void PatchSerializedFile(
        string sourcePath,
        string outputPath,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        TypeTree? externalTypeTree = null,
        CancellationToken cancellationToken = default)
    {
        ValidatePatches(patches);
        var genericPatches = ToGenericPatches(patches);

        TypeTreeFieldPatcher.PatchSingleObjectFile(
            sourcePath,
            outputPath,
            pathId,
            ClassIDType.MonoBehaviour,
            genericPatches,
            externalTypeTree,
            overwriteOutput: true,
            cancellationToken: cancellationToken);
    }

    internal static byte[] PatchSerializedFileBytes(
        byte[] originalSerializedBytes,
        long pathId,
        IReadOnlyList<MonoBehaviourFieldPatch> patches,
        TypeTree? externalTypeTree = null)
    {
        ValidatePatches(patches);
        var genericPatches = ToGenericPatches(patches);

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

    private static GenericSerializedFieldPatch[] ToGenericPatches(IReadOnlyList<MonoBehaviourFieldPatch> patches) =>
        patches
            .Select(static p => new GenericSerializedFieldPatch(NormalizePath(p.FieldPath), p.ValueText))
            .ToArray();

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
}
