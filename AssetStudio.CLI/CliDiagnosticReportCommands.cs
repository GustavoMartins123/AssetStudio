#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using AssetStudio.Diagnostics;
using AssetStudio.Performance;
using AssetStudio.UseCases;

namespace AssetStudio.CLI;

public static class CliDiagnosticReportCommands
{
    public const string CommandName = "diagnostics-report";
    public const string PerfCommandName = "perf-report";
    public const string Usage =
        "diagnostics-report [--input <logFile>] --output <outFile> [--format json|text] [--project-root <dir>] [--include-local-paths] [--include-perf] [--stdout]";
    public const string PerfUsage =
        "perf-report [--output <outFile>] [--format json|text] [--compare <baseline.json>] [--current <current.json>] [--stdout]";

    private enum ReportOutputFormat
    {
        Json = 0,
        Text = 1
    }

    public static bool TryDispatch(
        string command,
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        out int exitCode)
    {
        exitCode = CliRunner.ExitSuccess;
        bool isDiagnostics = string.Equals(command, CommandName, StringComparison.OrdinalIgnoreCase);
        bool isPerf = string.Equals(command, PerfCommandName, StringComparison.OrdinalIgnoreCase);
        if (!isDiagnostics && !isPerf)
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        subArgs ??= Array.Empty<string>();

        if (subArgs.Any(IsHelpToken))
        {
            if (isPerf)
            {
                PrintPerfHelp(stdout);
            }
            else
            {
                PrintHelp(stdout);
            }
            exitCode = CliRunner.ExitSuccess;
            return true;
        }

        exitCode = isPerf
            ? RunPerfReport(subArgs, stdout, stderr, cancellationToken)
            : RunDiagnosticsReport(subArgs, stdout, stderr, cancellationToken);
        return true;
    }

    public static bool TryPrintCommandHelp(string command, TextWriter stdout)
    {
        if (string.Equals(command, CommandName, StringComparison.OrdinalIgnoreCase))
        {
            ArgumentNullException.ThrowIfNull(stdout);
            PrintHelp(stdout);
            return true;
        }

        if (string.Equals(command, PerfCommandName, StringComparison.OrdinalIgnoreCase))
        {
            ArgumentNullException.ThrowIfNull(stdout);
            PrintPerfHelp(stdout);
            return true;
        }

        return false;
    }

    public static void WriteUsageSummary(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteLine($"  AssetStudio.CLI {Usage}");
        writer.WriteLine($"  AssetStudio.CLI {PerfUsage}");
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI diagnostics-report - Generate a sanitized diagnostic or failure report");
        writer.WriteLine("Usage:");
        writer.WriteLine($"  AssetStudio.CLI {Usage}");
        writer.WriteLine("Options:");
        writer.WriteLine("  -i, --input <logFile>     Optional existing crash or error log file to parse and sanitize.");
        writer.WriteLine("  -o, --output <outFile>    Destination file path (required unless --stdout is specified).");
        writer.WriteLine("  --format json|text        Output format (default: json, or text for .txt output files).");
        writer.WriteLine("  --project-root <dir>      Replace matching project paths with <PROJECT_ROOT>/...");
        writer.WriteLine("  --include-local-paths     Opt out of local path/user/machine redaction (still redacts secrets).");
        writer.WriteLine("  --include-perf            Include an aggregated, privacy-safe performance snapshot.");
        writer.WriteLine("  --stdout                  Write the rendered report directly to standard output.");
        writer.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 130=cancelled.");
    }

