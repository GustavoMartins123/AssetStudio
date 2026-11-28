#nullable enable
using System;
using System.IO;
using System.Threading;
using AssetStudio.Live2D;

namespace AssetStudio.CLI;

internal static class CliLive2DExport
{
    internal const string Usage = "export-live2d <path> --output <dir> [--report <json>]";

    internal static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        string? inputPath = null;
        string? outputDir = null;
        string? reportPath = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if ((arg == "--output" || arg == "-o") && i + 1 < args.Length)
            {
                outputDir = args[++i];
            }
            else if (arg == "--report" && i + 1 < args.Length)
            {
                reportPath = args[++i];
            }
            else if (!arg.StartsWith("-", StringComparison.Ordinal) && inputPath == null)
            {
                inputPath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, Usage);
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(outputDir))
        {
            return CliRunner.InvalidArg(stderr, Usage);
        }

        try
        {
            token.ThrowIfCancellationRequested();
            string fullInput = Path.GetFullPath(inputPath);
            using var am = new AssetsManager();
            if (Directory.Exists(fullInput))
            {
                am.LoadFolder(fullInput);
            }
            else if (File.Exists(fullInput))
            {
                am.LoadFiles(fullInput);
            }
            else
            {
                stderr.WriteLine($"Input path not found: '{fullInput}'.");
                return CliRunner.ExitRuntimeError;
            }

            var result = Live2DExporter.ExportModels(am.assetsFileList, Path.GetFullPath(outputDir), token);
            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                result.Report.WriteJson(Path.GetFullPath(reportPath));
            }

            stdout.WriteLine($"Live2D export complete: {result.Models.Count} model(s) exported (status: {result.Report.Status}).");
            return result.Report.Status switch
            {
                ExportOutcomeStatus.Completed => CliRunner.ExitSuccess,
                ExportOutcomeStatus.Partial => CliRunner.ExitPartialFailure,
                ExportOutcomeStatus.Cancelled => CliRunner.ExitCancelled,
                _ => CliRunner.ExitRuntimeError
            };
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Live2D export cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Live2D export failed: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }
}
