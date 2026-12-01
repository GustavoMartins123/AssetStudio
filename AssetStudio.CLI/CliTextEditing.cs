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
            byte[] content;
            using (var replacement = File.Open(args[2], FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                if (replacement.Length > AssetEditUseCases.MaxTextAssetEditBytes)
                {
                    throw new NotSupportedException("Inputs must be at most 128 MiB.");
                }
                content = new byte[checked((int)replacement.Length)];
                replacement.ReadExactly(content);
            }

            var result = AssetEditUseCases.EditTextAsset(
                CliEditTarget.Create(args[0], args[3], entry, pathId, compression, catalogPath, bundleName),
                content,
                token);

            stdout.WriteLine($"Created {result.EditedFilePath} and its .bak backup.");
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
