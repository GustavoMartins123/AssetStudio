using System;
using System.Globalization;
using System.IO;
using System.Threading;
using AssetStudio.Editing;

namespace AssetStudio.CLI;

internal static class CliTextEditing
{
    internal const string Usage = "edit-text <input> <path-id> <replacement-file> <new-output-directory> [--entry <serialized-entry>]";

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length is not (4 or 6) ||
            !long.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId) ||
            (args.Length == 6 && (args[4] != "--entry" || string.IsNullOrWhiteSpace(args[5]))))
            return CliRunner.InvalidArg(stderr, Usage);

        try
        {
            token.ThrowIfCancellationRequested();
            var input = Path.GetFullPath(args[0]);
            var output = Path.TrimEndingDirectorySeparator(Path.GetFullPath(args[3]));
            if (Directory.Exists(output) || File.Exists(output)) throw new IOException($"Destination already exists: '{output}'.");
            var parent = Path.GetDirectoryName(output);
            if (parent == null || !Directory.Exists(parent)) throw new DirectoryNotFoundException("Output parent directory must exist.");
            const int limit = 128 * 1024 * 1024;
            using var source = File.Open(input, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var replacement = File.Open(args[2], FileMode.Open, FileAccess.Read, FileShare.Read);
            if (source.Length > limit || replacement.Length > limit) throw new NotSupportedException("Inputs must be at most 128 MiB.");
            var content = new byte[checked((int)replacement.Length)];
            replacement.ReadExactly(content);

            var staging = Path.Combine(parent, $".assetstudio-edit-{Guid.NewGuid():N}");
            var edited = Path.Combine(staging, Path.GetFileName(input));
            var backup = edited + ".bak";
            Directory.CreateDirectory(staging);
            bool committed = false;
            try
            {
                using (var copy = new FileStream(backup, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    source.CopyTo(copy);
                    copy.Flush(flushToDisk: true);
                }
                token.ThrowIfCancellationRequested();
                if (args.Length == 6)
                    BundleTextAssetEditor.WriteUncompressedCopy(backup, args[5], pathId, content, edited);
                else
                    TextAssetEditor.WriteEditedCopy(backup, pathId, content, edited);
                token.ThrowIfCancellationRequested();
                Directory.Move(staging, output);
                committed = true;
            }
            finally
            {
                if (!committed)
                {
                    File.Delete(edited);
                    File.Delete(backup);
                    Directory.Delete(staging);
                }
            }
            stdout.WriteLine($"Created {Path.Combine(output, Path.GetFileName(input))} and its .bak backup.");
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