    private static void PrintPerfHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI perf-report - Capture or compare privacy-safe performance reports");
        writer.WriteLine("Usage:");
        writer.WriteLine($"  AssetStudio.CLI {PerfUsage}");
        writer.WriteLine("Options:");
        writer.WriteLine("  -o, --output <outFile>    Destination file path (required unless --stdout is specified).");
        writer.WriteLine("  --format json|text        Output format (default: json, or text for .txt output files).");
        writer.WriteLine("  --compare <baseline.json> Compare current metrics (or --current) against a baseline report JSON.");
        writer.WriteLine("  --current <current.json>  Optional current report JSON used with --compare.");
        writer.WriteLine("  --stdout                  Write the rendered output directly to standard output.");
        writer.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 130=cancelled.");
    }

    private static int RunDiagnosticsReport(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string? inputLogPath = null;
        string? outputFilePath = null;
        string? projectRoot = null;
        bool includeLocalPaths = false;
        bool includePerf = false;
        bool writeToStdout = false;
        ReportOutputFormat? explicitFormat = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--input", StringComparison.Ordinal) || string.Equals(arg, "-i", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out inputLogPath)
                    || string.IsNullOrWhiteSpace(inputLogPath))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputFilePath)
                    || string.IsNullOrWhiteSpace(outputFilePath))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? rawFormat)
                    || !TryParseFormat(rawFormat!, stderr, out ReportOutputFormat parsedFormat))
                {
                    return CliRunner.ExitInvalidArguments;
                }

                explicitFormat = parsedFormat;
            }
            else if (string.Equals(arg, "--project-root", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--project-root", stderr, out projectRoot)
                    || string.IsNullOrWhiteSpace(projectRoot))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--include-local-paths", StringComparison.Ordinal))
            {
                includeLocalPaths = true;
            }
            else if (string.Equals(arg, "--include-perf", StringComparison.Ordinal))
            {
                includePerf = true;
            }
            else if (string.Equals(arg, "--stdout", StringComparison.Ordinal))
            {
                writeToStdout = true;
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{CommandName}'.");
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{CommandName}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(outputFilePath) && !writeToStdout)
        {
            return CliRunner.InvalidArg(stderr, $"Missing required --output <outFile> option (or --stdout) for '{CommandName}'.");
        }

        if (!string.IsNullOrWhiteSpace(inputLogPath))
        {
            if (!TryValidatePathSyntax(inputLogPath, "input log file", stderr, out string fullInput))
            {
                return CliRunner.ExitInvalidArguments;
            }

            if (!File.Exists(fullInput))
            {
                stderr.WriteLine($"Error: input log file does not exist: '{inputLogPath}'.");
                return CliRunner.ExitRuntimeError;
            }

            inputLogPath = fullInput;
        }

        if (!string.IsNullOrWhiteSpace(outputFilePath))
        {
            if (!TryValidatePathSyntax(outputFilePath, "output file", stderr, out string fullOutput))
            {
                return CliRunner.ExitInvalidArguments;
            }

            if (Directory.Exists(fullOutput))
            {
                return CliRunner.InvalidArg(stderr, $"Output path '{outputFilePath}' points to an existing directory.");
            }

            outputFilePath = fullOutput;
        }

        if (!string.IsNullOrWhiteSpace(projectRoot))
        {
            if (!TryValidatePathSyntax(projectRoot, "project root", stderr, out string fullRoot))
            {
                return CliRunner.ExitInvalidArguments;
            }

            projectRoot = fullRoot;
        }

        ReportOutputFormat format = explicitFormat ?? InferFormatFromOutputPath(outputFilePath);
        bool asJson = format == ReportOutputFormat.Json;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            string appVersion = ExportBuildIdentity.Resolve(typeof(CliDiagnosticReportCommands).Assembly).DisplayVersion;
            DiagnosticSanitizationOptions sanitization = includeLocalPaths
                ? DiagnosticSanitizationOptions.CreateWithLocalPaths(redactSecrets: true, projectRootPath: projectRoot)
                : DiagnosticSanitizationOptions.CreateDefault(projectRootPath: projectRoot);

            PerformanceRegressionReport? performanceMetrics = null;
            if (includePerf)
            {
                var perfUseCases = new PerformanceDiagnosticsUseCases();
                performanceMetrics = perfUseCases.BuildRegressionReport(
                    appVersion,
                    new PerformanceDiagnosticsCaptureContext
                    {
                        IncludeProcessOsProbes = true
                    });
            }

            SanitizedDiagnosticReport report = !string.IsNullOrWhiteSpace(inputLogPath)
                ? DiagnosticReportUseCases.BuildReportFromLogFile(inputLogPath, appVersion, sanitization) with
                {
                    PerformanceMetrics = performanceMetrics
                }
                : DiagnosticReportUseCases.BuildReport(
                    new DiagnosticReportInput
                    {
                        AppVersion = appVersion,
                        PerformanceMetrics = performanceMetrics
                    },
                    sanitization);

            cancellationToken.ThrowIfCancellationRequested();

            DiagnosticReportExportResult? exportResult = null;
            if (!string.IsNullOrWhiteSpace(outputFilePath))
            {
                exportResult = DiagnosticReportUseCases.ExportReportToFile(report, outputFilePath, asJson);
            }

            if (writeToStdout)
            {
                stdout.WriteLine(asJson ? report.ToJson(indented: true) : DiagnosticReportUseCases.FormatPlainText(report));
            }
            else if (exportResult is not null)
            {
                string modeLabel = exportResult.IsSanitized ? "sanitized" : "unsanitized";
                string formatLabel = asJson ? "json" : "text";
                stdout.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Exported {modeLabel} diagnostic report ({formatLabel}, {exportResult.ByteSize} bytes, {exportResult.EntryCount} entries, {exportResult.RedactionCount} redactions) to '{exportResult.OutputPath}'."));
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Diagnostic report generation cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error generating diagnostic report: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    private static int RunPerfReport(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken)
    {
        string? outputFilePath = null;
        string? compareBaselinePath = null;
        string? currentReportPath = null;
        bool writeToStdout = false;
        ReportOutputFormat? explicitFormat = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputFilePath)
                    || string.IsNullOrWhiteSpace(outputFilePath))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--compare", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--compare", stderr, out compareBaselinePath)
                    || string.IsNullOrWhiteSpace(compareBaselinePath))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--current", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--current", stderr, out currentReportPath)
                    || string.IsNullOrWhiteSpace(currentReportPath))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? rawFormat)
                    || !TryParseFormat(rawFormat!, stderr, out ReportOutputFormat parsedFormat))
                {
                    return CliRunner.ExitInvalidArguments;
                }

                explicitFormat = parsedFormat;
            }
            else if (string.Equals(arg, "--stdout", StringComparison.Ordinal))
            {
                writeToStdout = true;
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{PerfCommandName}'.");
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{PerfCommandName}'.");
            }
        }

        if (!string.IsNullOrWhiteSpace(currentReportPath) && string.IsNullOrWhiteSpace(compareBaselinePath))
        {
            return CliRunner.InvalidArg(stderr, $"Option --current requires --compare <baseline.json> for '{PerfCommandName}'.");
        }

        if (string.IsNullOrWhiteSpace(outputFilePath) && !writeToStdout)
        {
            return CliRunner.InvalidArg(stderr, $"Missing required --output <outFile> option (or --stdout) for '{PerfCommandName}'.");
        }

        if (!string.IsNullOrWhiteSpace(outputFilePath))
        {
            if (!TryValidatePathSyntax(outputFilePath, "output file", stderr, out string fullOutput))
            {
                return CliRunner.ExitInvalidArguments;
            }

            if (Directory.Exists(fullOutput))
            {
                return CliRunner.InvalidArg(stderr, $"Output path '{outputFilePath}' points to an existing directory.");
            }

            outputFilePath = fullOutput;
        }

        if (!string.IsNullOrWhiteSpace(compareBaselinePath))
        {
            if (!TryValidatePathSyntax(compareBaselinePath, "baseline report file", stderr, out string fullBaseline))
            {
                return CliRunner.ExitInvalidArguments;
            }

            compareBaselinePath = fullBaseline;
        }

        if (!string.IsNullOrWhiteSpace(currentReportPath))
        {
            if (!TryValidatePathSyntax(currentReportPath, "current report file", stderr, out string fullCurrent))
            {
                return CliRunner.ExitInvalidArguments;
            }

            currentReportPath = fullCurrent;
        }

        ReportOutputFormat format = explicitFormat ?? InferFormatFromOutputPath(outputFilePath);
        bool asJson = format == ReportOutputFormat.Json;

        try
        {
            cancellationToken.ThrowIfCancellationRequested();

            string appVersion = ExportBuildIdentity.Resolve(typeof(CliDiagnosticReportCommands).Assembly).DisplayVersion;
            var perfUseCases = new PerformanceDiagnosticsUseCases();

            if (!string.IsNullOrWhiteSpace(compareBaselinePath))
            {
                if (!PerformanceReportExporter.TryLoadFromFile(compareBaselinePath, out var baseline, out string? baseError)
                    || baseline is null)
                {
                    stderr.WriteLine($"Error loading baseline performance report: {baseError ?? "unknown error"}");
                    return CliRunner.ExitRuntimeError;
                }

                PerformanceRegressionReport current;
                if (!string.IsNullOrWhiteSpace(currentReportPath))
                {
                    if (!PerformanceReportExporter.TryLoadFromFile(currentReportPath, out var loadedCurrent, out string? currError)
                        || loadedCurrent is null)
                    {
                        stderr.WriteLine($"Error loading current performance report: {currError ?? "unknown error"}");
                        return CliRunner.ExitRuntimeError;
                    }

                    current = loadedCurrent;
                }
                else
                {
                    current = perfUseCases.BuildRegressionReport(
                        appVersion,
                        new PerformanceDiagnosticsCaptureContext
                        {
                            IncludeProcessOsProbes = true
                        });
                }

                cancellationToken.ThrowIfCancellationRequested();
                var comparison = perfUseCases.CompareReports(baseline, current);
                string renderedComparison = asJson
                    ? PerformanceReportExporter.ToJson(comparison)
                    : FormatComparisonText(comparison);

                if (!string.IsNullOrWhiteSpace(outputFilePath))
                {
                    WriteTextAtomically(outputFilePath, renderedComparison);
                }

                if (writeToStdout)
                {
                    stdout.WriteLine(renderedComparison);
                }
                else if (!string.IsNullOrWhiteSpace(outputFilePath))
                {
                    stdout.WriteLine(string.Create(
                        CultureInfo.InvariantCulture,
                        $"Exported performance comparison ({(asJson ? "json" : "text")}, {comparison.Deltas.Count} metrics) to '{outputFilePath}'."));
                }

                return CliRunner.ExitSuccess;
            }

            var report = perfUseCases.BuildRegressionReport(
                appVersion,
                new PerformanceDiagnosticsCaptureContext
                {
                    IncludeProcessOsProbes = true
                });

            cancellationToken.ThrowIfCancellationRequested();
            string rendered = asJson
                ? PerformanceReportExporter.ToJson(report)
                : PerformanceReportExporter.FormatPlainTextSummary(report);

            if (!string.IsNullOrWhiteSpace(outputFilePath))
            {
                if (asJson)
                {
                    perfUseCases.ExportRegressionReport(report, outputFilePath);
                }
                else
                {
                    WriteTextAtomically(outputFilePath, rendered);
                }
            }

            if (writeToStdout)
            {
                stdout.WriteLine(rendered);
            }
            else if (!string.IsNullOrWhiteSpace(outputFilePath))
            {
                stdout.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Exported sanitized performance report ({(asJson ? "json" : "text")}) to '{outputFilePath}'."));
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Performance report generation cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error generating performance report: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    private static string FormatComparisonText(PerformanceRegressionComparison comparison)
    {
        var sb = new StringBuilder(1024);
        sb.AppendLine("AssetStudio Performance Comparison");
        sb.Append("Schema Version: ").AppendLine(comparison.SchemaVersion.ToString(CultureInfo.InvariantCulture));
        sb.Append("Baseline (UTC): ").AppendLine(comparison.BaselineGeneratedUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        sb.Append("Current (UTC): ").AppendLine(comparison.CurrentGeneratedUtc.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss 'UTC'", CultureInfo.InvariantCulture));
        sb.AppendLine();

        for (int i = 0; i < comparison.Deltas.Count; i++)
        {
            var d = comparison.Deltas[i];
            sb.Append(d.Metric).Append(": ")
                .Append(d.BaselineValue.ToString("0.###", CultureInfo.InvariantCulture))
                .Append(" -> ")
                .Append(d.CurrentValue.ToString("0.###", CultureInfo.InvariantCulture))
                .Append(" (delta ")
                .Append(d.Delta >= 0 ? "+" : string.Empty)
                .Append(d.Delta.ToString("0.###", CultureInfo.InvariantCulture));
            if (d.DeltaPercent.HasValue)
            {
                sb.Append(", ")
                    .Append(d.DeltaPercent.Value >= 0 ? "+" : string.Empty)
                    .Append(d.DeltaPercent.Value.ToString("0.##", CultureInfo.InvariantCulture))
                    .Append('%');
            }
            sb.AppendLine(")");
        }

        return sb.ToString();
    }

    private static void WriteTextAtomically(string fullOutputPath, string content)
    {
        string? directory = Path.GetDirectoryName(fullOutputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        byte[] payload = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false).GetBytes(content);
        string tempPath = Path.Combine(
            string.IsNullOrEmpty(directory) ? "." : directory,
            $".{Path.GetFileName(fullOutputPath)}.{Guid.NewGuid():N}.tmp");
        try
        {
            using (var fs = new FileStream(tempPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                fs.Write(payload, 0, payload.Length);
                fs.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullOutputPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try
                {
                    File.Delete(tempPath);
                }
                catch
                {
                }
            }
        }
    }

    private static ReportOutputFormat InferFormatFromOutputPath(string? outputFilePath)
    {
        if (!string.IsNullOrWhiteSpace(outputFilePath))
        {
            string ext = Path.GetExtension(outputFilePath);
            if (string.Equals(ext, ".txt", StringComparison.OrdinalIgnoreCase)
                || string.Equals(ext, ".log", StringComparison.OrdinalIgnoreCase))
            {
                return ReportOutputFormat.Text;
            }
        }

        return ReportOutputFormat.Json;
    }

    private static bool TryParseFormat(string raw, TextWriter stderr, out ReportOutputFormat format)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "json":
                format = ReportOutputFormat.Json;
                return true;
            case "text":
            case "txt":
                format = ReportOutputFormat.Text;
                return true;
            default:
                format = ReportOutputFormat.Json;
                stderr.WriteLine($"Error: unsupported format '{raw}'. Supported: json, text.");
                return false;
        }
    }

    private static bool TryValidatePathSyntax(string rawPath, string label, TextWriter stderr, out string fullPath)
    {
        try
        {
            fullPath = Path.GetFullPath(rawPath);
            return true;
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            stderr.WriteLine($"Error: invalid {label} path '{rawPath}': {ex.Message}");
            fullPath = string.Empty;
            return false;
        }
    }

    private static bool IsHelpToken(string arg) =>
        string.Equals(arg, "--help", StringComparison.Ordinal)
        || string.Equals(arg, "-h", StringComparison.Ordinal)
        || string.Equals(arg, "-?", StringComparison.Ordinal);
}
