#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.CLI;

internal static class CliAssetEditing
{
    internal const string EditTextureUsage =
        "edit-texture <input> <path-id> <replacement-image> <new-output-directory> [--entry <serialized-entry>] [--mipmaps] [--streamed|--inline] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string EditMonoBehaviourUsage =
        "edit-monobehaviour <input> <path-id> <new-output-directory> --set <fieldPath=value> [--set ...] [--entry <serialized-entry>] [--type-tree <.tpk|.json|dir>] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string EditMeshUsage =
        "edit-mesh <input> <path-id> <replacement-glb-or-gltf> <new-output-directory> [--mesh-index <n>] [--merge-meshes] [--entry <serialized-entry>] [--streamed [--ress-file <name.resS>]|--inline] [--compression preserve|none|lzma|lz4|lz4hc|zstd] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string UpdateCatalogUsage =
        "update-catalog <catalog.json|catalog.bin> <bundle-file> <new-output-directory> [--bundle-name <name>] [--crc <uint32>]";

    internal static int RunEditTexture(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 4 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
            return CliRunner.InvalidArg(stderr, EditTextureUsage);

        string? entry = null;
        bool generateMipmaps = false;
        bool? writeToStreamed = null;
        UnityFsCompressionMode? compression = null;
        string? catalogPath = null;
        string? bundleName = null;

        for (int i = 4; i < args.Length; i++)
        {
            if (args[i] == "--entry" && i + 1 < args.Length)
            {
                entry = args[++i];
            }
            else if (args[i] == "--mipmaps")
            {
                generateMipmaps = true;
            }
            else if (args[i] == "--streamed")
            {
                writeToStreamed = true;
            }
            else if (args[i] == "--inline")
            {
                writeToStreamed = false;
            }
            else if (args[i] == "--compression" && i + 1 < args.Length)
            {
                if (!CliEditTarget.TryParseCompressionOption(args[++i], out compression))
                    return CliRunner.InvalidArg(stderr, EditTextureUsage);
            }
            else if (args[i] == "--catalog" && i + 1 < args.Length)
            {
                catalogPath = args[++i];
            }
            else if (args[i] == "--bundle-name" && i + 1 < args.Length)
            {
                bundleName = args[++i];
            }
            else
            {
                return CliRunner.InvalidArg(stderr, EditTextureUsage);
            }
        }

        try
        {
            token.ThrowIfCancellationRequested();
            var result = AssetEditUseCases.EditTexture2D(
                CliEditTarget.Create(args[0], args[3], entry, pathId, compression, catalogPath, bundleName),
                Path.GetFullPath(args[2]),
                generateMipmaps,
                writeToStreamed,
                token);

            stdout.WriteLine($"Edited Texture2D PathID {pathId} ({result.Width}x{result.Height}, {result.Format}, mips={result.MipCount}, streamed={result.IsStreamed}) -> {result.EditedFilePath}");
            if (!string.IsNullOrWhiteSpace(result.ReEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {result.ReEncryptedProfileId}");
            }
            if (result.CatalogUpdate is { } catalogResult)
            {
                stdout.WriteLine($"Updated Addressables catalog ({catalogResult.CatalogFormat}): {catalogResult.UpdatedEntryCount} entry(ies), CRC={catalogResult.NewCrc32}, Size={catalogResult.NewBundleSize}.");
            }
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Texture2D edit cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Texture2D edit failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunEditMonoBehaviour(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 5 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
            return CliRunner.InvalidArg(stderr, EditMonoBehaviourUsage);

        string? entry = null;
        string? typeTreePath = null;
        UnityFsCompressionMode? compression = null;
        string? catalogPath = null;
        string? bundleName = null;
        var patches = new List<MonoBehaviourFieldPatch>();

        for (int i = 3; i < args.Length; i++)
        {
            if (args[i] == "--set" && i + 1 < args.Length)
            {
                string kv = args[++i];
                int eq = kv.IndexOf('=');
                if (eq <= 0) return CliRunner.InvalidArg(stderr, EditMonoBehaviourUsage);
                patches.Add(new MonoBehaviourFieldPatch(kv[..eq].Trim(), kv[(eq + 1)..]));
            }
            else if (args[i] == "--entry" && i + 1 < args.Length)
            {
                entry = args[++i];
            }
            else if (args[i] == "--type-tree" && i + 1 < args.Length)
            {
                typeTreePath = args[++i];
            }
            else if (args[i] == "--compression" && i + 1 < args.Length)
            {
                if (!CliEditTarget.TryParseCompressionOption(args[++i], out compression))
                    return CliRunner.InvalidArg(stderr, EditMonoBehaviourUsage);
            }
            else if (args[i] == "--catalog" && i + 1 < args.Length)
            {
                catalogPath = args[++i];
            }
            else if (args[i] == "--bundle-name" && i + 1 < args.Length)
            {
                bundleName = args[++i];
            }
            else
            {
                return CliRunner.InvalidArg(stderr, EditMonoBehaviourUsage);
            }
        }

        if (patches.Count == 0)
            return CliRunner.InvalidArg(stderr, EditMonoBehaviourUsage);

        try
        {
            token.ThrowIfCancellationRequested();
            var result = AssetEditUseCases.EditMonoBehaviour(
                CliEditTarget.Create(args[0], args[2], entry, pathId, compression, catalogPath, bundleName),
                patches,
                externalTypeTreeSchemaPath: typeTreePath,
                cancellationToken: token);

            stdout.WriteLine($"Edited MonoBehaviour PathID {pathId} ({patches.Count} field(s)) -> {result.EditedFilePath}");
            if (!string.IsNullOrWhiteSpace(result.ReEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {result.ReEncryptedProfileId}");
            }
            if (result.CatalogUpdate is { } catalogResult)
            {
                stdout.WriteLine($"Updated Addressables catalog ({catalogResult.CatalogFormat}): {catalogResult.UpdatedEntryCount} entry(ies), CRC={catalogResult.NewCrc32}, Size={catalogResult.NewBundleSize}.");
            }
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("MonoBehaviour edit cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"MonoBehaviour edit failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunEditMesh(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 4 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
            return CliRunner.InvalidArg(stderr, EditMeshUsage);

        int meshIndex = 0;
        bool mergeAllMeshes = false;
        string? resSFileName = null;
        string? entry = null;
        bool? writeToStreamed = null;
        UnityFsCompressionMode? compression = null;
        string? catalogPath = null;
        string? bundleName = null;

        for (int i = 4; i < args.Length; i++)
        {
            if (args[i] == "--mesh-index" && i + 1 < args.Length)
            {
                if (!int.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out meshIndex) || meshIndex < 0)
                    return CliRunner.InvalidArg(stderr, EditMeshUsage);
            }
            else if (args[i] == "--merge-meshes")
            {
                mergeAllMeshes = true;
            }
            else if (args[i].Equals("--ress-file", StringComparison.OrdinalIgnoreCase)
                && resSFileName == null && i + 1 < args.Length)
            {
                resSFileName = args[++i];
                if (string.IsNullOrWhiteSpace(resSFileName))
                    return CliRunner.InvalidArg(stderr, EditMeshUsage);
            }
            else if (args[i] == "--entry" && i + 1 < args.Length)
            {
                entry = args[++i];
            }
            else if (args[i] == "--streamed")
            {
                if (writeToStreamed == false) return CliRunner.InvalidArg(stderr, EditMeshUsage);
                writeToStreamed = true;
            }
            else if (args[i] == "--inline")
            {
                if (writeToStreamed == true) return CliRunner.InvalidArg(stderr, EditMeshUsage);
                writeToStreamed = false;
            }
            else if (args[i] == "--compression" && i + 1 < args.Length)
            {
                if (!CliEditTarget.TryParseCompressionOption(args[++i], out compression))
                    return CliRunner.InvalidArg(stderr, EditMeshUsage);
            }
            else if (args[i] == "--catalog" && i + 1 < args.Length)
            {
                catalogPath = args[++i];
            }
            else if (args[i] == "--bundle-name" && i + 1 < args.Length)
            {
                bundleName = args[++i];
            }
            else
            {
                return CliRunner.InvalidArg(stderr, EditMeshUsage);
            }
        }

        if (resSFileName != null && writeToStreamed == false)
            return CliRunner.InvalidArg(stderr, EditMeshUsage);

        try
        {
            token.ThrowIfCancellationRequested();
            var result = AssetEditUseCases.EditMesh(
                CliEditTarget.Create(args[0], args[3], entry, pathId, compression, catalogPath, bundleName),
                Path.GetFullPath(args[2]),
                meshIndex,
                mergeAllMeshes,
                writeToStreamed,
                token,
                resSFileName);

            stdout.WriteLine($"Edited Mesh PathID {pathId} ({result.VertexCount} verts, {result.TriangleCount} tris, {result.SubMeshCount} submesh(es), streamed={result.IsStreamed}) -> {result.EditedFilePath}");
            if (!string.IsNullOrWhiteSpace(result.ReEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {result.ReEncryptedProfileId}");
            }
            if (result.CatalogUpdate is { } catalogResult)
            {
                stdout.WriteLine($"Updated Addressables catalog ({catalogResult.CatalogFormat}): {catalogResult.UpdatedEntryCount} entry(ies), CRC={catalogResult.NewCrc32}, Size={catalogResult.NewBundleSize}.");
            }
            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Mesh edit cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Mesh edit failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    internal static int RunUpdateCatalog(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 3)
            return CliRunner.InvalidArg(stderr, UpdateCatalogUsage);

        string? bundleName = null;
        uint? explicitCrc = null;
        for (int i = 3; i < args.Length; i++)
        {
            if (args[i] == "--bundle-name" && i + 1 < args.Length)
            {
                bundleName = args[++i];
            }
            else if (args[i] == "--crc" && i + 1 < args.Length)
            {
                if (!uint.TryParse(args[++i], NumberStyles.Integer, CultureInfo.InvariantCulture, out uint parsed))
                    return CliRunner.InvalidArg(stderr, UpdateCatalogUsage);
                explicitCrc = parsed;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, UpdateCatalogUsage);
            }
        }

        try
        {
            token.ThrowIfCancellationRequested();
            string catalogPath = Path.GetFullPath(args[0]);
            string bundlePath = Path.GetFullPath(args[1]);
            string outputDir = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[2]));
            string parent = EditedCopyFiles.PrepareNewOutputDirectory(outputDir);

            string staging = Path.Combine(parent, $".assetstudio-catalog-{Guid.NewGuid():N}");
            string stagedOut = Path.Combine(staging, Path.GetFileName(catalogPath));
            Directory.CreateDirectory(staging);

            bool committed = false;
            AddressablesCatalogUpdateResult result;
            try
            {
                result = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                    catalogPath,
                    bundlePath,
                    stagedOut,
                    bundleNameMatch: bundleName,
                    explicitCrc32: explicitCrc);
                Directory.Move(staging, outputDir);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
                }
            }

            stdout.WriteLine($"Updated Addressables catalog ({result.CatalogFormat}) -> {Path.Combine(outputDir, Path.GetFileName(catalogPath))} ({result.UpdatedEntryCount} entry(ies), CRC={result.NewCrc32}, Size={result.NewBundleSize}).");
            return CliRunner.ExitSuccess;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Catalog update failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }
}

internal static class CliEditTarget
{
    internal static bool TryParseCompressionOption(string? raw, out UnityFsCompressionMode? mode)
    {
        string trimmed = (raw ?? string.Empty).Trim().ToLowerInvariant();
        if (trimmed is "preserve" or "auto" or "source")
        {
            mode = null;
            return true;
        }

        if (trimmed.Length == 0)
        {
            mode = null;
            return false;
        }

        if (UnityFsBundleRepacker.TryParseCompressionMode(trimmed, out UnityFsCompressionMode parsed))
        {
            mode = parsed;
            return true;
        }

        mode = null;
        return false;
    }

    internal static EditedCopyTarget Create(
        string input,
        string output,
        string? entry,
        long pathId,
        UnityFsCompressionMode? compression,
        string? catalogPath,
        string? bundleName,
        string? assetName = null) => new()
        {
            SourceFilePath = Path.GetFullPath(input),
            ExactOutputDirectory = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output)),
            SerializedEntryName = entry,
            PathId = pathId,
            TreatAsBundle = !string.IsNullOrWhiteSpace(entry) ? true : null,
            LoadLocalDecryptionProfiles = true,
            Compression = compression,
            CatalogPath = catalogPath,
            CatalogBundleName = bundleName,
            AlwaysUpdateCatalog = true,
            AssetName = assetName
        };
}
