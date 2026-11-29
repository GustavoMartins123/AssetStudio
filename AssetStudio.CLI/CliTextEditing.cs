#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.CLI;

internal static class CliTextEditing
{
    internal const string Usage = "edit-text <input> <path-id> <replacement-file> <new-output-directory> [--entry <serialized-entry>] [--compression none|lz4|lz4hc] [--catalog <catalog.json|catalog.bin>] [--bundle-name <name>]";

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 4 || !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId))
            return CliRunner.InvalidArg(stderr, Usage);

        string? entry = null;
        var compression = UnityFsCompressionMode.None;
        string? catalogPath = null;
        string? bundleName = null;

        for (int i = 4; i < args.Length; i++)
        {
            if (args[i] == "--entry" && i + 1 < args.Length)
            {
                entry = args[++i];
                if (string.IsNullOrWhiteSpace(entry)) return CliRunner.InvalidArg(stderr, Usage);
            }
            else if (args[i] == "--compression" && i + 1 < args.Length)
            {
                if (!UnityFsBundleRepacker.TryParseCompressionMode(args[++i], out compression))
                    return CliRunner.InvalidArg(stderr, Usage);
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
                return CliRunner.InvalidArg(stderr, Usage);
            }
        }

        try
        {
            token.ThrowIfCancellationRequested();
            var input = Path.GetFullPath(args[0]);
            var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[3]));
            if (Directory.Exists(output) || File.Exists(output)) throw new IOException($"Destination already exists: '{output}'.");
            var parent = Path.GetDirectoryName(output);
            if (parent == null || !Directory.Exists(parent)) throw new DirectoryNotFoundException("Output parent directory must exist.");

            string? reEncryptedProfileId = CliModdingPhase23.PrepareDecryptionAndProbeReEncryptProfile(input, isBundle: entry != null);

            const int limit = 128 * 1024 * 1024;
            using var source = File.Open(input, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var replacement = File.Open(args[2], FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length > limit || replacement.Length > limit) throw new NotSupportedException("Inputs must be at most 128 MiB.");
            var content = new byte[checked((int)replacement.Length)];
            replacement.ReadExactly(content);

            var staging = Path.Combine(parent, $".assetstudio-edit-{Guid.NewGuid():N}");
            var fileName = Path.GetFileName(input);
            var edited = Path.Combine(staging, fileName);
            var backup = edited + ".bak";
            Directory.CreateDirectory(staging);
            bool committed = false;
            AddressablesCatalogUpdateResult? catalogResult = null;
            try
            {
                using (var copy = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    source.CopyTo(copy);
                    copy.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                if (entry != null)
                {
                    var repack = BundleTextAssetEditor.WriteRepackedCopy(backup, entry, pathId, content, edited, compression);
                    if (!string.IsNullOrWhiteSpace(repack.ReEncryptedProfileId))
                    {
                        reEncryptedProfileId = repack.ReEncryptedProfileId;
                    }
                }
                else
                {
                    TextAssetEditor.WriteEditedCopy(backup, pathId, content, edited);
                }

                if (!string.IsNullOrWhiteSpace(catalogPath))
                {
                    string stagedCatalog = Path.Combine(staging, Path.GetFileName(Path.GetFullPath(catalogPath)));
                    catalogResult = AddressablesCatalogUpdater.UpdateCatalogForBundle(
                        catalogPath,
                        edited,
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
                assetType: "TextAsset",
                assetName: null,
                pathId: pathId,
                inputPath: input,
                outputFilePath: finalEdited,
                backupFilePath: finalEdited + ".bak",
                outputDir: output,
                catalogUpdated: catalogResult != null,
                reEncryptedProfileId: reEncryptedProfileId,
                summary: string.Create(CultureInfo.InvariantCulture, $"{content.Length:N0} byte(s)"));

            stdout.WriteLine($"Created {finalEdited} and its .bak backup.");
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
            stderr.WriteLine("Edit cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Edit failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }
}
