#nullable enable
using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Diagnostics;
using AssetStudio.UseCases;

namespace AssetStudio.CLI;

public static class CliDiagnosticReportCommands
{
    public const string CommandName = "diagnostics-report";
    public const string Usage =
        "diagnostics-report [--input <logFile>] --output <outFile> [--format json|text] [--project-root <dir>] [--include-local-paths] [--stdout]";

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
        if (!string.Equals(command, CommandName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        subArgs ??= Array.Empty<string>();

        if (subArgs.Any(IsHelpToken))
        {
            PrintHelp(stdout);
            exitCode = CliRunner.ExitSuccess;
            return true;
        }

        exitCode = RunDiagnosticsReport(subArgs, stdout, stderr, cancellationToken);
        return true;
    }

    public static bool TryPrintCommandHelp(string command, TextWriter stdout)
    {
        if (!string.Equals(command, CommandName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(stdout);
        PrintHelp(stdout);
        return true;
    }

    public static void WriteUsageSummary(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteLine($"  AssetStudio.CLI {Usage}");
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
        writer.WriteLine("  --stdout                  Write the rendered report directly to standard output.");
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

            SanitizedDiagnosticReport report = !string.IsNullOrWhiteSpace(inputLogPath)
                ? DiagnosticReportUseCases.BuildReportFromLogFile(inputLogPath, appVersion, sanitization)
                : DiagnosticReportUseCases.BuildReport(
                    new DiagnosticReportInput
                    {
                        AppVersion = appVersion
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
                stdout.WriteLine(asJson ? report.ToJson(indented: true) : report.ToText());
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
