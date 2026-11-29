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
        "edit-texture <input> <path-id> <replacement-image> <new-output-directory> [--entry <serialized-entry>] [--mipmaps] [--streamed|--inline] [--compression none|lz4|lz4hc] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string EditMonoBehaviourUsage =
        "edit-monobehaviour <input> <path-id> <new-output-directory> --set <fieldPath=value> [--set ...] [--entry <serialized-entry>] [--type-tree <.tpk|.json|dir>] [--compression none|lz4|lz4hc] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string EditMeshUsage =
        "edit-mesh <input> <path-id> <replacement-glb-or-gltf> <new-output-directory> [--mesh-index <n>] [--merge-meshes] [--entry <serialized-entry>] [--streamed|--inline] [--compression none|lz4|lz4hc] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal const string UpdateCatalogUsage =
        "update-catalog <catalog.json|catalog.bin> <bundle-file> <new-output-directory> [--bundle-name <name>] [--crc <uint32>]";

    internal static int RunEditTexture(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 4 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
            return CliRunner.InvalidArg(stderr, EditTextureUsage);

        string? entry = null;
        bool generateMipmaps = false;
        bool? writeToStreamed = null;
        var compression = UnityFsCompressionMode.Lz4HC;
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
                if (!UnityFsBundleRepacker.TryParseCompressionMode(args[++i], out compression))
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
            string input = Path.GetFullPath(args[0]);
            string imagePath = Path.GetFullPath(args[2]);
            string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[3]));
            PrepareOutputDirectoryParent(output, out string parent);

            string? reEncryptedProfileId = CliModdingPhase23.PrepareDecryptionAndProbeReEncryptProfile(input, isBundle: !string.IsNullOrWhiteSpace(entry));

            var spec = Texture2DImageLoader.LoadFromImageFile(imagePath, generateMipmaps, writeToStreamed);
            string staging = Path.Combine(parent, $".assetstudio-edit-{Guid.NewGuid():N}");
            string fileName = Path.GetFileName(input);
            string stagedEdited = Path.Combine(staging, fileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(staging);

            bool committed = false;
            Texture2DEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(input, stagedBackup);
                token.ThrowIfCancellationRequested();

                editResult = !string.IsNullOrWhiteSpace(entry)
                    ? Texture2DEditor.WriteBundleEditedCopy(stagedBackup, entry, pathId, spec, stagedEdited, compression)
                    : Texture2DEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (!string.IsNullOrWhiteSpace(catalogPath))
                {
                    string stagedCatalog = Path.Combine(staging, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                        catalogPath,
                        stagedEdited,
                        stagedCatalog,
                        bundleNameMatch: bundleName);
                }

                token.ThrowIfCancellationRequested();
                Directory.Move(staging, output);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(output, fileName);
            CliModdingPhase23.TryRecordCliAssetEdit(
                assetType: "Texture2D",
                assetName: null,
                pathId: pathId,
                inputPath: input,
                outputFilePath: finalEdited,
                backupFilePath: finalEdited + ".bak",
                outputDir: output,
                catalogUpdated: catalogResult != null,
                reEncryptedProfileId: reEncryptedProfileId,
                summary: string.Create(CultureInfo.InvariantCulture, $"{editResult.Width}x{editResult.Height} {editResult.Format}, {editResult.MipCount} mip(s)"));

            stdout.WriteLine($"Edited Texture2D PathID {pathId} ({editResult.Width}x{editResult.Height}, {editResult.Format}, mips={editResult.MipCount}, streamed={editResult.IsStreamed}) -> {finalEdited}");
            if (!string.IsNullOrWhiteSpace(reEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {reEncryptedProfileId}");
            }
            if (catalogResult != null)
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
        var compression = UnityFsCompressionMode.Lz4HC;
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
                if (!UnityFsBundleRepacker.TryParseCompressionMode(args[++i], out compression))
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
            string input = Path.GetFullPath(args[0]);
            string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[2]));
            PrepareOutputDirectoryParent(output, out string parent);

            string? reEncryptedProfileId = CliModdingPhase23.PrepareDecryptionAndProbeReEncryptProfile(input, isBundle: !string.IsNullOrWhiteSpace(entry));

            string staging = Path.Combine(parent, $".assetstudio-edit-{Guid.NewGuid():N}");
            string fileName = Path.GetFileName(input);
            string stagedEdited = Path.Combine(staging, fileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(staging);

            bool committed = false;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(input, stagedBackup);
                token.ThrowIfCancellationRequested();

                TypeTree? externalTree = null;
                if (!string.IsNullOrWhiteSpace(typeTreePath))
                {
                    using var probeManager = new AssetsManager();
                    probeManager.LoadExternalTypeTreeSchema(Path.GetFullPath(typeTreePath));
                    probeManager.LoadFiles(stagedBackup);
                    foreach (var sf in probeManager.assetsFileList)
                    {
                        if (!string.IsNullOrWhiteSpace(entry) && !string.Equals(sf.fileName, entry, StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (sf.ObjectInfoDic.TryGetValue(pathId, out var info) && info.serializedType?.m_Type?.m_Nodes.Count > 0)
                        {
                            externalTree = info.serializedType.m_Type;
                            break;
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(entry))
                {
                    MonoBehaviourFieldEditor.WriteBundleEditedCopy(stagedBackup, entry, pathId, patches, stagedEdited, compression, externalTree);
                }
                else
                {
                    MonoBehaviourFieldEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, patches, stagedEdited, externalTree);
                }

                if (!string.IsNullOrWhiteSpace(catalogPath))
                {
                    string stagedCatalog = Path.Combine(staging, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                        catalogPath,
                        stagedEdited,
                        stagedCatalog,
                        bundleNameMatch: bundleName);
                }

                token.ThrowIfCancellationRequested();
                Directory.Move(staging, output);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(output, fileName);
            CliModdingPhase23.TryRecordCliAssetEdit(
                assetType: "MonoBehaviour",
                assetName: null,
                pathId: pathId,
                inputPath: input,
                outputFilePath: finalEdited,
                backupFilePath: finalEdited + ".bak",
                outputDir: output,
                catalogUpdated: catalogResult != null,
                reEncryptedProfileId: reEncryptedProfileId,
                summary: string.Create(CultureInfo.InvariantCulture, $"{patches.Count} field(s) patched"));

            stdout.WriteLine($"Edited MonoBehaviour PathID {pathId} ({patches.Count} field(s)) -> {finalEdited}");
            if (!string.IsNullOrWhiteSpace(reEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {reEncryptedProfileId}");
            }
            if (catalogResult != null)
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
        string? entry = null;
        bool? writeToStreamed = null;
        var compression = UnityFsCompressionMode.Lz4HC;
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
            else if (args[i] == "--entry" && i + 1 < args.Length)
            {
                entry = args[++i];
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
                if (!UnityFsBundleRepacker.TryParseCompressionMode(args[++i], out compression))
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

        try
        {
            token.ThrowIfCancellationRequested();
            string input = Path.GetFullPath(args[0]);
            string glbPath = Path.GetFullPath(args[2]);
            string output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[3]));
            PrepareOutputDirectoryParent(output, out string parent);

            string? reEncryptedProfileId = CliModdingPhase23.PrepareDecryptionAndProbeReEncryptProfile(input, isBundle: !string.IsNullOrWhiteSpace(entry));

            var spec = GltfMeshImporter.LoadFromFile(glbPath, meshIndex, mergeAllMeshes, writeToStreamed);
            string staging = Path.Combine(parent, $".assetstudio-edit-{Guid.NewGuid():N}");
            string fileName = Path.GetFileName(input);
            string stagedEdited = Path.Combine(staging, fileName);
            string stagedBackup = stagedEdited + ".bak";
            Directory.CreateDirectory(staging);

            bool committed = false;
            MeshEditResult editResult;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                CopyExactBackup(input, stagedBackup);
                token.ThrowIfCancellationRequested();

                editResult = !string.IsNullOrWhiteSpace(entry)
                    ? MeshEditor.WriteBundleEditedCopy(stagedBackup, entry, pathId, spec, stagedEdited, compression)
                    : MeshEditor.WriteStandaloneEditedCopy(stagedBackup, pathId, spec, stagedEdited);

                if (!string.IsNullOrWhiteSpace(catalogPath))
                {
                    string stagedCatalog = Path.Combine(staging, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                        catalogPath,
                        stagedEdited,
                        stagedCatalog,
                        bundleNameMatch: bundleName);
                }

                token.ThrowIfCancellationRequested();
                Directory.Move(staging, output);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    try { if (Directory.Exists(staging)) Directory.Delete(staging, recursive: true); } catch { }
                }
            }

            string finalEdited = Path.Combine(output, fileName);
            CliModdingPhase23.TryRecordCliAssetEdit(
                assetType: "Mesh",
                assetName: null,
                pathId: pathId,
                inputPath: input,
                outputFilePath: finalEdited,
                backupFilePath: finalEdited + ".bak",
                outputDir: output,
                catalogUpdated: catalogResult != null,
                reEncryptedProfileId: reEncryptedProfileId,
                summary: string.Create(CultureInfo.InvariantCulture, $"{editResult.VertexCount:N0} verts, {editResult.TriangleCount:N0} tris, {editResult.SubMeshCount} submesh(es)"));

            stdout.WriteLine($"Edited Mesh PathID {pathId} ({editResult.VertexCount} verts, {editResult.TriangleCount} tris, {editResult.SubMeshCount} submesh(es), streamed={editResult.IsStreamed}) -> {finalEdited}");
            if (!string.IsNullOrWhiteSpace(reEncryptedProfileId))
            {
                stdout.WriteLine($"Re-encrypted with profile: {reEncryptedProfileId}");
            }
            if (catalogResult != null)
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
            PrepareOutputDirectoryParent(outputDir, out string parent);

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

    private static void PrepareOutputDirectoryParent(string output, out string parent)
    {
        if (Directory.Exists(output) || File.Exists(output))
        {
            throw new IOException($"Destination already exists: '{output}'.");
        }
        parent = Path.GetDirectoryName(output) ?? throw new DirectoryNotFoundException("Output parent directory must exist.");
        if (!Directory.Exists(parent))
        {
            throw new DirectoryNotFoundException("Output parent directory must exist.");
        }
    }

    private static void CopyExactBackup(string inputPath, string backupPath)
    {
        using var source = File.Open(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (source.Length > SerializedFileObjectPatcher.DefaultSizeLimit)
        {
            throw new NotSupportedException("Source file exceeds 128 MiB limit.");
        }
        using var copy = new FileStream(backupPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        source.CopyTo(copy);
        copy.Flush(flushToDisk: true);
    }
}
