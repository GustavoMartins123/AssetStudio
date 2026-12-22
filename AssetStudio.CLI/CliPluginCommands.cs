#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Extensions;
using AssetStudio.ExternalMiddleware;

namespace AssetStudio.CLI;

public static class CliPluginCommands
{
    private enum OutputFormat
    {
        Text = 0,
        Json = 1,
        Ndjson = 2
    }

    private enum RunCapability
    {
        Decoder = 0,
        Exporter = 1,
        Analyzer = 2,
        Previewer = 3
    }

    private static readonly JsonSerializerOptions PluginJsonOptions = new()
    {
        WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() }
    };

    public static bool TryDispatch(
        string command,
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        out int exitCode)
    {
        exitCode = CliRunner.ExitSuccess;
        if (string.Equals(command, "plugin-worker", StringComparison.OrdinalIgnoreCase))
        {
            ArgumentNullException.ThrowIfNull(stdout);
            ArgumentNullException.ThrowIfNull(stderr);
            exitCode = CliPluginWorkerHost.Run(subArgs ?? Array.Empty<string>(), Console.In, stdout, stderr, cancellationToken);
            return true;
        }

        if (!string.Equals(command, "plugins", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);
        subArgs ??= Array.Empty<string>();

        if (subArgs.Length == 0)
        {
            stderr.WriteLine("Error: missing 'plugins' subcommand. Expected: list, inspect, verify, conformance, enable, disable, run, or invoke.");
            PrintHelp(stderr);
            exitCode = CliRunner.ExitInvalidArguments;
            return true;
        }

        string action = subArgs[0];
        string[] actionArgs = subArgs.Skip(1).ToArray();

        if (IsHelpToken(action) || string.Equals(action, "help", StringComparison.OrdinalIgnoreCase))
        {
            PrintHelp(stdout);
            exitCode = CliRunner.ExitSuccess;
            return true;
        }

        if (actionArgs.Any(IsHelpToken))
        {
            PrintHelp(stdout);
            exitCode = CliRunner.ExitSuccess;
            return true;
        }

        try
        {
            exitCode = action.ToLowerInvariant() switch
            {
                "list" => RunList(actionArgs, stdout, stderr, cancellationToken),
                "inspect" => RunInspect(actionArgs, stdout, stderr, cancellationToken),
                "verify" => RunVerify(actionArgs, stdout, stderr, cancellationToken),
                "conformance" => RunConformance(actionArgs, stdout, stderr, cancellationToken),
                "enable" => RunEnable(actionArgs, stdout, stderr, cancellationToken),
                "disable" => RunDisable(actionArgs, stdout, stderr, cancellationToken),
                "run" => RunExecute(actionArgs, stdout, stderr, cancellationToken),
                "invoke" => RunInvoke(actionArgs, stdout, stderr, cancellationToken),
                _ => InvalidUsage(stderr, $"Unknown 'plugins' subcommand '{action}'. Expected: list, inspect, verify, conformance, enable, disable, run, or invoke.")
            };
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Cancelled.");
            exitCode = CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error: {ex.Message}");
            exitCode = CliRunner.ExitRuntimeError;
        }

        return true;
    }

    public static bool TryPrintCommandHelp(string command, TextWriter stdout)
    {
        if (string.Equals(command, "plugin-worker", StringComparison.OrdinalIgnoreCase))
        {
            ArgumentNullException.ThrowIfNull(stdout);
            CliPluginWorkerHost.PrintHelp(stdout);
            return true;
        }

        if (!string.Equals(command, "plugins", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(stdout);
        PrintHelp(stdout);
        return true;
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI plugins - Manage, verify, and execute local AssetStudio plugins");
        writer.WriteLine("Usage:");
        writer.WriteLine("  AssetStudio.CLI plugins list [--dir <path>] [--config <path>] [--no-integrity] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI plugins inspect <pluginId-or-dir> [--dir <path>] [--config <path>] [--no-integrity] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI plugins verify <pluginDir> [--no-integrity] [--conformance] [--isolated] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI plugins conformance <pluginDir> [--no-integrity] [--isolated] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI plugins enable <pluginId> [--dir <path>] [--config <path>] [--no-integrity] [--trust-in-process] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI plugins disable <pluginId> [--dir <path>] [--config <path>] [--no-integrity] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI plugins run <pluginId> --capability <decoder|exporter|analyzer|previewer> --input <file> [--format-id <id>] [-o|--output <dir>] [--isolated] [--timeout-ms <ms>] [--dir <path>] [--config <path>] [--no-integrity] [--trust-in-process] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI plugins invoke <pluginId> --method <rpc-method> [--payload <json>|--payload-file <file>] [--input <file>] [-o|--output <file-or-dir>] [--isolated] [--timeout-ms <ms>] [--dir <path>] [--config <path>] [--no-integrity] [--trust-in-process] [--format text|json|ndjson]");
        writer.WriteLine("  AssetStudio.CLI plugin-worker --jsonrpc-stdio");
        writer.WriteLine();
        writer.WriteLine("Security note:");
        writer.WriteLine("  TrustedInProcess plugins are never loaded until explicitly consented with --trust-in-process.");
        writer.WriteLine("  Consent is bound to (pluginId, entryAssemblySha256); modifying a DLL invalidates prior consent.");
        writer.WriteLine("  Use --isolated or IsolationMode=IsolatedOutOfProcess to execute plugins inside a separate OS worker process.");
    }

    private static int RunList(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        var dirs = new List<string>();
        string? configPath = null;
        bool noIntegrity = false;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string val)) return CliRunner.ExitInvalidArguments;
                dirs.Add(val);
            }
            else if (arg == "--config")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out configPath)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--no-integrity")
            {
                noIntegrity = true;
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return CliRunner.ExitInvalidArguments;
            }
            else
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'plugins list'.");
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        using PluginRuntimeManager manager = CreateManager(dirs, configPath);
        IReadOnlyList<PluginRuntimeEntry> entries = manager.DiscoverAndLoadAll(requireIntegrityCheck: !noIntegrity);

        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                count = entries.Count,
                discoveryDirectories = manager.GetDiscoveryDirectories(),
                plugins = entries.Select(ToSummaryDto).ToArray(),
                diagnostics = manager.Diagnostics.Snapshot()
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, PluginJsonOptions));
            return CliRunner.ExitSuccess;
        }

        if (format == OutputFormat.Ndjson)
        {
            using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
            for (int i = 0; i < entries.Count; i++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("plugin", ToSummaryDto(entries[i]));
            }
            IReadOnlyList<ExtensionDiagnostic> diags = manager.Diagnostics.Snapshot();
            for (int i = 0; i < diags.Count; i++)
            {
                writer.WriteRecord("diagnostic", diags[i]);
            }
            writer.WriteSummary(
                new
                {
                    count = entries.Count,
                    discoveryDirectories = manager.GetDiscoveryDirectories(),
                    diagnosticCount = diags.Count
                },
                command: "plugins list",
                status: "Completed",
                exitCode: CliRunner.ExitSuccess);
            return CliRunner.ExitSuccess;
        }

        if (entries.Count == 0)
        {
            stdout.WriteLine("No plugins discovered.");
            return CliRunner.ExitSuccess;
        }

        stdout.WriteLine($"Discovered {entries.Count} plugin(s):");
        for (int i = 0; i < entries.Count; i++)
        {
            PluginRuntimeEntry e = entries[i];
            string isolation = e.Manifest?.IsolationMode.ToString() ?? "Legacy";
            string risk = e.RiskReport?.OverallRiskLevel.ToString() ?? "N/A";
            stdout.WriteLine($"  {e.PluginId}  v{e.Version}  [{e.Status}]  origin={e.Origin}  isolation={isolation}  risk={risk}");
            if (e.LastFault is not null)
            {
                stdout.WriteLine($"    fault: [{e.LastFault.Code}] {e.LastFault.Message}");
            }
        }

        return CliRunner.ExitSuccess;
    }

    private static int RunInspect(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? target = null;
        var dirs = new List<string>();
        string? configPath = null;
        bool noIntegrity = false;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string val)) return CliRunner.ExitInvalidArguments;
                dirs.Add(val);
            }
            else if (arg == "--config")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out configPath)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--no-integrity")
            {
                noIntegrity = true;
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'plugins inspect'.");
            }
            else if (target is null)
            {
                target = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'plugins inspect'.");
            }
        }

        if (string.IsNullOrWhiteSpace(target))
        {
            return InvalidUsage(stderr, "Missing required <pluginId-or-dir> argument for 'plugins inspect'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        // If target is a direct package directory containing extension.json, include it in discovery so
        // runtime status, consent state, verification, and risk report are all surfaced together.
        bool isPackageDir = Directory.Exists(target)
            && File.Exists(Path.Combine(Path.GetFullPath(target), ExtensionRegistry.ManifestFileName));
        if (isPackageDir)
        {
            dirs.Add(target);
        }

        using PluginRuntimeManager manager = CreateManager(dirs, configPath);
        IReadOnlyList<PluginRuntimeEntry> entries = manager.DiscoverAndLoadAll(requireIntegrityCheck: !noIntegrity);

        PluginRuntimeEntry? matched = null;
        if (manager.TryGetEntry(target, out PluginRuntimeEntry? byId) && byId is not null)
        {
            matched = byId;
        }
        else if (isPackageDir)
        {
            string normalizedTarget = Path.GetFullPath(target);
            matched = entries.FirstOrDefault(e =>
                !string.IsNullOrWhiteSpace(e.PackageRootDirectory)
                && string.Equals(Path.GetFullPath(e.PackageRootDirectory), normalizedTarget, SafePathValidator.PathComparison));
        }

        if (matched is null)
        {
            stderr.WriteLine($"Error: plugin '{target}' not found.");
            return CliRunner.ExitRuntimeError;
        }

        if (format == OutputFormat.Json)
        {
            stdout.WriteLine(JsonSerializer.Serialize(ToDetailedDto(matched), PluginJsonOptions));
            return CliRunner.ExitSuccess;
        }

        if (format == OutputFormat.Ndjson)
        {
            using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
            writer.WriteRecord("plugin", ToDetailedDto(matched));
            writer.WriteSummary(
                new { pluginId = matched.PluginId, status = matched.Status, isEnabled = matched.IsEnabled },
                command: "plugins inspect",
                status: "Completed",
                exitCode: CliRunner.ExitSuccess);
            return CliRunner.ExitSuccess;
        }

        WriteEntryDetailsText(stdout, matched);
        return CliRunner.ExitSuccess;
    }

    private static int RunVerify(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? packageDir = null;
        bool noIntegrity = false;
        bool runConformance = false;
        bool isolated = false;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--no-integrity")
            {
                noIntegrity = true;
            }
            else if (arg == "--conformance")
            {
                runConformance = true;
            }
            else if (arg == "--isolated")
            {
                isolated = true;
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'plugins verify'.");
            }
            else if (packageDir is null)
            {
                packageDir = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'plugins verify'.");
            }
        }

        if (string.IsNullOrWhiteSpace(packageDir))
        {
            return InvalidUsage(stderr, "Missing required <pluginDir> argument for 'plugins verify'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var manager = new PluginRuntimeManager(
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false);

        PluginPackageVerificationReport report = isolated
            ? manager.VerifyPackageFullConformanceAsync(
                packageDir,
                requireIntegrityCheck: !noIntegrity,
                includeOutOfProcessRoundtrip: true,
                cancellationToken).GetAwaiter().GetResult()
            : manager.VerifyPackageAsync(
                packageDir,
                requireIntegrityCheck: !noIntegrity,
                runConformanceCheck: runConformance,
                cancellationToken).GetAwaiter().GetResult();

        return WriteVerificationReport(report, "plugins verify", stdout, format);
    }

    private static int RunConformance(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? packageDir = null;
        bool noIntegrity = false;
        bool isolated = true;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--no-integrity")
            {
                noIntegrity = true;
            }
            else if (arg == "--isolated")
            {
                isolated = true;
            }
            else if (arg == "--in-process-only")
            {
                isolated = false;
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'plugins conformance'.");
            }
            else if (packageDir is null)
            {
                packageDir = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'plugins conformance'.");
            }
        }

        if (string.IsNullOrWhiteSpace(packageDir))
        {
            return InvalidUsage(stderr, "Missing required <pluginDir> argument for 'plugins conformance'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        using var manager = new PluginRuntimeManager(
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: false,
            includeLegacyDecryptionDirectories: false);

        PluginPackageVerificationReport report = manager
            .VerifyPackageFullConformanceAsync(
                packageDir,
                requireIntegrityCheck: !noIntegrity,
                includeOutOfProcessRoundtrip: isolated,
                cancellationToken)
            .GetAwaiter()
            .GetResult();

        return WriteVerificationReport(report, "plugins conformance", stdout, format);
    }

    private static int WriteVerificationReport(
        PluginPackageVerificationReport report,
        string commandName,
        TextWriter stdout,
        OutputFormat format)
    {
        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                packageRootDirectory = report.PackageRootDirectory,
                isValid = report.IsValid,
                pluginId = report.Manifest?.Id,
                name = report.Manifest?.Name,
                version = report.Manifest?.Version,
                isolationMode = report.Manifest?.IsolationMode,
                isApiCompatible = report.VerificationResult?.IsApiCompatible ?? false,
                isIntegrityValid = report.VerificationResult?.IsIntegrityValid ?? false,
                effectiveSha256 = report.EffectiveSha256,
                riskReport = report.VerificationResult?.RiskReport,
                conformance = report.ConformanceReport is null
                    ? null
                    : new
                    {
                        allPassed = report.ConformanceReport.AllPassed,
                        passedCount = report.ConformanceReport.PassedCount,
                        failedCount = report.ConformanceReport.FailedCount,
                        checks = report.ConformanceReport.Checks
                    },
                diagnostics = report.Diagnostics
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, PluginJsonOptions));
            return report.IsValid ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
        }

        if (format == OutputFormat.Ndjson)
        {
            int verifyExit = report.IsValid ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
            using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
            if (report.ConformanceReport is not null)
            {
                for (int i = 0; i < report.ConformanceReport.Checks.Count; i++)
                {
                    writer.WriteRecord("conformanceCheck", report.ConformanceReport.Checks[i]);
                }
            }
            for (int i = 0; i < report.Diagnostics.Count; i++)
            {
                writer.WriteRecord("diagnostic", report.Diagnostics[i]);
            }
            writer.WriteSummary(
                new
                {
                    packageRootDirectory = report.PackageRootDirectory,
                    isValid = report.IsValid,
                    pluginId = report.Manifest?.Id,
                    isolationMode = report.Manifest?.IsolationMode,
                    isApiCompatible = report.VerificationResult?.IsApiCompatible ?? false,
                    isIntegrityValid = report.VerificationResult?.IsIntegrityValid ?? false,
                    effectiveSha256 = report.EffectiveSha256,
                    diagnosticCount = report.Diagnostics.Count
                },
                command: commandName,
                status: report.IsValid ? "Valid" : "Invalid",
                exitCode: verifyExit);
            return verifyExit;
        }

        stdout.WriteLine($"Package: {report.PackageRootDirectory}");
        stdout.WriteLine($"Valid: {report.IsValid}");
        if (report.Manifest is not null)
        {
            stdout.WriteLine($"Plugin: {report.Manifest.Id} ({report.Manifest.Name}) v{report.Manifest.Version}");
            stdout.WriteLine($"Isolation Mode: {report.Manifest.IsolationMode}");
        }

        if (report.VerificationResult is not null)
        {
            stdout.WriteLine($"API Compatible: {report.VerificationResult.IsApiCompatible}");
            stdout.WriteLine($"Integrity Valid: {report.VerificationResult.IsIntegrityValid}");
            stdout.WriteLine($"Risk: {report.VerificationResult.RiskReport.OverallRiskLevel} ({report.VerificationResult.RiskReport.Summary})");
        }

        if (!string.IsNullOrWhiteSpace(report.EffectiveSha256))
        {
            stdout.WriteLine($"SHA-256: {report.EffectiveSha256}");
        }

        if (report.ConformanceReport is not null)
        {
            stdout.WriteLine($"Conformance: {report.ConformanceReport.PassedCount}/{report.ConformanceReport.Checks.Count} passed");
            for (int i = 0; i < report.ConformanceReport.Checks.Count; i++)
            {
                ExtensionConformanceCheckResult chk = report.ConformanceReport.Checks[i];
                stdout.WriteLine($"  [{(chk.Passed ? "PASS" : "FAIL")}] {chk.CheckName}: {chk.Detail}");
            }
        }

        for (int i = 0; i < report.Diagnostics.Count; i++)
        {
            ExtensionDiagnostic diag = report.Diagnostics[i];
            stdout.WriteLine($"  [{diag.Severity}] {diag.Code}: {diag.Message}");
        }

        return report.IsValid ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
    }

    private static int RunEnable(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? pluginId = null;
        var dirs = new List<string>();
        string? configPath = null;
        bool noIntegrity = false;
        bool trustInProcess = false;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string val)) return CliRunner.ExitInvalidArguments;
                dirs.Add(val);
            }
            else if (arg == "--config")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out configPath)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--no-integrity")
            {
                noIntegrity = true;
            }
            else if (arg == "--trust-in-process")
            {
                trustInProcess = true;
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'plugins enable'.");
            }
            else if (pluginId is null)
            {
                pluginId = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'plugins enable'.");
            }
        }

        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return InvalidUsage(stderr, "Missing required <pluginId> argument for 'plugins enable'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        using PluginRuntimeManager manager = CreateManager(dirs, configPath);
        manager.DiscoverAndLoadAll(requireIntegrityCheck: !noIntegrity);
        PluginOperationResult op = manager.EnablePlugin(
            pluginId,
            grantInProcessConsent: trustInProcess,
            requireIntegrityCheck: !noIntegrity);

        return WriteOperationResult(op, stdout, stderr, format);
    }

    private static int RunDisable(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? pluginId = null;
        var dirs = new List<string>();
        string? configPath = null;
        bool noIntegrity = false;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string val)) return CliRunner.ExitInvalidArguments;
                dirs.Add(val);
            }
            else if (arg == "--config")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out configPath)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--no-integrity")
            {
                noIntegrity = true;
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'plugins disable'.");
            }
            else if (pluginId is null)
            {
                pluginId = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'plugins disable'.");
            }
        }

        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return InvalidUsage(stderr, "Missing required <pluginId> argument for 'plugins disable'.");
        }

        cancellationToken.ThrowIfCancellationRequested();

        using PluginRuntimeManager manager = CreateManager(dirs, configPath);
        manager.DiscoverAndLoadAll(requireIntegrityCheck: !noIntegrity);
        PluginOperationResult op = manager.DisablePlugin(pluginId);

        return WriteOperationResult(op, stdout, stderr, format);
    }

    private static int RunExecute(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? pluginId = null;
        string? capabilityRaw = null;
        string? inputFile = null;
        string? formatId = null;
        string? outputDir = null;
        var dirs = new List<string>();
        string? configPath = null;
        bool noIntegrity = false;
        bool trustInProcess = false;
        bool isolated = false;
        int? timeoutMs = null;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--capability")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out capabilityRaw)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--input" || arg == "-i")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out inputFile)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--format-id")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out formatId)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--output" || arg == "-o")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out outputDir)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--timeout-ms")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string rawTimeout)
                    || !int.TryParse(rawTimeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedTimeout)
                    || parsedTimeout <= 0)
                {
                    return InvalidUsage(stderr, "Option --timeout-ms requires a positive integer value in milliseconds.");
                }
                timeoutMs = parsedTimeout;
            }
            else if (arg == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string val)) return CliRunner.ExitInvalidArguments;
                dirs.Add(val);
            }
            else if (arg == "--config")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out configPath)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--no-integrity")
            {
                noIntegrity = true;
            }
            else if (arg == "--trust-in-process")
            {
                trustInProcess = true;
            }
            else if (arg == "--isolated")
            {
                isolated = true;
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'plugins run'.");
            }
            else if (pluginId is null)
            {
                pluginId = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'plugins run'.");
            }
        }

        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return InvalidUsage(stderr, "Missing required <pluginId> argument for 'plugins run'.");
        }

        if (!TryParseRunCapability(capabilityRaw, out RunCapability capability))
        {
            return InvalidUsage(stderr, "Missing or invalid --capability. Supported: decoder, exporter, analyzer, previewer.");
        }

        if (string.IsNullOrWhiteSpace(inputFile))
        {
            return InvalidUsage(stderr, "Missing required --input <file> argument for 'plugins run'.");
        }

        if (capability == RunCapability.Exporter && string.IsNullOrWhiteSpace(outputDir))
        {
            return InvalidUsage(stderr, "Option -o|--output <dir> is required when running --capability exporter.");
        }

        string fullInputPath = Path.GetFullPath(inputFile);
        if (!File.Exists(fullInputPath))
        {
            stderr.WriteLine($"Error: input file '{fullInputPath}' does not exist.");
            return CliRunner.ExitRuntimeError;
        }

        cancellationToken.ThrowIfCancellationRequested();

        using PluginRuntimeManager manager = CreateManager(dirs, configPath);
        manager.DiscoverAndLoadAll(requireIntegrityCheck: !noIntegrity);

        if (!manager.TryGetEntry(pluginId, out PluginRuntimeEntry? entry) || entry is null)
        {
            stderr.WriteLine($"Error: plugin '{pluginId}' was not found.");
            return CliRunner.ExitRuntimeError;
        }

        if (trustInProcess && entry.Status is PluginRuntimeStatus.AwaitingConsent or PluginRuntimeStatus.Disabled)
        {
            PluginOperationResult enableRes = manager.EnablePlugin(
                pluginId,
                grantInProcessConsent: true,
                requireIntegrityCheck: !noIntegrity);
            if (!enableRes.Success || enableRes.Entry is null)
            {
                return WriteOperationResult(enableRes, stdout, stderr, format);
            }

            entry = enableRes.Entry;
        }

        bool isOutOfProcessReady = entry.Status == PluginRuntimeStatus.OutOfProcessReady;
        bool canRun = entry.Status == PluginRuntimeStatus.Loaded || isOutOfProcessReady;
        if (!canRun)
        {
            string message = entry.Status == PluginRuntimeStatus.AwaitingConsent
                ? $"Plugin '{pluginId}' is awaiting explicit in-process consent. Re-run with --trust-in-process or run 'plugins enable {pluginId} --trust-in-process'."
                : $"Plugin '{pluginId}' cannot be executed because its status is {entry.Status}.";
            var failedOp = new PluginOperationResult(false, pluginId, entry.Status, message, entry);
            return WriteOperationResult(failedOp, stdout, stderr, format);
        }

        byte[] inputBytes = File.ReadAllBytes(fullInputPath);
        using OwnedBufferLease inputLease = OwnedBufferLease.CopyFrom(inputBytes);

        string resolvedFormatId = ResolveFormatId(entry, capability, formatId);
        string fileName = Path.GetFileName(fullInputPath);
        var descriptor = new ExtensionAssetDescriptor(
            AssetId: fileName,
            Name: fileName,
            AssetKind: "File",
            FormatId: resolvedFormatId,
            ByteLength: inputBytes.Length);

        var opContext = new ExtensionOperationContext(
            cancellationToken: cancellationToken,
            budget: new ExtensionResourceBudget
            {
                Timeout = timeoutMs.HasValue ? TimeSpan.FromMilliseconds(timeoutMs.Value) : ExtensionResourceBudget.Default.Timeout,
                ScopedOutputRoot = string.IsNullOrWhiteSpace(outputDir) ? null : Path.GetFullPath(outputDir)
            });

        bool forceIsolated = isolated || isOutOfProcessReady;
        return capability switch
        {
            RunCapability.Decoder => ExecuteDecoder(manager, pluginId, entry, descriptor, inputLease, outputDir, opContext, forceIsolated, stdout, stderr, format),
            RunCapability.Exporter => ExecuteExporter(manager, pluginId, entry, descriptor, resolvedFormatId, inputLease, outputDir!, opContext, forceIsolated, stdout, stderr, format),
            RunCapability.Analyzer => ExecuteAnalyzer(manager, pluginId, entry, descriptor, inputLease, opContext, forceIsolated, stdout, stderr, format),
            RunCapability.Previewer => ExecutePreviewer(manager, pluginId, entry, descriptor, inputLease, outputDir, opContext, forceIsolated, stdout, stderr, format),
            _ => CliRunner.ExitInvalidArguments
        };
    }

    private static int RunInvoke(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
    {
        string? pluginId = null;
        string? method = null;
        string? payloadInline = null;
        string? payloadFile = null;
        string? inputFile = null;
        string? outputTarget = null;
        var dirs = new List<string>();
        string? configPath = null;
        bool noIntegrity = false;
        bool trustInProcess = false;
        bool isolated = false;
        int? timeoutMs = null;
        OutputFormat format = OutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg == "--method")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out method)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--payload")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out payloadInline)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--payload-file")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out payloadFile)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--input" || arg == "-i")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out inputFile)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--output" || arg == "-o")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out outputTarget)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--timeout-ms")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string rawTimeout)
                    || !int.TryParse(rawTimeout, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsedTimeout)
                    || parsedTimeout <= 0)
                {
                    return InvalidUsage(stderr, "Option --timeout-ms requires a positive integer value in milliseconds.");
                }
                timeoutMs = parsedTimeout;
            }
            else if (arg == "--dir")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out string val)) return CliRunner.ExitInvalidArguments;
                dirs.Add(val);
            }
            else if (arg == "--config")
            {
                if (!TryReadOptionValue(args, ref i, arg, stderr, out configPath)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg == "--no-integrity")
            {
                noIntegrity = true;
            }
            else if (arg == "--trust-in-process")
            {
                trustInProcess = true;
            }
            else if (arg == "--isolated")
            {
                isolated = true;
            }
            else if (arg == "--format")
            {
                if (!TryReadFormat(args, ref i, stderr, out format)) return CliRunner.ExitInvalidArguments;
            }
            else if (arg.StartsWith('-'))
            {
                return InvalidUsage(stderr, $"Unknown option '{arg}' for 'plugins invoke'.");
            }
            else if (pluginId is null)
            {
                pluginId = arg;
            }
            else
            {
                return InvalidUsage(stderr, $"Unexpected positional argument '{arg}' for 'plugins invoke'.");
            }
        }

        if (string.IsNullOrWhiteSpace(pluginId))
        {
            return InvalidUsage(stderr, "Missing required <pluginId> argument for 'plugins invoke'.");
        }

        if (string.IsNullOrWhiteSpace(method))
        {
            return InvalidUsage(stderr, "Missing required --method <rpc-method> argument for 'plugins invoke'.");
        }

        string payloadJson = "{}";
        if (!string.IsNullOrWhiteSpace(payloadFile))
        {
            string fullPayloadFile = Path.GetFullPath(payloadFile);
            if (!File.Exists(fullPayloadFile))
            {
                stderr.WriteLine($"Error: payload file '{fullPayloadFile}' does not exist.");
                return CliRunner.ExitRuntimeError;
            }

            payloadJson = File.ReadAllText(fullPayloadFile, System.Text.Encoding.UTF8);
        }
        else if (!string.IsNullOrWhiteSpace(payloadInline))
        {
            payloadJson = payloadInline;
        }

        string? fullInputFile = null;
        if (!string.IsNullOrWhiteSpace(inputFile))
        {
            fullInputFile = Path.GetFullPath(inputFile);
            if (!File.Exists(fullInputFile))
            {
                stderr.WriteLine($"Error: input file '{fullInputFile}' does not exist.");
                return CliRunner.ExitRuntimeError;
            }
        }

        string? fullOutputFile = string.IsNullOrWhiteSpace(outputTarget) ? null : Path.GetFullPath(outputTarget);
        string? scopedOutputRoot = null;
        if (!string.IsNullOrWhiteSpace(fullOutputFile))
        {
            scopedOutputRoot = Directory.Exists(fullOutputFile)
                ? fullOutputFile
                : Path.GetDirectoryName(fullOutputFile);
        }

        cancellationToken.ThrowIfCancellationRequested();

        using PluginRuntimeManager manager = CreateManager(dirs, configPath);
        manager.DiscoverAndLoadAll(requireIntegrityCheck: !noIntegrity);

        if (!manager.TryGetEntry(pluginId, out PluginRuntimeEntry? entry) || entry is null)
        {
            stderr.WriteLine($"Error: plugin '{pluginId}' was not found.");
            return CliRunner.ExitRuntimeError;
        }

        if (trustInProcess && entry.Status is PluginRuntimeStatus.AwaitingConsent or PluginRuntimeStatus.Disabled)
        {
            PluginOperationResult enableRes = manager.EnablePlugin(
                pluginId,
                grantInProcessConsent: true,
                requireIntegrityCheck: !noIntegrity);
            if (!enableRes.Success || enableRes.Entry is null)
            {
                return WriteOperationResult(enableRes, stdout, stderr, format);
            }

            entry = enableRes.Entry;
        }

        if (!isolated && entry.Status != PluginRuntimeStatus.OutOfProcessReady && entry.Status != PluginRuntimeStatus.Loaded)
        {
            var failedOp = new PluginOperationResult(false, pluginId, entry.Status, $"Plugin '{pluginId}' is not active (status: {entry.Status}).", entry);
            return WriteOperationResult(failedOp, stdout, stderr, format);
        }

        var opContext = new ExtensionOperationContext(
            cancellationToken: cancellationToken,
            budget: new ExtensionResourceBudget
            {
                Timeout = timeoutMs.HasValue ? TimeSpan.FromMilliseconds(timeoutMs.Value) : ExtensionResourceBudget.Default.Timeout,
                ScopedOutputRoot = scopedOutputRoot
            });

        bool allowInProcManifestInWorker = isolated || entry.Manifest?.IsolationMode == ExtensionIsolationMode.TrustedInProcess;
        OutOfProcessInvocationResponse response = manager
            .InvokeOutOfProcessAsync(
                pluginId,
                method,
                payloadJson,
                opContext,
                inputPayloadFilePath: fullInputFile,
                outputPayloadFilePath: fullOutputFile is not null && !Directory.Exists(fullOutputFile) ? fullOutputFile : null,
                allowInProcessManifestInIsolatedWorker: allowInProcManifestInWorker)
            .GetAwaiter()
            .GetResult();

        bool isSuccess = response.Status is ExtensionOperationStatus.Succeeded or ExtensionOperationStatus.SucceededWithWarnings;
        PluginInvocationTelemetry telemetry = CaptureTelemetry(manager, pluginId, method, entry, response.Status, response.Diagnostics);
        int exitCode = MapOperationExitCode(response.Status, isSuccess);

        if (format == OutputFormat.Json)
        {
            object? parsedResult = null;
            if (!string.IsNullOrWhiteSpace(response.PayloadJson))
            {
                try
                {
                    using var doc = JsonDocument.Parse(response.PayloadJson);
                    parsedResult = doc.RootElement.Clone();
                }
                catch
                {
                    parsedResult = response.PayloadJson;
                }
            }

            var payload = new
            {
                pluginId,
                method,
                isolated = true,
                isolationMode = telemetry.IsolationMode,
                elapsedMs = telemetry.ElapsedMs,
                status = response.Status,
                errorCode = telemetry.ErrorCode,
                isSuccess,
                exitCode = response.ExitCode,
                wasTerminatedForTimeout = response.WasTerminatedForTimeout,
                outputPayloadFile = response.OutputPayloadFilePath,
                outputPayloadLength = response.OutputPayloadLength,
                result = parsedResult,
                diagnostics = response.Diagnostics,
                errorMessage = response.ErrorMessage,
                telemetry
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, PluginJsonOptions));
        }
        else if (format == OutputFormat.Ndjson)
        {
            EmitRunNdjson(
                stdout,
                telemetry,
                exitCode,
                isSuccess,
                response.ErrorMessage,
                response.Diagnostics,
                new
                {
                    pluginId,
                    method,
                    isolated = true,
                    exitCode = response.ExitCode,
                    wasTerminatedForTimeout = response.WasTerminatedForTimeout,
                    outputPayloadFile = response.OutputPayloadFilePath,
                    outputPayloadLength = response.OutputPayloadLength,
                    payloadJson = response.PayloadJson
                });
        }
        else
        {
            stdout.WriteLine($"Plugin: {pluginId} ({method}, isolated)");
            stdout.WriteLine($"Status: {response.Status} ({telemetry.ElapsedMs} ms)");
            if (isSuccess)
            {
                if (!string.IsNullOrWhiteSpace(response.OutputPayloadFilePath))
                {
                    stdout.WriteLine($"Output File: {response.OutputPayloadFilePath} ({response.OutputPayloadLength} bytes)");
                }
                if (!string.IsNullOrWhiteSpace(response.PayloadJson))
                {
                    stdout.WriteLine(response.PayloadJson);
                }
            }
            else if (!string.IsNullOrWhiteSpace(response.ErrorMessage))
            {
                stderr.WriteLine($"Error [{telemetry.ErrorCode ?? "EXT_FAILED"}]: {response.ErrorMessage}");
            }
        }

        return exitCode;
    }

    private static int ExecuteDecoder(
        PluginRuntimeManager manager,
        string pluginId,
        PluginRuntimeEntry entry,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease inputLease,
        string? outputDir,
        ExtensionOperationContext context,
        bool forceIsolated,
        TextWriter stdout,
        TextWriter stderr,
        OutputFormat format)
    {
        ExtensionResult<ExtensionDecodedAsset> result = manager
            .InvokeDecoderAsync(pluginId, asset, inputLease, context, forceIsolated)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        using ExtensionDecodedAsset? decoded = result.Value;
        string? outputPath = null;
        string? sha256 = null;
        int byteLength = 0;

        if (result.IsSuccess && decoded is not null)
        {
            byteLength = decoded.DecodedPayload.Length;
            sha256 = ExtensionPackageVerifier.ComputeBytesSha256Hex(decoded.DecodedPayload.Span);

            if (!string.IsNullOrWhiteSpace(outputDir))
            {
                string fullOutDir = Path.GetFullPath(outputDir);
                Directory.CreateDirectory(fullOutDir);
                string targetFile = $"{Path.GetFileNameWithoutExtension(asset.Name)}.decoded.bin";
                if (!SafePathValidator.TryResolveSafeOutputPath(fullOutDir, targetFile, out string resolvedOutPath, out string? pathErr))
                {
                    stderr.WriteLine($"Error: unsafe decoder output path: {pathErr}");
                    return CliRunner.ExitRuntimeError;
                }

                File.WriteAllBytes(resolvedOutPath, decoded.DecodedPayload.Span.ToArray());
                outputPath = resolvedOutPath;
            }
        }

        PluginInvocationTelemetry telemetry = CaptureTelemetry(manager, pluginId, "decoder", entry, result.Status, result.Diagnostics);
        int exitCode = MapOperationExitCode(result.Status, result.IsSuccess);

        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                pluginId,
                capability = "decoder",
                isolationMode = telemetry.IsolationMode,
                elapsedMs = telemetry.ElapsedMs,
                status = result.Status,
                errorCode = telemetry.ErrorCode,
                isSuccess = result.IsSuccess,
                decodedFormatId = decoded?.DecodedFormatId,
                byteLength,
                sha256,
                outputPath,
                attributes = decoded?.Attributes,
                warnings = result.Warnings,
                diagnostics = result.Diagnostics,
                errorMessage = result.ErrorMessage,
                telemetry
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, PluginJsonOptions));
        }
        else if (format == OutputFormat.Ndjson)
        {
            EmitRunNdjson(
                stdout,
                telemetry,
                exitCode,
                result.IsSuccess,
                result.ErrorMessage,
                result.Diagnostics,
                new
                {
                    pluginId,
                    capability = "decoder",
                    decodedFormatId = decoded?.DecodedFormatId,
                    byteLength,
                    sha256,
                    outputPath,
                    attributes = decoded?.Attributes,
                    warnings = result.Warnings
                });
        }
        else
        {
            stdout.WriteLine($"Plugin: {pluginId} (decoder)");
            stdout.WriteLine($"Status: {result.Status} ({telemetry.ElapsedMs} ms)");
            if (result.IsSuccess && decoded is not null)
            {
                stdout.WriteLine($"Decoded Format: {decoded.DecodedFormatId}");
                stdout.WriteLine($"Byte Length: {byteLength}");
                stdout.WriteLine($"SHA-256: {sha256}");
                if (!string.IsNullOrWhiteSpace(outputPath))
                {
                    stdout.WriteLine($"Output File: {outputPath}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                stderr.WriteLine($"Error [{telemetry.ErrorCode ?? "EXT_FAILED"}]: {result.ErrorMessage}");
            }
        }

        return exitCode;
    }

    private static int ExecuteExporter(
        PluginRuntimeManager manager,
        string pluginId,
        PluginRuntimeEntry entry,
        ExtensionAssetDescriptor asset,
        string targetFormatId,
        OwnedBufferLease inputLease,
        string outputDir,
        ExtensionOperationContext context,
        bool forceIsolated,
        TextWriter stdout,
        TextWriter stderr,
        OutputFormat format)
    {
        string suggestedName = Path.GetFileNameWithoutExtension(asset.Name);
        if (string.IsNullOrWhiteSpace(suggestedName))
        {
            suggestedName = asset.Name;
        }

        var request = new ExtensionExportRequest(asset, targetFormatId, inputLease, suggestedName);
        ExtensionResult<PluginExportWriteResult> result = manager
            .InvokeExporterAsync(pluginId, request, Path.GetFullPath(outputDir), context, relativeDestinationPath: null, forceIsolatedOutOfProcess: forceIsolated)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        PluginInvocationTelemetry telemetry = CaptureTelemetry(manager, pluginId, "exporter", entry, result.Status, result.Diagnostics);
        int exitCode = MapOperationExitCode(result.Status, result.IsSuccess);

        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                pluginId,
                capability = "exporter",
                isolationMode = telemetry.IsolationMode,
                elapsedMs = telemetry.ElapsedMs,
                status = result.Status,
                errorCode = telemetry.ErrorCode,
                isSuccess = result.IsSuccess,
                outputPath = result.Value?.OutputPath,
                relativeFileName = result.Value?.RelativeFileName,
                mimeType = result.Value?.MimeType,
                bytesWritten = result.Value?.BytesWritten ?? 0,
                warnings = result.Warnings,
                diagnostics = result.Diagnostics,
                errorMessage = result.ErrorMessage,
                telemetry
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, PluginJsonOptions));
        }
        else if (format == OutputFormat.Ndjson)
        {
            EmitRunNdjson(
                stdout,
                telemetry,
                exitCode,
                result.IsSuccess,
                result.ErrorMessage,
                result.Diagnostics,
                new
                {
                    pluginId,
                    capability = "exporter",
                    outputPath = result.Value?.OutputPath,
                    relativeFileName = result.Value?.RelativeFileName,
                    mimeType = result.Value?.MimeType,
                    bytesWritten = result.Value?.BytesWritten ?? 0,
                    warnings = result.Warnings
                });
        }
        else
        {
            stdout.WriteLine($"Plugin: {pluginId} (exporter)");
            stdout.WriteLine($"Status: {result.Status} ({telemetry.ElapsedMs} ms)");
            if (result.IsSuccess && result.Value is not null)
            {
                stdout.WriteLine($"Output File: {result.Value.OutputPath}");
                stdout.WriteLine($"MIME Type: {result.Value.MimeType}");
                stdout.WriteLine($"Bytes Written: {result.Value.BytesWritten}");
            }
            else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                stderr.WriteLine($"Error [{telemetry.ErrorCode ?? "EXT_FAILED"}]: {result.ErrorMessage}");
            }
        }

        return exitCode;
    }

    private static int ExecuteAnalyzer(
        PluginRuntimeManager manager,
        string pluginId,
        PluginRuntimeEntry entry,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease inputLease,
        ExtensionOperationContext context,
        bool forceIsolated,
        TextWriter stdout,
        TextWriter stderr,
        OutputFormat format)
    {
        ExtensionResult<ExtensionAnalysisReport> result = manager
            .InvokeAnalyzerAsync(pluginId, asset, inputLease, context, forceIsolated)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        PluginInvocationTelemetry telemetry = CaptureTelemetry(manager, pluginId, "analyzer", entry, result.Status, result.Diagnostics);
        int exitCode = MapOperationExitCode(result.Status, result.IsSuccess);

        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                pluginId,
                capability = "analyzer",
                isolationMode = telemetry.IsolationMode,
                elapsedMs = telemetry.ElapsedMs,
                status = result.Status,
                errorCode = telemetry.ErrorCode,
                isSuccess = result.IsSuccess,
                report = result.Value,
                warnings = result.Warnings,
                diagnostics = result.Diagnostics,
                errorMessage = result.ErrorMessage,
                telemetry
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, PluginJsonOptions));
        }
        else if (format == OutputFormat.Ndjson)
        {
            EmitRunNdjson(
                stdout,
                telemetry,
                exitCode,
                result.IsSuccess,
                result.ErrorMessage,
                result.Diagnostics,
                new
                {
                    pluginId,
                    capability = "analyzer",
                    report = result.Value,
                    warnings = result.Warnings
                });
        }
        else
        {
            stdout.WriteLine($"Plugin: {pluginId} (analyzer)");
            stdout.WriteLine($"Status: {result.Status} ({telemetry.ElapsedMs} ms)");
            if (result.IsSuccess && result.Value is not null)
            {
                stdout.WriteLine($"Summary: {result.Value.Summary}");
                for (int i = 0; i < result.Value.Findings.Count; i++)
                {
                    ExtensionAnalysisFinding finding = result.Value.Findings[i];
                    stdout.WriteLine($"  [{finding.Severity}] {finding.RuleId}: {finding.Message}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                stderr.WriteLine($"Error [{telemetry.ErrorCode ?? "EXT_FAILED"}]: {result.ErrorMessage}");
            }
        }

        return exitCode;
    }

    private static int ExecutePreviewer(
        PluginRuntimeManager manager,
        string pluginId,
        PluginRuntimeEntry entry,
        ExtensionAssetDescriptor asset,
        OwnedBufferLease inputLease,
        string? outputDir,
        ExtensionOperationContext context,
        bool forceIsolated,
        TextWriter stdout,
        TextWriter stderr,
        OutputFormat format)
    {
        ExtensionResult<ExtensionPreviewFrame> result = manager
            .InvokePreviewerAsync(pluginId, asset, inputLease, context, forceIsolated)
            .AsTask()
            .GetAwaiter()
            .GetResult();

        using ExtensionPreviewFrame? frame = result.Value;
        string? outputPath = null;
        string? sha256 = null;
        int byteLength = 0;

        if (result.IsSuccess && frame is not null)
        {
            byteLength = frame.Payload.Length;
            sha256 = ExtensionPackageVerifier.ComputeBytesSha256Hex(frame.Payload.Span);

            if (!string.IsNullOrWhiteSpace(outputDir))
            {
                string fullOutDir = Path.GetFullPath(outputDir);
                Directory.CreateDirectory(fullOutDir);
                string targetFile = $"{Path.GetFileNameWithoutExtension(asset.Name)}.preview.bin";
                if (!SafePathValidator.TryResolveSafeOutputPath(fullOutDir, targetFile, out string resolvedOutPath, out string? pathErr))
                {
                    stderr.WriteLine($"Error: unsafe preview output path: {pathErr}");
                    return CliRunner.ExitRuntimeError;
                }

                File.WriteAllBytes(resolvedOutPath, frame.Payload.Span.ToArray());
                outputPath = resolvedOutPath;
            }
        }

        PluginInvocationTelemetry telemetry = CaptureTelemetry(manager, pluginId, "previewer", entry, result.Status, result.Diagnostics);
        int exitCode = MapOperationExitCode(result.Status, result.IsSuccess);

        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                pluginId,
                capability = "previewer",
                isolationMode = telemetry.IsolationMode,
                elapsedMs = telemetry.ElapsedMs,
                status = result.Status,
                errorCode = telemetry.ErrorCode,
                isSuccess = result.IsSuccess,
                mediaType = frame?.MediaType,
                width = frame?.Width ?? 0,
                height = frame?.Height ?? 0,
                byteLength,
                sha256,
                outputPath,
                warnings = result.Warnings,
                diagnostics = result.Diagnostics,
                errorMessage = result.ErrorMessage,
                telemetry
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, PluginJsonOptions));
        }
        else if (format == OutputFormat.Ndjson)
        {
            EmitRunNdjson(
                stdout,
                telemetry,
                exitCode,
                result.IsSuccess,
                result.ErrorMessage,
                result.Diagnostics,
                new
                {
                    pluginId,
                    capability = "previewer",
                    mediaType = frame?.MediaType,
                    width = frame?.Width ?? 0,
                    height = frame?.Height ?? 0,
                    byteLength,
                    sha256,
                    outputPath,
                    warnings = result.Warnings
                });
        }
        else
        {
            stdout.WriteLine($"Plugin: {pluginId} (previewer)");
            stdout.WriteLine($"Status: {result.Status} ({telemetry.ElapsedMs} ms)");
            if (result.IsSuccess && frame is not null)
            {
                stdout.WriteLine($"Media Type: {frame.MediaType}");
                stdout.WriteLine($"Dimensions: {frame.Width}x{frame.Height}");
                stdout.WriteLine($"Byte Length: {byteLength}");
                stdout.WriteLine($"SHA-256: {sha256}");
                if (!string.IsNullOrWhiteSpace(outputPath))
                {
                    stdout.WriteLine($"Output File: {outputPath}");
                }
            }
            else if (!string.IsNullOrWhiteSpace(result.ErrorMessage))
            {
                stderr.WriteLine($"Error [{telemetry.ErrorCode ?? "EXT_FAILED"}]: {result.ErrorMessage}");
            }
        }

        return exitCode;
    }

    private static PluginInvocationTelemetry CaptureTelemetry(
        PluginRuntimeManager manager,
        string pluginId,
        string capability,
        PluginRuntimeEntry entry,
        ExtensionOperationStatus status,
        IReadOnlyList<ExtensionDiagnostic> diagnostics)
    {
        if (manager.LastInvocationTelemetry is { } recorded
            && string.Equals(recorded.PluginId, pluginId, StringComparison.OrdinalIgnoreCase)
            && string.Equals(recorded.Capability, capability, StringComparison.OrdinalIgnoreCase))
        {
            return recorded;
        }

        string isolationMode = entry.Manifest?.IsolationMode.ToString() ?? "Legacy";
        string? errorCode = PluginRuntimeManager.ResolveErrorCode(status, diagnostics);
        return new PluginInvocationTelemetry(pluginId, capability, isolationMode, 0, status, errorCode, DateTimeOffset.UtcNow);
    }

    private static void EmitRunNdjson(
        TextWriter stdout,
        PluginInvocationTelemetry telemetry,
        int exitCode,
        bool isSuccess,
        string? errorMessage,
        IReadOnlyList<ExtensionDiagnostic> diagnostics,
        object resultPayload)
    {
        using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
        writer.WriteRecord("result", resultPayload);
        writer.WriteRecord("telemetry", telemetry);
        for (int i = 0; i < diagnostics.Count; i++)
        {
            writer.WriteRecord("diagnostic", diagnostics[i]);
        }
        writer.WriteSummary(
            new
            {
                pluginId = telemetry.PluginId,
                capability = telemetry.Capability,
                isolationMode = telemetry.IsolationMode,
                elapsedMs = telemetry.ElapsedMs,
                status = telemetry.Status,
                errorCode = telemetry.ErrorCode,
                isSuccess,
                errorMessage
            },
            command: "plugins run",
            status: telemetry.Status.ToString(),
            exitCode: exitCode);
    }

    private static int WriteOperationResult(
        PluginOperationResult op,
        TextWriter stdout,
        TextWriter stderr,
        OutputFormat format)
    {
        if (format == OutputFormat.Json)
        {
            var payload = new
            {
                success = op.Success,
                pluginId = op.PluginId,
                status = op.Status,
                message = op.Message,
                plugin = op.Entry is null ? null : ToDetailedDto(op.Entry),
                diagnostics = op.Diagnostics ?? Array.Empty<ExtensionDiagnostic>()
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, PluginJsonOptions));
            return op.Success ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
        }

        if (format == OutputFormat.Ndjson)
        {
            int opExit = op.Success ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
            using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
            if (op.Entry is not null)
            {
                writer.WriteRecord("plugin", ToDetailedDto(op.Entry));
            }
            if (op.Diagnostics is not null)
            {
                for (int i = 0; i < op.Diagnostics.Count; i++)
                {
                    writer.WriteRecord("diagnostic", op.Diagnostics[i]);
                }
            }
            writer.WriteSummary(
                new
                {
                    success = op.Success,
                    pluginId = op.PluginId,
                    status = op.Status,
                    message = op.Message
                },
                command: "plugins",
                status: op.Status?.ToString() ?? (op.Success ? "Completed" : "Failed"),
                exitCode: opExit);
            return opExit;
        }

        if (op.Success)
        {
            stdout.WriteLine($"{op.Message} (status: {op.Status})");
            if (op.Entry is not null && op.Entry.RegisteredProviderIds.Count > 0)
            {
                stdout.WriteLine($"  Decryption providers: {string.Join(", ", op.Entry.RegisteredProviderIds)}");
            }

            if (op.Entry is not null && op.Entry.RegisteredVariantAdapterIds.Count > 0)
            {
                stdout.WriteLine($"  Variant adapters: {string.Join(", ", op.Entry.RegisteredVariantAdapterIds)}");
            }

            if (op.Entry is not null && op.Entry.RegisteredMiddlewareModuleIds.Count > 0)
            {
                stdout.WriteLine($"  Middleware modules: {string.Join(", ", op.Entry.RegisteredMiddlewareModuleIds)}");
            }

            return CliRunner.ExitSuccess;
        }

        stderr.WriteLine($"Error: {op.Message}");
        if (op.Entry?.RiskReport is not null && op.Status == PluginRuntimeStatus.AwaitingConsent)
        {
            stderr.WriteLine($"Risk: {op.Entry.RiskReport.OverallRiskLevel} - {op.Entry.RiskReport.Summary}");
            for (int i = 0; i < op.Entry.RiskReport.Items.Count; i++)
            {
                ExtensionPermissionRiskItem item = op.Entry.RiskReport.Items[i];
                stderr.WriteLine($"  - [{item.RiskLevel}] {item.Permission}: {item.UserSummary}");
            }
        }

        return CliRunner.ExitRuntimeError;
    }

    private static void WriteEntryDetailsText(TextWriter stdout, PluginRuntimeEntry entry)
    {
        stdout.WriteLine($"Plugin ID: {entry.PluginId}");
        stdout.WriteLine($"Name: {entry.Name}");
        stdout.WriteLine($"Version: {entry.Version}");
        stdout.WriteLine($"Origin: {entry.Origin}");
        stdout.WriteLine($"Status: {entry.Status}");
        stdout.WriteLine($"Enabled: {entry.IsEnabled}");
        if (entry.Manifest is not null)
        {
            stdout.WriteLine($"Isolation Mode: {entry.Manifest.IsolationMode}");
            stdout.WriteLine($"Entry Assembly: {entry.Manifest.EntryAssembly}");
            stdout.WriteLine($"Entry Type: {entry.Manifest.EntryType}");
            stdout.WriteLine($"Publisher: {entry.Manifest.Publisher}");
            stdout.WriteLine($"License: {entry.Manifest.LicenseSpdx}");
            stdout.WriteLine($"In-Process Consent: {entry.HasInProcessConsent}");
        }

        if (!string.IsNullOrWhiteSpace(entry.PackageRootDirectory))
        {
            stdout.WriteLine($"Package Root: {entry.PackageRootDirectory}");
        }

        if (!string.IsNullOrWhiteSpace(entry.EffectiveSha256))
        {
            stdout.WriteLine($"SHA-256: {entry.EffectiveSha256}");
        }

        if (entry.RiskReport is not null)
        {
            stdout.WriteLine($"Risk Level: {entry.RiskReport.OverallRiskLevel} ({entry.RiskReport.Summary})");
            for (int i = 0; i < entry.RiskReport.Items.Count; i++)
            {
                ExtensionPermissionRiskItem item = entry.RiskReport.Items[i];
                stdout.WriteLine($"  - [{item.RiskLevel}] {item.Permission}: {item.UserSummary}");
            }
        }

        if (entry.Capabilities.Count > 0)
        {
            stdout.WriteLine("Capabilities:");
            for (int i = 0; i < entry.Capabilities.Count; i++)
            {
                ExtensionCapabilityDescriptor cap = entry.Capabilities[i];
                stdout.WriteLine($"  - {cap.CapabilityKind} (formats: {string.Join(", ", cap.FormatIds)}, priority: {cap.Priority})");
            }
        }

        if (entry.RegisteredProviderIds.Count > 0)
        {
            stdout.WriteLine($"Registered Decryption Providers: {string.Join(", ", entry.RegisteredProviderIds)}");
        }

        if (entry.RegisteredVariantAdapterIds.Count > 0)
        {
            stdout.WriteLine($"Registered Variant Adapters: {string.Join(", ", entry.RegisteredVariantAdapterIds)}");
        }

        if (entry.RegisteredMiddlewareModuleIds.Count > 0)
        {
            stdout.WriteLine($"Registered Middleware Modules: {string.Join(", ", entry.RegisteredMiddlewareModuleIds)}");
        }

        if (entry.LastFault is not null)
        {
            stdout.WriteLine($"Last Fault: [{entry.LastFault.Code}] {entry.LastFault.Message}");
        }
    }

    internal sealed record CliPluginCapabilitySummaryDto(
        ExtensionCapabilityKind Kind,
        IReadOnlyList<string> FormatIds,
        int Priority);

    internal sealed record CliPluginSummaryDto(
        string PluginId,
        string Name,
        string Version,
        PluginOrigin Origin,
        PluginRuntimeStatus Status,
        bool IsEnabled,
        bool HasInProcessConsent,
        ExtensionIsolationMode? IsolationMode,
        ExtensionRiskLevel? RiskLevel,
        IReadOnlyList<CliPluginCapabilitySummaryDto> Capabilities,
        IReadOnlyList<string> RegisteredProviderIds,
        IReadOnlyList<string> RegisteredVariantAdapterIds,
        IReadOnlyList<string> RegisteredMiddlewareModuleIds,
        string? PackageRootDirectory,
        string? EffectiveSha256,
        ExtensionDiagnostic? LastFault);

    internal sealed record CliPluginDetailedDto(
        string PluginId,
        string Name,
        string Version,
        PluginOrigin Origin,
        PluginRuntimeStatus Status,
        bool IsEnabled,
        bool HasInProcessConsent,
        ExtensionManifest? Manifest,
        ExtensionPermissionRiskReport? RiskReport,
        ExtensionPackageVerificationResult? VerificationResult,
        IReadOnlyList<ExtensionCapabilityDescriptor> Capabilities,
        IReadOnlyList<string> RegisteredProviderIds,
        IReadOnlyList<string> RegisteredVariantAdapterIds,
        IReadOnlyList<string> RegisteredMiddlewareModuleIds,
        ExtensionDiagnostic? LastFault,
        string? PackageRootDirectory,
        string? EntryAssemblyPath,
        string? EffectiveSha256);

    private static CliPluginSummaryDto ToSummaryDto(PluginRuntimeEntry entry)
    {
        return new CliPluginSummaryDto(
            entry.PluginId,
            entry.Name,
            entry.Version,
            entry.Origin,
            entry.Status,
            entry.IsEnabled,
            entry.HasInProcessConsent,
            entry.Manifest?.IsolationMode,
            entry.RiskReport?.OverallRiskLevel,
            entry.Capabilities.Select(static c => new CliPluginCapabilitySummaryDto(
                c.CapabilityKind,
                c.FormatIds,
                c.Priority)).ToArray(),
            entry.RegisteredProviderIds,
            entry.RegisteredVariantAdapterIds,
            entry.RegisteredMiddlewareModuleIds,
            entry.PackageRootDirectory,
            entry.EffectiveSha256,
            entry.LastFault);
    }

    private static CliPluginDetailedDto ToDetailedDto(PluginRuntimeEntry entry)
    {
        return new CliPluginDetailedDto(
            entry.PluginId,
            entry.Name,
            entry.Version,
            entry.Origin,
            entry.Status,
            entry.IsEnabled,
            entry.HasInProcessConsent,
            entry.Manifest,
            entry.RiskReport,
            entry.VerificationResult,
            entry.Capabilities,
            entry.RegisteredProviderIds,
            entry.RegisteredVariantAdapterIds,
            entry.RegisteredMiddlewareModuleIds,
            entry.LastFault,
            entry.PackageRootDirectory,
            entry.EntryAssemblyPath,
            entry.EffectiveSha256);
    }

    private static PluginRuntimeManager CreateManager(List<string> explicitDirs, string? configPath)
    {
        bool useDefaults = explicitDirs.Count == 0;
        return new PluginRuntimeManager(
            configurationPath: configPath,
            middlewareRegistry: ExternalMiddlewareRegistry.CreateEmpty(),
            includeDefaultDirectories: useDefaults,
            includeLegacyDecryptionDirectories: useDefaults,
            transientPluginDirectories: explicitDirs);
    }

    private static string ResolveFormatId(PluginRuntimeEntry entry, RunCapability capability, string? explicitFormatId)
    {
        if (!string.IsNullOrWhiteSpace(explicitFormatId))
        {
            return explicitFormatId.Trim();
        }

        ExtensionCapabilityKind targetKind = capability switch
        {
            RunCapability.Decoder => ExtensionCapabilityKind.AssetDecoder,
            RunCapability.Exporter => ExtensionCapabilityKind.AssetExporter,
            RunCapability.Analyzer => ExtensionCapabilityKind.Analyzer,
            RunCapability.Previewer => ExtensionCapabilityKind.AssetPreviewer,
            _ => ExtensionCapabilityKind.Analyzer
        };

        for (int i = 0; i < entry.Capabilities.Count; i++)
        {
            ExtensionCapabilityDescriptor cap = entry.Capabilities[i];
            if (cap.CapabilityKind == targetKind && cap.FormatIds.Count > 0 && !string.IsNullOrWhiteSpace(cap.FormatIds[0]))
            {
                return cap.FormatIds[0];
            }
        }

        return "generic-asset";
    }

    private static int MapOperationExitCode(ExtensionOperationStatus status, bool isSuccess)
    {
        if (isSuccess)
        {
            return CliRunner.ExitSuccess;
        }

        return status == ExtensionOperationStatus.Cancelled
            ? CliRunner.ExitCancelled
            : CliRunner.ExitRuntimeError;
    }

    private static bool TryParseRunCapability(string? raw, out RunCapability capability)
    {
        capability = default;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "decoder":
            case "assetdecoder":
                capability = RunCapability.Decoder;
                return true;
            case "exporter":
            case "assetexporter":
                capability = RunCapability.Exporter;
                return true;
            case "analyzer":
            case "assetanalyzer":
                capability = RunCapability.Analyzer;
                return true;
            case "previewer":
            case "assetpreviewer":
                capability = RunCapability.Previewer;
                return true;
            default:
                return false;
        }
    }

    private static bool TryReadOptionValue(string[] args, ref int index, string optionName, TextWriter stderr, out string value)
    {
        value = string.Empty;
        if (index + 1 >= args.Length || string.IsNullOrWhiteSpace(args[index + 1]))
        {
            stderr.WriteLine($"Error: option '{optionName}' requires a value.");
            return false;
        }

        value = args[++index];
        return true;
    }

    private static bool TryReadFormat(string[] args, ref int index, TextWriter stderr, out OutputFormat format)
    {
        format = OutputFormat.Text;
        if (!TryReadOptionValue(args, ref index, "--format", stderr, out string raw))
        {
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "text":
                format = OutputFormat.Text;
                return true;
            case "json":
                format = OutputFormat.Json;
                return true;
            case "ndjson":
                format = OutputFormat.Ndjson;
                return true;
            default:
                stderr.WriteLine($"Error: unsupported --format '{raw}'. Supported: text, json, ndjson.");
                return false;
        }
    }

    private static int InvalidUsage(TextWriter stderr, string message)
    {
        stderr.WriteLine($"Error: {message}");
        return CliRunner.ExitInvalidArguments;
    }

    private static bool IsHelpToken(string token)
        => string.Equals(token, "--help", StringComparison.OrdinalIgnoreCase)
            || string.Equals(token, "-h", StringComparison.OrdinalIgnoreCase);
}
