#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.CLI;

public static partial class CliRunner
{
    private const string ObjectExportUsage = "export-object <input> <mipmaps|exr|tiff|atlas|raw|dump|scene-glb|merge-glb|split-glb|prefab|unitypackage> --file <name or source path> --path-id <id> --output <directory> [--target <file> <id>] [--assemblies <Managed folder>] [--root <file> <id>] [--clip <file> <id>] [--material <file> <id>] [--texture <file> <id>] [--dependency <serialized file>] [--report <json>] [--format text|json] [--json]";

    private const string ExtractBundleUsage = "extract-bundle <input file> --output <directory> [--report <json>] [--format text|json] [--json]";

    private static void PrintObjectExportHelp(TextWriter stdout)
    {
        stdout.WriteLine("AssetStudio.CLI export-object - Export selected serialized object(s) using the shared GUI ObjectExportService");
        stdout.WriteLine("Usage:");
        stdout.WriteLine($"  AssetStudio.CLI {ObjectExportUsage}");
        stdout.WriteLine();
        stdout.WriteLine("Options:");
        stdout.WriteLine("  --file <name or path>          Serialized file containing the primary object");
        stdout.WriteLine("  --path-id <id>                 PathID of the primary object");
        stdout.WriteLine("  --target <file> <id>           Additional primary object(s) to batch export via ExportBatchWithReport (repeatable)");
        stdout.WriteLine("  --output, -o <directory>       Destination output directory (required)");
        stdout.WriteLine("  --assemblies <Managed dir>     Managed assemblies directory (dump mode)");
        stdout.WriteLine("  --root <file> <id>             Additional root GameObject (merge-glb / split-glb)");
        stdout.WriteLine("  --clip <file> <id>             AnimationClip to include (merge-glb / split-glb)");
        stdout.WriteLine("  --material <file> <id>         Additional Material to embed/export (hierarchy modes)");
        stdout.WriteLine("  --texture <file> <id>          Additional Texture2D to embed/export (hierarchy modes)");
        stdout.WriteLine("  --dependency <file>            Additional serialized file dependency (hierarchy modes)");
        stdout.WriteLine("  --report <file.json>           Write standardized ExportReport JSON file");
        stdout.WriteLine("  --format text|json | --json    Write pure ExportReport JSON to stdout (logs routed to stderr)");
        stdout.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 3=partial failure, 130=cancelled.");
    }

    private static void PrintExtractBundleHelp(TextWriter stdout)
    {
        stdout.WriteLine("AssetStudio.CLI extract-bundle - Extract entries from a Unity bundle file via ObjectExportService");
        stdout.WriteLine("Usage:");
        stdout.WriteLine($"  AssetStudio.CLI {ExtractBundleUsage}");
        stdout.WriteLine();
        stdout.WriteLine("Options:");
        stdout.WriteLine("  --output, -o <directory>       Destination output directory (required)");
        stdout.WriteLine("  --report <file.json>           Write standardized ExportReport JSON file");
        stdout.WriteLine("  --format text|json | --json    Write pure ExportReport JSON to stdout (logs routed to stderr)");
        stdout.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 130=cancelled.");
    }

    private static int RunObjectExport(string[] args, TextWriter stdout, TextWriter stderr, bool useCache, CancellationToken token)
    {
        if (args.Length < 2)
            return InvalidArg(stderr, ObjectExportUsage);
        var mode = args[1];
        bool model = ObjectExportService.IsModel(mode);
        bool hierarchy = ObjectExportService.IsHierarchy(mode);
        if (!hierarchy && mode is not ("mipmaps" or "exr" or "tiff" or "atlas" or "raw" or "dump"))
            return InvalidArg(stderr, $"Unknown export mode '{mode}'.");

        string? file = null, output = null, assemblies = null, reportPath = null;
        long? id = null;
        bool jsonStdout = false;
        var extraTargets = new List<(string File, long Id)>();
        var roots = new List<(string File, long Id)>();
        var clips = new List<(string File, long Id)>();
        var materials = new List<(string File, long Id)>();
        var textures = new List<(string File, long Id)>();
        var dependencies = new List<string>();

        for (int i = 2; i < args.Length; i++)
        {
            string option = args[i];
            if (string.Equals(option, "--json", StringComparison.Ordinal))
            {
                jsonStdout = true;
                continue;
            }

            if (!TryReadOptionValue(args, ref i, option, stderr, out var value) || string.IsNullOrWhiteSpace(value))
                return InvalidArg(stderr, $"Expected a value for {option}.");

            switch (option)
            {
                case "--file" when file == null:
                    file = value;
                    break;
                case "--output" when output == null:
                case "-o" when output == null:
                    output = value;
                    break;
                case "--assemblies" when mode == "dump" && assemblies == null:
                    assemblies = value;
                    break;
                case "--report" when reportPath == null:
                    reportPath = value;
                    break;
                case "--format":
                    if (string.Equals(value, "json", StringComparison.OrdinalIgnoreCase))
                        jsonStdout = true;
                    else if (string.Equals(value, "text", StringComparison.OrdinalIgnoreCase))
                        jsonStdout = false;
                    else
                        return InvalidArg(stderr, $"Unsupported --format '{value}'. Supported: text, json.");
                    break;
                case "--path-id" when id == null && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long pathId):
                    id = pathId;
                    break;
                case "--dependency" when hierarchy:
                    dependencies.Add(value);
                    break;
                case "--target":
                case "--material" when hierarchy:
                case "--texture" when hierarchy:
                case "--root" when model:
                case "--clip" when model:
                    if (++i >= args.Length || !long.TryParse(args[i], NumberStyles.Integer, CultureInfo.InvariantCulture, out long otherId))
                        return InvalidArg(stderr, $"Expected {option} <serialized file> <PathID>.");
                    var selections = option switch
                    {
                        "--target" => extraTargets,
                        "--root" => roots,
                        "--clip" => clips,
                        "--material" => materials,
                        _ => textures
                    };
                    selections.Add((value, otherId));
                    break;
                default:
                    return InvalidArg(stderr, $"Invalid or repeated option '{option}' for {mode}.");
            }
        }

        if (output == null || ((file == null || id == null) && extraTargets.Count == 0) || ((file == null) != (id == null)))
            return InvalidArg(stderr, ObjectExportUsage);

        string inputPath = args[0];
        var sw = Stopwatch.StartNew();
        var reportOptions = new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["mode"] = mode
        };
        if (file != null) reportOptions["sourceFile"] = file;
        if (id.HasValue) reportOptions["pathId"] = id.Value.ToString(CultureInfo.InvariantCulture);

        string operation = extraTargets.Count > 0 ? $"ObjectBatchExport:{mode}" : $"ObjectExport:{mode}";

        if (!File.Exists(inputPath) && !Directory.Exists(inputPath))
        {
            sw.Stop();
            var missing = CliExportAutomation.BuildFailureReport(
                operation,
                inputPath,
                output,
                "InputNotFound",
                $"Input path does not exist: '{inputPath}'.",
                sw.ElapsedMilliseconds,
                reportOptions);
            return CliExportAutomation.EmitExportReportAndExit(missing, reportPath, jsonStdout, stdout, stderr);
        }

        try
        {
            token.ThrowIfCancellationRequested();
            using var manager = CreateHeadlessAssetsManager(useCache, inputPath, stderr);
            manager.AutoLoadExternalDependencies = mode != "raw";
            LoadPath(manager, inputPath, token);

            SerializedFile FindFile(string name, long? pathId = null)
            {
                var matches = manager.assetsFileList.Where(f =>
                    MatchesFileFilter(f.fileName, f.originalPath, name)
                    && (!pathId.HasValue || f.ObjectInfoDic.ContainsKey(pathId.Value))).Take(2).ToArray();
                if (matches.Length != 1)
                {
                    var target = pathId.HasValue ? $"'{name}' with PathID {pathId}" : $"'{name}'";
                    throw new InvalidDataException($"Expected one serialized file matching {target}, found {(matches.Length == 0 ? "none" : "multiple")}.");
                }
                return matches[0];
            }

            ExportObjectReference Find((string File, long Id) selection) =>
                new(FindFile(selection.File, selection.Id), selection.Id);

            var exportOptions = new ObjectExportOptions
            {
                Assemblies = assemblies,
                Roots = roots.Select(Find).ToArray(),
                Clips = clips.Select(Find).ToArray(),
                Materials = materials.Select(Find).ToArray(),
                Textures = textures.Select(Find).ToArray(),
                Dependencies = dependencies.Select(name => FindFile(name)).ToArray()
            };

            var primaries = new List<ExportObjectReference>();
            if (file != null && id.HasValue)
            {
                primaries.Add(Find((file, id.Value)));
            }
            for (int i = 0; i < extraTargets.Count; i++)
            {
                primaries.Add(Find(extraTargets[i]));
            }

            bool automationMode = jsonStdout || !string.IsNullOrWhiteSpace(reportPath) || primaries.Count > 1;
            ExportReport report = primaries.Count == 1
                ? (automationMode
                    ? ObjectExportService.ExportWithReport(manager, primaries[0], mode, output, exportOptions, token)
                    : ObjectExportService.Export(manager, primaries[0], mode, output, exportOptions, token))
                : ObjectExportService.ExportBatchWithReport(manager, primaries, mode, output, exportOptions, token);

            sw.Stop();
            var normalized = CliExportAutomation.NormalizeReport(
                report,
                fallbackOperation: operation,
                fallbackInputPath: CliExportAutomation.SafeFullPath(inputPath),
                fallbackOutputDir: CliExportAutomation.SafeFullPath(output),
                extraOptions: reportOptions);

            // Preserve backward-compatible exit code 0 for legacy single-object text invocations when
            // ObjectExportService.Export succeeded with no missing external dependencies (e.g. material fallback warnings).
            // Structured automation (--json / --report), multi-target batch exports, and missing dependencies ALWAYS report Partial as ExitPartialFailure.
            if (!automationMode && normalized.Status == ExportOutcomeStatus.Partial && normalized.MissingDependencies.Count == 0)
            {
                CliExportAutomation.EmitDiagnosticMessagesToStderr(normalized, stderr);
                stdout.WriteLine($"Exported to {Path.GetFullPath(output)}");
                return ExitSuccess;
            }

            return CliExportAutomation.EmitExportReportAndExit(
                normalized,
                reportPath,
                jsonStdout,
                stdout,
                stderr,
                textSuccessLine: $"Exported to {Path.GetFullPath(output)}",
                emitDiagnosticSummaryToStderr: true);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            var cancelled = CliExportAutomation.BuildCancelledReport(
                operation,
                inputPath,
                output,
                $"Object export ({mode}) cancelled.",
                sw.ElapsedMilliseconds,
                options: reportOptions);
            return CliExportAutomation.EmitExportReportAndExit(cancelled, reportPath, jsonStdout, stdout, stderr);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var failed = CliExportAutomation.BuildFailureReport(
                operation,
                inputPath,
                output,
                "ObjectExportError",
                ex.Message,
                sw.ElapsedMilliseconds,
                reportOptions);
            return CliExportAutomation.EmitExportReportAndExit(failed, reportPath, jsonStdout, stdout, stderr);
        }
    }

    private static int RunExtractBundle(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken token)
    {
        if (args.Length < 3)
            return InvalidArg(stderr, ExtractBundleUsage);

        string inputPath = args[0];
        string? output = null;
        string? reportPath = null;
        bool jsonStdout = false;

        for (int i = 1; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                jsonStdout = true;
            }
            else if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
            {
                if (output != null || !TryReadOptionValue(args, ref i, arg, stderr, out output) || string.IsNullOrWhiteSpace(output))
                    return InvalidArg(stderr, ExtractBundleUsage);
            }
            else if (string.Equals(arg, "--report", StringComparison.Ordinal))
            {
                if (reportPath != null || !TryReadOptionValue(args, ref i, arg, stderr, out reportPath) || string.IsNullOrWhiteSpace(reportPath))
                    return InvalidArg(stderr, ExtractBundleUsage);
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string? fmt))
                    return InvalidArg(stderr, ExtractBundleUsage);
                if (string.Equals(fmt, "json", StringComparison.OrdinalIgnoreCase))
                    jsonStdout = true;
                else if (string.Equals(fmt, "text", StringComparison.OrdinalIgnoreCase))
                    jsonStdout = false;
                else
                    return InvalidArg(stderr, $"Unsupported --format '{fmt}'. Supported: text, json.");
            }
            else
            {
                return InvalidArg(stderr, $"Unknown option '{arg}' for 'extract-bundle'.");
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath) || string.IsNullOrWhiteSpace(output))
            return InvalidArg(stderr, ExtractBundleUsage);

        var sw = Stopwatch.StartNew();
        EnsurePendingDecryptionLoaded(inputPath);
        var report = ObjectExportService.ExtractBundleWithReport(inputPath, output, token);
        sw.Stop();
        var normalized = CliExportAutomation.NormalizeReport(
            report,
            fallbackOperation: "BundleExtraction",
            fallbackInputPath: CliExportAutomation.SafeFullPath(inputPath),
            fallbackOutputDir: CliExportAutomation.SafeFullPath(output));

        return CliExportAutomation.EmitExportReportAndExit(
            normalized,
            reportPath,
            jsonStdout,
            stdout,
            stderr,
            textSuccessLine: $"Exported to {Path.GetFullPath(output)}",
            emitDiagnosticSummaryToStderr: true);
    }
}
