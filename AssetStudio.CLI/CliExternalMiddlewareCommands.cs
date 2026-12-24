#nullable enable
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AssetStudio.ExternalMiddleware;
using AssetStudio.ExternalMiddleware.Video;

namespace AssetStudio.CLI;

public static class CliExternalMiddlewareCommands
{
    public const string ModulesCommand = "middleware-modules";
    public const string ScanCommand = "middleware-scan";
    public const string InspectCommand = "middleware-inspect";
    public const string ExportCommand = "middleware-export";
    public const string DemuxCommand = "middleware-demux";

    public const string ModulesUsage = "middleware-modules [--format text|json]";
    public const string ScanUsage = "middleware-scan <dir> [--no-recursive] [--probe-unknown] [--key-profile <path.json>] [--key <u64-or-hex>] [--hca-subkey <u16-or-hex>] [--fmod-key <string-or-hex>] [--fmod-xor-mode <auto|plain|bitreverse>] [--format text|json|jsonl|ndjson]";
    public const string InspectUsage = "middleware-inspect <file> [--key-profile <path.json>] [--key <u64-or-hex>] [--hca-subkey <u16-or-hex>] [--fmod-key <string-or-hex>] [--fmod-xor-mode <auto|plain|bitreverse>] [--format text|json]";
    public const string ExportUsage = "middleware-export <file-or-dir> -o|--output <dir> [--stream <id>] [--raw] [--decode-audio] [--key-profile <path.json>] [--key <u64-or-hex>] [--hca-subkey <u16-or-hex>] [--fmod-key <string-or-hex>] [--fmod-xor-mode <auto|plain|bitreverse>] [--no-metadata] [--no-recursive] [--format text|json]";
    public const string DemuxUsage = "middleware-demux <file> -o|--output <dir> [--track <id>] [--decode-audio] [--key-profile <path.json>] [--key <u64-or-hex>] [--hca-subkey <u16-or-hex>] [--fmod-key <string-or-hex>] [--fmod-xor-mode <auto|plain|bitreverse>] [--no-metadata] [--format text|json|ndjson]";

    private sealed class MiddlewareKeyCliArgs
    {
        public string? KeyProfilePath { get; set; }
        public ulong? DecryptionKey { get; set; }
        public ushort? HcaSubkey { get; set; }
        public string? FmodKey { get; set; }
        public FmodFsbCipherMode? FmodXorMode { get; set; }
    }

    private enum MiddlewareOutputFormat
    {
        Text,
        Json,
        Jsonl
    }

    public static bool TryDispatch(
        string command,
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        out int exitCode)
    {
        return TryDispatch(command, subArgs, stdout, stderr, useCases: null, cancellationToken, out exitCode);
    }

    internal static bool TryDispatch(
        string command,
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        ExternalMiddlewareUseCases? useCases,
        CancellationToken cancellationToken,
        out int exitCode)
    {
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        subArgs ??= Array.Empty<string>();
        exitCode = CliRunner.ExitSuccess;

        if (string.IsNullOrWhiteSpace(command) || !IsKnownCommand(command))
        {
            return false;
        }

        if (subArgs.Any(IsHelpToken))
        {
            TryPrintCommandHelp(command, stdout);
            exitCode = CliRunner.ExitSuccess;
            return true;
        }

        exitCode = command.ToLowerInvariant() switch
        {
            ModulesCommand => RunModules(subArgs, stdout, stderr, useCases, cancellationToken),
            ScanCommand => RunScan(subArgs, stdout, stderr, useCases, cancellationToken),
            InspectCommand => RunInspect(subArgs, stdout, stderr, useCases, cancellationToken),
            ExportCommand => RunExport(subArgs, stdout, stderr, useCases, cancellationToken),
            DemuxCommand => RunDemux(subArgs, stdout, stderr, useCases, cancellationToken),
            _ => CliRunner.ExitInvalidArguments
        };

        return true;
    }

    private static ExternalMiddlewareUseCases ResolveUseCases(ExternalMiddlewareUseCases? supplied, bool loadDecryptionProfiles)
    {
        if (supplied != null)
        {
            return supplied;
        }

        var facade = new ExternalMiddlewareUseCases();
        if (loadDecryptionProfiles)
        {
            facade.LoadKeyProfilesFromLoadedDecryptionProfiles();
        }

        return facade;
    }

    public static bool TryPrintCommandHelp(string command, TextWriter stdout)
    {
        ArgumentNullException.ThrowIfNull(stdout);

        if (string.IsNullOrWhiteSpace(command))
        {
            return false;
        }

        switch (command.ToLowerInvariant())
        {
            case ModulesCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {ModulesUsage}");
                stdout.WriteLine("Lists registered external middleware modules, supported extensions, capabilities, and license metadata.");
                stdout.WriteLine("Options:");
                stdout.WriteLine("  --format text|json    Output format (default: text).");
                return true;

            case ScanCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {ScanUsage}");
                stdout.WriteLine("Scans a directory for external middleware banks, archives, video containers, and auxiliary resources.");
                stdout.WriteLine("Options:");
                stdout.WriteLine("  --no-recursive                           Scan only the top-level directory.");
                stdout.WriteLine("  --probe-unknown                          Probe files with unrecognized extensions by header signature.");
                WriteKeyOptionHelp(stdout);
                stdout.WriteLine("  --format text|json|jsonl|ndjson          Output format (default: text).");
                return true;

            case InspectCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {InspectUsage}");
                stdout.WriteLine("Inspects a single external middleware file (including CRIWARE .cpk, .acb/.awb/.hca, .usm, FMOD .bank/.fsb, Wwise .bnk/.wem) and prints streams, events, associations, metadata, and diagnostics.");
                stdout.WriteLine("Options:");
                WriteKeyOptionHelp(stdout);
                stdout.WriteLine("  --format text|json                       Output format (default: text).");
                return true;

            case ExportCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {ExportUsage}");
                stdout.WriteLine("Exports decoded audio, elementary video streams, CRIWARE .cpk archive entries, or raw payloads from a middleware file or directory.");
                stdout.WriteLine("Options:");
                stdout.WriteLine("  -o, --output <dir>                       Destination output directory (required).");
                stdout.WriteLine("  --stream <id>                            Export only the stream/track matching the given ID or name.");
                stdout.WriteLine("  --raw                                    Export raw embedded/elementary payloads without WAV decoding.");
                stdout.WriteLine("  --decode-audio                           Decode Wwise Opus (0x3039/0x3040/0x3041), Wwise XMA/XMA2 (0x0165/0x0166), and USM '@SFA' audio tracks directly to PCM16 WAV.");
                WriteKeyOptionHelp(stdout);
                stdout.WriteLine("  --no-metadata                            Skip writing per-resource .metadata.json sidecar files.");
                stdout.WriteLine("  --no-recursive                           When input is a directory, scan only the top-level directory.");
                stdout.WriteLine("  --format text|json                       Output format (default: text).");
                stdout.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 3=partial failure, 130=cancelled.");
                return true;

            case DemuxCommand:
                stdout.WriteLine($"Usage: AssetStudio.CLI {DemuxUsage}");
                stdout.WriteLine("Demuxes elementary video/audio/subtitle/alpha tracks from a CRIWARE Sofdec (.usm) container.");
                stdout.WriteLine("Options:");
                stdout.WriteLine("  -o, --output <dir>                       Destination output directory (required).");
                stdout.WriteLine("  --track <id>                             Demux only the specified track ID (may be repeated).");
                stdout.WriteLine("  --decode-audio                           Also decode demuxed '@SFA' audio tracks (incl. encrypted HCA with key/profile) to PCM16 WAV.");
                WriteKeyOptionHelp(stdout);
                stdout.WriteLine("  --no-metadata                            Skip writing the .video.metadata.json sidecar file.");
                stdout.WriteLine("  --format text|json|ndjson                Output format (default: text).");
                stdout.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 130=cancelled.");
                return true;

            default:
                return false;
        }
    }

    public static void WriteUsageSummary(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteLine($"  AssetStudio.CLI {ModulesUsage}");
        writer.WriteLine($"  AssetStudio.CLI {ScanUsage}");
        writer.WriteLine($"  AssetStudio.CLI {InspectUsage}");
        writer.WriteLine($"  AssetStudio.CLI {ExportUsage}");
        writer.WriteLine($"  AssetStudio.CLI {DemuxUsage}");
    }

    private static bool IsKnownCommand(string command) =>
        string.Equals(command, ModulesCommand, StringComparison.OrdinalIgnoreCase)
        || string.Equals(command, ScanCommand, StringComparison.OrdinalIgnoreCase)
        || string.Equals(command, InspectCommand, StringComparison.OrdinalIgnoreCase)
        || string.Equals(command, ExportCommand, StringComparison.OrdinalIgnoreCase)
        || string.Equals(command, DemuxCommand, StringComparison.OrdinalIgnoreCase);

    private static bool IsHelpToken(string arg) =>
        string.Equals(arg, "--help", StringComparison.Ordinal)
        || string.Equals(arg, "-h", StringComparison.Ordinal)
        || string.Equals(arg, "-?", StringComparison.Ordinal);

    private static int RunModules(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        ExternalMiddlewareUseCases? suppliedUseCases,
        CancellationToken cancellationToken)
    {
        var format = MiddlewareOutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                    || !TryParseFormat(val!, allowJsonl: false, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{ModulesCommand}'.");
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{ModulesCommand}'.");
            }
        }

        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            var useCases = ResolveUseCases(suppliedUseCases, loadDecryptionProfiles: false);
            var modules = useCases.ListModules();

            if (format == MiddlewareOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = 1,
                    moduleCount = modules.Count,
                    modules = modules.Select(m => new
                    {
                        moduleId = m.ModuleId,
                        displayName = m.DisplayName,
                        capabilities = m.Capabilities,
                        supportedExtensions = m.SupportedExtensions,
                        hasDetector = m.HasDetector,
                        hasContainerReader = m.HasContainerReader,
                        hasAudioDecoder = m.HasAudioDecoder,
                        hasPreviewer = m.HasPreviewer,
                        hasExporter = m.HasExporter,
                        license = new
                        {
                            moduleName = m.LicenseInfo.ModuleName,
                            licenseSpdx = m.LicenseInfo.LicenseSpdx,
                            redistributable = m.LicenseInfo.Redistributable,
                            requiresExternalSdk = m.LicenseInfo.RequiresExternalSdk,
                            usesNativeCode = m.LicenseInfo.UsesNativeCode,
                            notes = m.LicenseInfo.Notes
                        }
                    }).ToArray()
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
            }
            else
            {
                stdout.WriteLine($"External middleware modules: {modules.Count}");
                foreach (var m in modules)
                {
                    string exts = m.SupportedExtensions.Count > 0
                        ? string.Join(", ", m.SupportedExtensions)
                        : "(none)";
                    stdout.WriteLine($"{m.ModuleId,-20} {m.DisplayName}");
                    stdout.WriteLine($"  Extensions:   {exts}");
                    stdout.WriteLine($"  Capabilities: {m.Capabilities}");
                    stdout.WriteLine(
                        $"  License:      {m.LicenseInfo.LicenseSpdx} " +
                        $"(redistributable={m.LicenseInfo.Redistributable}, externalSdk={m.LicenseInfo.RequiresExternalSdk}, native={m.LicenseInfo.UsesNativeCode})");
                }
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Middleware module listing cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error listing external middleware modules: {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    private static int RunScan(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        ExternalMiddlewareUseCases? suppliedUseCases,
        CancellationToken cancellationToken)
    {
        string? targetDir = null;
        bool recursive = true;
        bool probeUnknown = false;
        var format = MiddlewareOutputFormat.Text;
        var keyArgs = new MiddlewareKeyCliArgs();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--no-recursive", StringComparison.Ordinal))
            {
                recursive = false;
            }
            else if (string.Equals(arg, "--probe-unknown", StringComparison.Ordinal))
            {
                probeUnknown = true;
            }
            else if (TryParseKeyOption(args, ref i, arg, keyArgs, stderr, out bool keyOptFailed))
            {
                if (keyOptFailed)
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                    || !TryParseFormat(val!, allowJsonl: true, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{ScanCommand}'.");
            }
            else if (targetDir == null)
            {
                targetDir = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{ScanCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(targetDir))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <dir> argument for '{ScanCommand}'.");
        }

        if (!TryValidatePathSyntax(targetDir, "directory", stderr, out string fullDir))
        {
            return CliRunner.ExitInvalidArguments;
        }

        if (!Directory.Exists(fullDir))
        {
            stderr.WriteLine($"Error: directory does not exist: '{targetDir}'.");
            return CliRunner.ExitRuntimeError;
        }

        if (!TryBuildEffectiveKeyProfiles(keyArgs, stderr, out var effectiveProfiles, out int keyExitCode))
        {
            return keyExitCode;
        }

        var useCases = ResolveUseCases(suppliedUseCases, loadDecryptionProfiles: true);
        var previousProfiles = useCases.KeyProfiles;
        try
        {
            if (effectiveProfiles != null && effectiveProfiles.HasAnyKeys)
            {
                useCases.SetKeyProfiles(previousProfiles.HasAnyKeys ? previousProfiles.Merge(effectiveProfiles) : effectiveProfiles);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var scanResult = useCases.ScanDirectory(
                fullDir,
                new ExternalScanOptions
                {
                    Recursive = recursive,
                    ProbeUnknownExtensions = probeUnknown,
                    InspectMatchedContainers = true
                },
                loadedAssets: null,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            switch (format)
            {
                case MiddlewareOutputFormat.Text:
                    stdout.WriteLine($"Root: {scanResult.DiscoveryReport.RootDirectory}");
                    stdout.WriteLine(
                        $"Scanned: {scanResult.ScannedFileCount} | Skipped: {scanResult.SkippedFileCount} | " +
                        $"Detected: {scanResult.DetectedCount} | Resources: {scanResult.ResourceCount} | " +
                        $"Failed: {scanResult.FailedInspectionCount} | Streams: {scanResult.TotalStreamCount} " +
                        $"({scanResult.DecodableStreamCount} decodable) | Encrypted: {scanResult.EncryptedResourceCount} | " +
                        $"Diagnostics: {scanResult.DiagnosticCount}");
                    foreach (var res in scanResult.Resources)
                    {
                        string pathDisplay = !string.IsNullOrWhiteSpace(res.RelativePath) ? res.RelativePath : res.FilePath;
                        string encBadge = res.IsEncrypted || res.ProtectionStatus != ExternalProtectionStatus.None
                            ? $" [{res.ProtectionStatus}]"
                            : string.Empty;
                        stdout.WriteLine(
                            $"{res.ModuleId,-18} {res.FormatId,-22} {res.Streams.Count,4} stream(s)  " +
                            $"{res.FileSizeBytes,10} B  {pathDisplay}{encBadge}");
                    }
                    foreach (var failed in scanResult.FailedInspections)
                    {
                        string pathDisplay = !string.IsNullOrWhiteSpace(failed.RelativePath) ? failed.RelativePath : failed.FilePath;
                        stdout.WriteLine($"FAILED             {failed.FormatId,-22}   --           --  {pathDisplay} ({failed.ErrorMessage})");
                    }
                    break;

                case MiddlewareOutputFormat.Json:
                    var payload = new
                    {
                        schemaVersion = 1,
                        rootDirectory = scanResult.DiscoveryReport.RootDirectory,
                        recursive,
                        probeUnknownExtensions = probeUnknown,
                        scannedFileCount = scanResult.ScannedFileCount,
                        skippedFileCount = scanResult.SkippedFileCount,
                        detectedCount = scanResult.DetectedCount,
                        resourceCount = scanResult.ResourceCount,
                        failedInspectionCount = scanResult.FailedInspectionCount,
                        totalStreamCount = scanResult.TotalStreamCount,
                        decodableStreamCount = scanResult.DecodableStreamCount,
                        encryptedResourceCount = scanResult.EncryptedResourceCount,
                        diagnosticCount = scanResult.DiagnosticCount,
                        resourceCountsByModule = scanResult.ResourceCountsByModule,
                        resourceCountsByFormat = scanResult.ResourceCountsByFormat,
                        resources = scanResult.Resources.Select(ProjectResourceSummary).ToArray(),
                        failedInspections = scanResult.FailedInspections.Select(f => new
                        {
                            filePath = f.FilePath,
                            relativePath = f.RelativePath,
                            moduleId = f.ModuleId,
                            formatId = f.FormatId,
                            displayName = f.DisplayName,
                            errorMessage = f.ErrorMessage,
                            diagnostics = f.Diagnostics
                        }).ToArray(),
                        diagnostics = scanResult.DiscoveryReport.Diagnostics
                    };
                    stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
                    break;

                case MiddlewareOutputFormat.Jsonl:
                    foreach (var res in scanResult.Resources)
                    {
                        var row = new
                        {
                            status = "ok",
                            resourceId = res.ResourceId,
                            moduleId = res.ModuleId,
                            formatId = res.FormatId,
                            displayName = res.DisplayName,
                            kind = res.Kind,
                            filePath = res.FilePath,
                            relativePath = res.RelativePath,
                            fileSizeBytes = res.FileSizeBytes,
                            detectionConfidence = res.DetectionConfidence,
                            streamCount = res.Streams.Count,
                            decodableStreamCount = res.Streams.Count(s => s.IsDecodable && !s.IsEncrypted),
                            eventCount = res.Events.Count,
                            isEncrypted = res.IsEncrypted,
                            protectionStatus = res.ProtectionStatus
                        };
                        stdout.WriteLine(JsonSerializer.Serialize(row, CliRunner.JsonCompactOptions));
                    }
                    foreach (var failed in scanResult.FailedInspections)
                    {
                        var row = new
                        {
                            status = "failed",
                            moduleId = failed.ModuleId,
                            formatId = failed.FormatId,
                            displayName = failed.DisplayName,
                            filePath = failed.FilePath,
                            relativePath = failed.RelativePath,
                            errorMessage = failed.ErrorMessage
                        };
                        stdout.WriteLine(JsonSerializer.Serialize(row, CliRunner.JsonCompactOptions));
                    }
                    break;
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Middleware scan cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error scanning directory '{targetDir}': {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
        finally
        {
            useCases.SetKeyProfiles(previousProfiles);
        }
    }

    private static int RunInspect(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        ExternalMiddlewareUseCases? suppliedUseCases,
        CancellationToken cancellationToken)
    {
        string? targetFile = null;
        var format = MiddlewareOutputFormat.Text;
        var keyArgs = new MiddlewareKeyCliArgs();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (TryParseKeyOption(args, ref i, arg, keyArgs, stderr, out bool keyOptFailed))
            {
                if (keyOptFailed)
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                    || !TryParseFormat(val!, allowJsonl: false, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{InspectCommand}'.");
            }
            else if (targetFile == null)
            {
                targetFile = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{InspectCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(targetFile))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <file> argument for '{InspectCommand}'.");
        }

        if (!TryValidatePathSyntax(targetFile, "file", stderr, out string fullFile))
        {
            return CliRunner.ExitInvalidArguments;
        }

        if (!File.Exists(fullFile))
        {
            stderr.WriteLine($"Error: file does not exist: '{targetFile}'.");
            return CliRunner.ExitRuntimeError;
        }

        if (!TryBuildEffectiveKeyProfiles(keyArgs, stderr, out var effectiveProfiles, out int keyExitCode))
        {
            return keyExitCode;
        }

        var useCases = ResolveUseCases(suppliedUseCases, loadDecryptionProfiles: true);
        var previousProfiles = useCases.KeyProfiles;
        try
        {
            if (effectiveProfiles != null && effectiveProfiles.HasAnyKeys)
            {
                useCases.SetKeyProfiles(previousProfiles.HasAnyKeys ? previousProfiles.Merge(effectiveProfiles) : effectiveProfiles);
            }

            cancellationToken.ThrowIfCancellationRequested();
            string? parentDir = Path.GetDirectoryName(fullFile);
            var readResult = useCases.InspectFile(fullFile, parentDir, limits: null, cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();

            if (!readResult.Success || readResult.Resource == null)
            {
                stderr.WriteLine($"Error: {readResult.ErrorMessage ?? $"Unable to inspect '{targetFile}'."}");
                foreach (var diag in readResult.Diagnostics)
                {
                    stderr.WriteLine($"  [{diag.Severity}] {diag.Code}: {diag.Message}");
                }
                return CliRunner.ExitRuntimeError;
            }

            var res = readResult.Resource;
            if (format == MiddlewareOutputFormat.Json)
            {
                var payload = new
                {
                    schemaVersion = 1,
                    success = true,
                    resource = new
                    {
                        resourceId = res.ResourceId,
                        moduleId = res.ModuleId,
                        formatId = res.FormatId,
                        displayName = res.DisplayName,
                        kind = res.Kind,
                        filePath = res.FilePath,
                        relativePath = res.RelativePath,
                        fileSizeBytes = res.FileSizeBytes,
                        detectionConfidence = res.DetectionConfidence,
                        isEncrypted = res.IsEncrypted,
                        protectionStatus = res.ProtectionStatus,
                        companionPaths = res.CompanionPaths,
                        metadata = res.Metadata,
                        streams = res.Streams,
                        events = res.Events,
                        associations = res.Associations
                    },
                    diagnostics = readResult.Diagnostics
                };
                stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
            }
            else
            {
                stdout.WriteLine($"DisplayName: {res.DisplayName}");
                stdout.WriteLine($"Module:      {res.ModuleId}");
                stdout.WriteLine($"Format:      {res.FormatId}");
                stdout.WriteLine($"Kind:        {res.Kind}");
                stdout.WriteLine($"FilePath:    {res.FilePath}");
                stdout.WriteLine($"Size:        {res.FileSizeBytes} bytes");
                stdout.WriteLine($"Confidence:  {res.DetectionConfidence.ToString("0.###", CultureInfo.InvariantCulture)}");
                stdout.WriteLine($"Protection:  {res.ProtectionStatus} (encrypted={res.IsEncrypted})");

                if (res.CompanionPaths.Count > 0)
                {
                    stdout.WriteLine($"Companions:  {string.Join(", ", res.CompanionPaths)}");
                }

                if (res.Metadata.Count > 0)
                {
                    stdout.WriteLine("Metadata:");
                    foreach (var kv in res.Metadata.OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
                    {
                        stdout.WriteLine($"  {kv.Key}: {kv.Value}");
                    }
                }

                stdout.WriteLine($"Streams ({res.Streams.Count}):");
                foreach (var stream in res.Streams)
                {
                    string loopInfo = stream.IsLooping && stream.LoopStart.HasValue && stream.LoopEnd.HasValue
                        ? $" loop={stream.LoopStart.Value}..{stream.LoopEnd.Value}"
                        : string.Empty;
                    string status = stream.IsEncrypted || stream.ProtectionStatus != ExternalProtectionStatus.None
                        ? $"protected:{stream.ProtectionStatus}"
                        : (stream.IsDecodable ? "decodable" : "metadata-only");
                    stdout.WriteLine(
                        $"  {stream.Id,-16} {stream.Name,-24} {stream.Codec,-16} " +
                        $"{stream.Channels}ch {stream.SampleRate}Hz {stream.DurationSeconds.ToString("0.###", CultureInfo.InvariantCulture)}s " +
                        $"{stream.SizeBytes}B [{status}]{loopInfo}");
                    if (!string.IsNullOrWhiteSpace(stream.UnsupportedReason))
                    {
                        stdout.WriteLine($"    note: {stream.UnsupportedReason}");
                    }
                }

                if (res.Events.Count > 0)
                {
                    stdout.WriteLine($"Events ({res.Events.Count}):");
                    foreach (var evt in res.Events)
                    {
                        string pathPart = !string.IsNullOrWhiteSpace(evt.Path) ? $" ({evt.Path})" : string.Empty;
                        string linked = evt.StreamIds.Count > 0 ? $" -> [{string.Join(", ", evt.StreamIds)}]" : string.Empty;
                        stdout.WriteLine($"  {evt.Id,-18} {evt.Name}{pathPart}{linked}");
                    }
                }

                if (res.Associations.Count > 0)
                {
                    stdout.WriteLine($"Associations ({res.Associations.Count}):");
                    foreach (var assoc in res.Associations
                        .OrderByDescending(a => a.Confidence)
                        .ThenByDescending(a => a.IsExactMatch)
                        .ThenBy(a => a.UnityAssetPath, StringComparer.OrdinalIgnoreCase)
                        .ThenBy(a => a.UnityPathId ?? long.MinValue))
                    {
                        string tierLabel = assoc.IsExactMatch ? $"exact:{assoc.MatchTier}" : $"heuristic:{assoc.MatchTier}";
                        string pathIdPart = assoc.UnityPathId.HasValue ? $" pathId={assoc.UnityPathId.Value}" : string.Empty;
                        stdout.WriteLine(
                            $"  [{tierLabel}] conf={assoc.Confidence.ToString("0.###", CultureInfo.InvariantCulture)} " +
                            $"{assoc.EvidenceKind} -> {assoc.UnityAssetType} '{assoc.UnityAssetName}' ({assoc.UnityAssetPath}){pathIdPart}");
                        foreach (var detail in assoc.EvidenceDetails)
                        {
                            stdout.WriteLine($"    evidence: {detail}");
                        }
                    }
                }

                if (readResult.Diagnostics.Count > 0)
                {
                    stdout.WriteLine($"Diagnostics ({readResult.Diagnostics.Count}):");
                    foreach (var diag in readResult.Diagnostics)
                    {
                        string ctx = !string.IsNullOrWhiteSpace(diag.Context) ? $" ({diag.Context})" : string.Empty;
                        stdout.WriteLine($"  [{diag.Severity}] {diag.Code}{ctx}: {diag.Message}");
                    }
                }
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Middleware inspect cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error inspecting '{targetFile}': {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
        finally
        {
            useCases.SetKeyProfiles(previousProfiles);
        }
    }

    private static int RunExport(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        ExternalMiddlewareUseCases? suppliedUseCases,
        CancellationToken cancellationToken)
    {
        string? inputPath = null;
        string? outputDir = null;
        string? streamId = null;
        bool exportRaw = false;
        bool decodeAudio = false;
        bool writeMetadata = true;
        bool recursive = true;
        var format = MiddlewareOutputFormat.Text;
        var keyArgs = new MiddlewareKeyCliArgs();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputDir)
                    || string.IsNullOrWhiteSpace(outputDir))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--stream", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--stream", stderr, out streamId)
                    || string.IsNullOrWhiteSpace(streamId))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--raw", StringComparison.Ordinal))
            {
                exportRaw = true;
            }
            else if (string.Equals(arg, "--decode-audio", StringComparison.Ordinal))
            {
                decodeAudio = true;
            }
            else if (TryParseKeyOption(args, ref i, arg, keyArgs, stderr, out bool keyOptFailed))
            {
                if (keyOptFailed)
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--no-metadata", StringComparison.Ordinal))
            {
                writeMetadata = false;
            }
            else if (string.Equals(arg, "--no-recursive", StringComparison.Ordinal))
            {
                recursive = false;
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                    || !TryParseFormat(val!, allowJsonl: false, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{ExportCommand}'.");
            }
            else if (inputPath == null)
            {
                inputPath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{ExportCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <file-or-dir> argument for '{ExportCommand}'.");
        }

        if (string.IsNullOrWhiteSpace(outputDir))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required -o|--output <dir> option for '{ExportCommand}'.");
        }

        if (!TryValidatePathSyntax(inputPath, "input", stderr, out string fullInput)
            || !TryValidatePathSyntax(outputDir, "output directory", stderr, out string fullOutputDir))
        {
            return CliRunner.ExitInvalidArguments;
        }

        if (File.Exists(fullOutputDir))
        {
            return CliRunner.InvalidArg(stderr, $"Output directory path '{outputDir}' points to an existing file.");
        }

        bool isDir = Directory.Exists(fullInput);
        bool isFile = !isDir && File.Exists(fullInput);
        if (!isDir && !isFile)
        {
            stderr.WriteLine($"Error: input path does not exist: '{inputPath}'.");
            return CliRunner.ExitRuntimeError;
        }

        if (!TryBuildEffectiveKeyProfiles(keyArgs, stderr, out var effectiveProfiles, out int keyExitCode))
        {
            return keyExitCode;
        }

        var useCases = ResolveUseCases(suppliedUseCases, loadDecryptionProfiles: true);
        var previousProfiles = useCases.KeyProfiles;
        var exportOptions = new ExternalExportOptions
        {
            WriteMetadataSidecar = writeMetadata,
            InjectWavSmplLoopChunk = true,
            OverwriteExisting = false,
            DecodeAudioToWav = decodeAudio,
            DecodeVideoAudioToWav = decodeAudio,
            DecryptionKey = keyArgs.DecryptionKey,
            DecryptionSubkey = keyArgs.HcaSubkey,
            FsbDecryptionKey = keyArgs.FmodKey,
            FsbCipherMode = keyArgs.FmodXorMode,
            KeyProfiles = effectiveProfiles
        };

        try
        {
            if (effectiveProfiles != null && effectiveProfiles.HasAnyKeys)
            {
                useCases.SetKeyProfiles(previousProfiles.HasAnyKeys ? previousProfiles.Merge(effectiveProfiles) : effectiveProfiles);
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (isFile)
            {
                return RunSingleFileExport(
                    fullInput,
                    fullOutputDir,
                    exportOptions,
                    streamId,
                    exportRaw,
                    format,
                    stdout,
                    stderr,
                    useCases,
                    cancellationToken);
            }

            return RunDirectoryBatchExport(
                fullInput,
                fullOutputDir,
                recursive,
                exportOptions,
                streamId,
                exportRaw,
                format,
                stdout,
                stderr,
                useCases,
                cancellationToken);
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Middleware export cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error exporting external middleware from '{inputPath}': {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
        finally
        {
            useCases.SetKeyProfiles(previousProfiles);
        }
    }

    private static int RunSingleFileExport(
        string fullInputFile,
        string fullOutputDir,
        ExternalExportOptions exportOptions,
        string? streamId,
        bool exportRaw,
        MiddlewareOutputFormat format,
        TextWriter stdout,
        TextWriter stderr,
        ExternalMiddlewareUseCases useCases,
        CancellationToken cancellationToken)
    {
        var inspect = useCases.InspectFile(fullInputFile, Path.GetDirectoryName(fullInputFile), limits: null, cancellationToken);
        if (!inspect.Success || inspect.Resource == null)
        {
            stderr.WriteLine($"Error: {inspect.ErrorMessage ?? $"Unable to inspect '{fullInputFile}'."}");
            foreach (var diag in inspect.Diagnostics)
            {
                stderr.WriteLine($"  [{diag.Severity}] {diag.Code}: {diag.Message}");
            }
            return CliRunner.ExitRuntimeError;
        }

        var exportResult = useCases.ExportResource(
            inspect.Resource,
            fullOutputDir,
            exportOptions,
            streamId,
            exportRaw,
            cancellationToken);

        int exportedStreamCount = exportResult.Streams.Count(s => s.Exported);
        int exportedFileCount = CountDistinctExportedFiles(exportResult);

        if (format == MiddlewareOutputFormat.Json)
        {
            var payload = new
            {
                schemaVersion = 1,
                mode = "file",
                success = exportResult.Success,
                sourcePath = fullInputFile,
                outputDirectory = exportResult.OutputDirectory,
                exportRaw,
                streamIdFilter = streamId,
                writeMetadataSidecar = exportOptions.WriteMetadataSidecar,
                resource = ProjectResourceSummary(inspect.Resource),
                exportedStreamCount,
                exportedFileCount,
                metadataSidecarPath = exportResult.MetadataSidecarPath,
                streams = exportResult.Streams,
                diagnostics = exportResult.Diagnostics,
                errorMessage = exportResult.ErrorMessage
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
        }
        else if (exportResult.Success)
        {
            stdout.WriteLine(
                $"Exported '{inspect.Resource.DisplayName}' ({inspect.Resource.FormatId}) -> {exportResult.OutputDirectory}");
            stdout.WriteLine(
                $"Streams exported: {exportedStreamCount}/{exportResult.Streams.Count} | Files written: {exportedFileCount}");
            foreach (var st in exportResult.Streams)
            {
                if (st.Exported)
                {
                    stdout.WriteLine($"  [ok]      {st.StreamId,-16} -> {st.OutputPath} ({st.OutputSizeBytes} bytes)");
                }
                else
                {
                    stdout.WriteLine($"  [skipped] {st.StreamId,-16} ({st.SkippedReason})");
                }
            }

            if (!string.IsNullOrWhiteSpace(exportResult.MetadataSidecarPath))
            {
                stdout.WriteLine($"  [meta]    {exportResult.MetadataSidecarPath}");
            }
        }

        if (!exportResult.Success)
        {
            stderr.WriteLine($"Error: {exportResult.ErrorMessage ?? $"Export failed for '{fullInputFile}'."}");
            foreach (var diag in exportResult.Diagnostics.Where(d => d.Severity == ExternalDiagnosticSeverity.Error))
            {
                stderr.WriteLine($"  [{diag.Severity}] {diag.Code}: {diag.Message}");
            }
            return CliRunner.ExitRuntimeError;
        }

        if (exportResult.Diagnostics.Any(d => d.Severity == ExternalDiagnosticSeverity.Error))
        {
            return exportedStreamCount > 0 ? CliRunner.ExitPartialFailure : CliRunner.ExitRuntimeError;
        }

        return CliRunner.ExitSuccess;
    }

    private static int RunDirectoryBatchExport(
        string fullInputDir,
        string fullOutputDir,
        bool recursive,
        ExternalExportOptions exportOptions,
        string? streamId,
        bool exportRaw,
        MiddlewareOutputFormat format,
        TextWriter stdout,
        TextWriter stderr,
        ExternalMiddlewareUseCases useCases,
        CancellationToken cancellationToken)
    {
        var scanOptions = new ExternalScanOptions
        {
            Recursive = recursive,
            ProbeUnknownExtensions = false,
            InspectMatchedContainers = true
        };

        var batchResult = useCases.ExportDirectory(
            fullInputDir,
            fullOutputDir,
            scanOptions,
            exportOptions,
            streamId,
            exportRaw,
            progress: null,
            cancellationToken);

        bool partialFailure = batchResult.SucceededCount > 0 && batchResult.FailedCount > 0;
        int exitCode = batchResult.FailedCount == 0
            ? CliRunner.ExitSuccess
            : (partialFailure ? CliRunner.ExitPartialFailure : CliRunner.ExitRuntimeError);

        if (format == MiddlewareOutputFormat.Json)
        {
            var payload = new
            {
                schemaVersion = 1,
                mode = "directory",
                success = batchResult.Success,
                partialFailure,
                sourcePath = fullInputDir,
                outputDirectory = batchResult.OutputDirectory,
                recursive,
                exportRaw,
                streamIdFilter = streamId,
                writeMetadataSidecar = exportOptions.WriteMetadataSidecar,
                succeededCount = batchResult.SucceededCount,
                failedCount = batchResult.FailedCount,
                totalFilesExported = batchResult.TotalFilesExported,
                totalStreamsExported = batchResult.TotalStreamsExported,
                manifestPath = batchResult.ManifestPath,
                resources = batchResult.PerResourceResults,
                diagnostics = batchResult.Diagnostics
            };
            stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
        }
        else
        {
            stdout.WriteLine($"Batch export root: {fullInputDir} -> {batchResult.OutputDirectory}");
            stdout.WriteLine(
                $"Resources: {batchResult.SucceededCount} succeeded, {batchResult.FailedCount} failed | " +
                $"Streams exported: {batchResult.TotalStreamsExported} | Files written: {batchResult.TotalFilesExported}");

            foreach (var entry in batchResult.PerResourceResults)
            {
                string pathDisplay = !string.IsNullOrWhiteSpace(entry.RelativePath) ? entry.RelativePath : entry.SourcePath;
                if (entry.Success)
                {
                    stdout.WriteLine(
                        $"  [ok]     {entry.FormatId,-22} {entry.ExportedStreamCount,3} stream(s), {entry.ExportedFileCount,3} file(s)  {pathDisplay}");
                }
                else
                {
                    stdout.WriteLine($"  [failed] {entry.FormatId,-22} {pathDisplay}: {entry.ErrorMessage}");
                }
            }

            if (!string.IsNullOrWhiteSpace(batchResult.ManifestPath))
            {
                stdout.WriteLine($"Manifest: {batchResult.ManifestPath}");
            }
        }

        if (batchResult.FailedCount > 0)
        {
            foreach (var failed in batchResult.PerResourceResults.Where(r => !r.Success))
            {
                string label = !string.IsNullOrWhiteSpace(failed.RelativePath) ? failed.RelativePath : failed.SourcePath;
                stderr.WriteLine($"Error: failed to export '{label}': {failed.ErrorMessage}");
            }
        }

        return exitCode;
    }

    private static int RunDemux(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        ExternalMiddlewareUseCases? suppliedUseCases,
        CancellationToken cancellationToken)
    {
        string? inputFile = null;
        string? outputDir = null;
        var trackIds = new List<string>();
        bool decodeAudio = false;
        bool writeMetadata = true;
        var format = MiddlewareOutputFormat.Text;
        var keyArgs = new MiddlewareKeyCliArgs();

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputDir)
                    || string.IsNullOrWhiteSpace(outputDir))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--track", StringComparison.Ordinal) || string.Equals(arg, "--stream", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? trackId)
                    || string.IsNullOrWhiteSpace(trackId))
                {
                    return CliRunner.ExitInvalidArguments;
                }

                trackIds.Add(trackId);
            }
            else if (string.Equals(arg, "--decode-audio", StringComparison.Ordinal))
            {
                decodeAudio = true;
            }
            else if (TryParseKeyOption(args, ref i, arg, keyArgs, stderr, out bool keyOptFailed))
            {
                if (keyOptFailed)
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--no-metadata", StringComparison.Ordinal))
            {
                writeMetadata = false;
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                    || !TryParseFormat(val!, allowJsonl: true, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{DemuxCommand}'.");
            }
            else if (inputFile == null)
            {
                inputFile = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{DemuxCommand}'.");
            }
        }

        if (string.IsNullOrWhiteSpace(inputFile))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required <file> argument for '{DemuxCommand}'.");
        }

        if (string.IsNullOrWhiteSpace(outputDir))
        {
            return CliRunner.InvalidArg(stderr, $"Missing required -o|--output <dir> option for '{DemuxCommand}'.");
        }

        if (!TryValidatePathSyntax(inputFile, "input file", stderr, out string fullInputFile)
            || !TryValidatePathSyntax(outputDir, "output directory", stderr, out string fullOutputDir))
        {
            return CliRunner.ExitInvalidArguments;
        }

        if (File.Exists(fullOutputDir))
        {
            return CliRunner.InvalidArg(stderr, $"Output directory path '{outputDir}' points to an existing file.");
        }

        if (!File.Exists(fullInputFile))
        {
            stderr.WriteLine($"Error: file does not exist: '{inputFile}'.");
            return CliRunner.ExitRuntimeError;
        }

        if (!TryBuildEffectiveKeyProfiles(keyArgs, stderr, out var effectiveProfiles, out int keyExitCode))
        {
            return keyExitCode;
        }

        var useCases = ResolveUseCases(suppliedUseCases, loadDecryptionProfiles: true);
        var previousProfiles = useCases.KeyProfiles;
        try
        {
            if (effectiveProfiles != null && effectiveProfiles.HasAnyKeys)
            {
                useCases.SetKeyProfiles(previousProfiles.HasAnyKeys ? previousProfiles.Merge(effectiveProfiles) : effectiveProfiles);
            }

            cancellationToken.ThrowIfCancellationRequested();
            var inspect = useCases.InspectFile(fullInputFile, Path.GetDirectoryName(fullInputFile), limits: null, cancellationToken);
            if (!inspect.Success || inspect.Resource == null)
            {
                stderr.WriteLine($"Error: {inspect.ErrorMessage ?? $"Unable to inspect '{inputFile}'."}");
                return CliRunner.ExitRuntimeError;
            }

            var result = useCases.DemuxVideoResource(
                inspect.Resource,
                fullOutputDir,
                new VideoStreamExtractionOptions
                {
                    TrackIds = trackIds.Count > 0 ? trackIds : null,
                    DecodeAudioToWav = decodeAudio,
                    DecryptionKey = keyArgs.DecryptionKey,
                    DecryptionSubkey = keyArgs.HcaSubkey,
                    KeyProfiles = effectiveProfiles,
                    WriteMetadataSidecar = writeMetadata,
                    OverwriteExisting = false
                },
                cancellationToken);

            switch (format)
            {
                case MiddlewareOutputFormat.Json:
                    var payload = new
                    {
                        schemaVersion = 1,
                        success = result.Success,
                        sourcePath = fullInputFile,
                        outputDirectory = result.OutputDirectory,
                        decodeAudioToWav = decodeAudio,
                        metadataSidecarPath = result.MetadataSidecarPath,
                        tracks = result.Tracks,
                        diagnostics = result.Diagnostics,
                        errorMessage = result.ErrorMessage
                    };
                    stdout.WriteLine(JsonSerializer.Serialize(payload, CliRunner.JsonIndentedOptions));
                    break;

                case MiddlewareOutputFormat.Jsonl:
                    foreach (var trk in result.Tracks)
                    {
                        var row = new
                        {
                            trackId = trk.TrackId,
                            kind = trk.Kind,
                            codec = trk.Codec,
                            extracted = trk.Extracted,
                            outputPath = trk.OutputPath,
                            outputSizeBytes = trk.OutputSizeBytes,
                            decodedAudioOutputPath = trk.DecodedAudioOutputPath,
                            decodedAudioSizeBytes = trk.DecodedAudioSizeBytes,
                            chunkCount = trk.ChunkCount,
                            skippedReason = trk.SkippedReason
                        };
                        stdout.WriteLine(JsonSerializer.Serialize(row, CliRunner.JsonCompactOptions));
                    }
                    break;

                default:
                    if (result.Success)
                    {
                        stdout.WriteLine($"Demuxed '{inspect.Resource.DisplayName}' -> {result.OutputDirectory}");
                        foreach (var trk in result.Tracks)
                        {
                            if (trk.Extracted)
                            {
                                string wavNote = !string.IsNullOrWhiteSpace(trk.DecodedAudioOutputPath)
                                    ? $" + WAV -> {trk.DecodedAudioOutputPath} ({trk.DecodedAudioSizeBytes} bytes)"
                                    : string.Empty;
                                stdout.WriteLine($"  [ok]      {trk.TrackId,-14} ({trk.Codec}) -> {trk.OutputPath} ({trk.OutputSizeBytes} bytes){wavNote}");
                            }
                            else
                            {
                                stdout.WriteLine($"  [skipped] {trk.TrackId,-14} ({trk.SkippedReason})");
                            }
                        }

                        if (!string.IsNullOrWhiteSpace(result.MetadataSidecarPath))
                        {
                            stdout.WriteLine($"  [meta]    {result.MetadataSidecarPath}");
                        }
                    }
                    break;
            }

            if (!result.Success)
            {
                stderr.WriteLine($"Error: {result.ErrorMessage ?? $"Demux failed for '{inputFile}'."}");
                return CliRunner.ExitRuntimeError;
            }

            return CliRunner.ExitSuccess;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("Middleware demux cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error demuxing '{inputFile}': {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
        finally
        {
            useCases.SetKeyProfiles(previousProfiles);
        }
    }

    private static void WriteKeyOptionHelp(TextWriter stdout)
    {
        stdout.WriteLine("  --key-profile <path.json>                Load CRIWARE HCA and FMOD FSB5 key profiles from a JSON file.");
        stdout.WriteLine("  --key <u64-or-hex>                       Optional user-supplied 64-bit decryption key (decimal or 0x hex).");
        stdout.WriteLine("  --hca-subkey <u16-or-hex>                Optional 16-bit CRIWARE HCA/AWB subkey (combined with --key for Type 56).");
        stdout.WriteLine("  --fmod-key <string-or-hex>               Optional FMOD FSB5/.bank XOR key (ASCII string or hex bytes).");
        stdout.WriteLine("  --fmod-xor-mode <auto|plain|bitreverse>  FMOD FSB5 XOR cipher mode (default: auto).");
    }

    private static bool TryParseKeyOption(
        string[] args,
        ref int index,
        string arg,
        MiddlewareKeyCliArgs target,
        TextWriter stderr,
        out bool failed)
    {
        failed = false;
        if (string.Equals(arg, "--key-profile", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, "--key-profile", stderr, out string? profilePath)
                || string.IsNullOrWhiteSpace(profilePath)
                || !TryValidatePathSyntax(profilePath, "key profile", stderr, out string fullProfilePath))
            {
                failed = true;
                return true;
            }

            target.KeyProfilePath = fullProfilePath;
            return true;
        }

        if (string.Equals(arg, "--key", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, "--key", stderr, out string? keyRaw)
                || !TryParseDecryptionKey(keyRaw!, stderr, out ulong parsedKey))
            {
                failed = true;
                return true;
            }

            target.DecryptionKey = parsedKey;
            return true;
        }

        if (string.Equals(arg, "--hca-subkey", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, "--hca-subkey", stderr, out string? subRaw))
            {
                failed = true;
                return true;
            }

            if (!ExternalMiddlewareKeyProfileSet.TryParseUInt16Subkey(subRaw, out ushort parsedSubkey))
            {
                stderr.WriteLine($"Error: invalid --hca-subkey value '{subRaw}'. Expected unsigned 16-bit integer or hex (e.g. 0x1234).");
                failed = true;
                return true;
            }

            target.HcaSubkey = parsedSubkey;
            return true;
        }

        if (string.Equals(arg, "--fmod-key", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, "--fmod-key", stderr, out string? fmodRaw))
            {
                failed = true;
                return true;
            }

            if (!ExternalMiddlewareKeyProfileSet.TryParseFmodKeyBytes(fmodRaw, out _, out string? fmodErr))
            {
                stderr.WriteLine($"Error: {fmodErr ?? "invalid --fmod-key value."}");
                failed = true;
                return true;
            }

            target.FmodKey = fmodRaw;
            return true;
        }

        if (string.Equals(arg, "--fmod-xor-mode", StringComparison.Ordinal))
        {
            if (!CliRunner.TryReadOptionValue(args, ref index, "--fmod-xor-mode", stderr, out string? modeRaw)
                || !TryParseFmodXorMode(modeRaw!, stderr, out var parsedMode))
            {
                failed = true;
                return true;
            }

            target.FmodXorMode = parsedMode;
            return true;
        }

        return false;
    }

    private static bool TryParseFmodXorMode(string raw, TextWriter stderr, out FmodFsbCipherMode mode)
    {
        mode = FmodFsbCipherMode.Auto;
        string trimmed = raw.Trim();
        if (string.Equals(trimmed, "auto", StringComparison.OrdinalIgnoreCase))
        {
            mode = FmodFsbCipherMode.Auto;
            return true;
        }
        if (string.Equals(trimmed, "plain", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "plainXor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "plain_xor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "xor", StringComparison.OrdinalIgnoreCase))
        {
            mode = FmodFsbCipherMode.PlainXor;
            return true;
        }
        if (string.Equals(trimmed, "bitreverse", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "bitReversedKeyXor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "bit_reversed_key_xor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "fsb5", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "fmod", StringComparison.OrdinalIgnoreCase))
        {
            mode = FmodFsbCipherMode.BitReversedKeyXor;
            return true;
        }
        if (string.Equals(trimmed, "bitreversedata", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "bitReversedDataXor", StringComparison.OrdinalIgnoreCase)
            || string.Equals(trimmed, "bit_reversed_data_xor", StringComparison.OrdinalIgnoreCase))
        {
            mode = FmodFsbCipherMode.BitReversedDataXor;
            return true;
        }

        stderr.WriteLine($"Error: invalid --fmod-xor-mode '{raw}'. Supported: auto, plain, bitreverse (or bitreversedata).");
        return false;
    }

    private static bool TryBuildEffectiveKeyProfiles(
        MiddlewareKeyCliArgs keyArgs,
        TextWriter stderr,
        out ExternalMiddlewareKeyProfileSet? effectiveProfiles,
        out int exitCode)
    {
        effectiveProfiles = null;
        exitCode = CliRunner.ExitSuccess;

        if (!string.IsNullOrWhiteSpace(keyArgs.KeyProfilePath))
        {
            if (!File.Exists(keyArgs.KeyProfilePath))
            {
                stderr.WriteLine($"Error: key profile file does not exist: '{keyArgs.KeyProfilePath}'.");
                exitCode = CliRunner.ExitRuntimeError;
                return false;
            }

            if (!ExternalMiddlewareKeyProfileSet.TryLoadFromFile(keyArgs.KeyProfilePath, out var loaded, out string? loadErr) || loaded == null)
            {
                stderr.WriteLine($"Error: failed to load --key-profile '{keyArgs.KeyProfilePath}': {loadErr}");
                exitCode = CliRunner.ExitInvalidArguments;
                return false;
            }

            effectiveProfiles = loaded;
        }

        if (keyArgs.DecryptionKey.HasValue)
        {
            var hcaProfile = new CriwareHcaKeyProfile
            {
                Name = "cli",
                Pattern = "*",
                KeyCode = keyArgs.DecryptionKey.Value,
                SubKey = keyArgs.HcaSubkey
            };
            effectiveProfiles = (effectiveProfiles ?? ExternalMiddlewareKeyProfileSet.Empty).WithCriwareHcaKey(hcaProfile);
        }
        else if (keyArgs.HcaSubkey.HasValue)
        {
            if (effectiveProfiles == null || effectiveProfiles.CriwareHcaKeys.Count == 0)
            {
                stderr.WriteLine("Error: --hca-subkey requires --key or a --key-profile containing CRIWARE HCA keys.");
                exitCode = CliRunner.ExitInvalidArguments;
                return false;
            }

            var updatedHca = effectiveProfiles.CriwareHcaKeys
                .Select(k => new CriwareHcaKeyProfile
                {
                    Name = k.Name,
                    Pattern = k.Pattern,
                    KeyCode = k.KeyCode,
                    SubKey = keyArgs.HcaSubkey.Value,
                    CipherType = k.CipherType
                })
                .ToArray();
            effectiveProfiles = new ExternalMiddlewareKeyProfileSet(updatedHca, effectiveProfiles.FmodFsbKeys);
        }

        if (!string.IsNullOrEmpty(keyArgs.FmodKey))
        {
            var fmodProfile = new FmodFsbKeyProfile
            {
                Name = "cli",
                Pattern = "*",
                FsbKey = keyArgs.FmodKey,
                CipherMode = keyArgs.FmodXorMode ?? FmodFsbCipherMode.Auto
            };
            effectiveProfiles = (effectiveProfiles ?? ExternalMiddlewareKeyProfileSet.Empty).WithFmodFsbKey(fmodProfile);
        }
        else if (keyArgs.FmodXorMode.HasValue && keyArgs.FmodXorMode.Value != FmodFsbCipherMode.Auto)
        {
            if (effectiveProfiles != null && effectiveProfiles.FmodFsbKeys.Count > 0)
            {
                var updatedFmod = effectiveProfiles.FmodFsbKeys
                    .Select(k => new FmodFsbKeyProfile
                    {
                        Name = k.Name,
                        Pattern = k.Pattern,
                        FsbKey = k.FsbKey,
                        RawKeyBytes = k.RawKeyBytes,
                        CipherMode = keyArgs.FmodXorMode.Value
                    })
                    .ToArray();
                effectiveProfiles = new ExternalMiddlewareKeyProfileSet(effectiveProfiles.CriwareHcaKeys, updatedFmod);
            }
        }

        return true;
    }

    private static bool TryParseDecryptionKey(string raw, TextWriter stderr, out ulong key)
    {
        if (!ExternalMiddlewareKeyProfileSet.TryParseUInt64Key(raw, out key))
        {
            stderr.WriteLine($"Error: invalid --key value '{raw}'. Expected unsigned 64-bit integer or hex (e.g. 0x0123456789ABCDEF).");
            return false;
        }

        return true;
    }

    private static object ProjectResourceSummary(ExternalResourceDescriptor res) => new
    {
        resourceId = res.ResourceId,
        moduleId = res.ModuleId,
        formatId = res.FormatId,
        displayName = res.DisplayName,
        kind = res.Kind,
        filePath = res.FilePath,
        relativePath = res.RelativePath,
        fileSizeBytes = res.FileSizeBytes,
        detectionConfidence = res.DetectionConfidence,
        streamCount = res.Streams.Count,
        decodableStreamCount = res.Streams.Count(s => s.IsDecodable && !s.IsEncrypted),
        eventCount = res.Events.Count,
        isEncrypted = res.IsEncrypted,
        protectionStatus = res.ProtectionStatus,
        companionPaths = res.CompanionPaths
    };

    private static int CountDistinctExportedFiles(ExternalExportResult result)
    {
        var files = new HashSet<string>(SafePathValidator.PathComparer);
        for (int i = 0; i < result.Streams.Count; i++)
        {
            var st = result.Streams[i];
            if (st.Exported && !string.IsNullOrWhiteSpace(st.OutputPath))
            {
                files.Add(Path.GetFullPath(st.OutputPath));
            }
        }

        if (!string.IsNullOrWhiteSpace(result.MetadataSidecarPath))
        {
            files.Add(Path.GetFullPath(result.MetadataSidecarPath));
        }

        return files.Count;
    }

    private static bool TryParseFormat(
        string raw,
        bool allowJsonl,
        TextWriter stderr,
        out MiddlewareOutputFormat format)
    {
        switch (raw.ToLowerInvariant())
        {
            case "text":
                format = MiddlewareOutputFormat.Text;
                return true;
            case "json":
                format = MiddlewareOutputFormat.Json;
                return true;
            case "jsonl" when allowJsonl:
            case "ndjson" when allowJsonl:
                format = MiddlewareOutputFormat.Jsonl;
                return true;
            default:
                format = MiddlewareOutputFormat.Text;
                string supported = allowJsonl ? "text, json, jsonl, ndjson" : "text, json";
                stderr.WriteLine($"Error: unsupported format '{raw}'. Supported: {supported}.");
                return false;
        }
    }

    private static bool TryValidatePathSyntax(
        string rawPath,
        string role,
        TextWriter stderr,
        out string fullPath)
    {
        fullPath = string.Empty;
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            stderr.WriteLine($"Error: {role} path cannot be empty.");
            return false;
        }

        for (int i = 0; i < rawPath.Length; i++)
        {
            char ch = rawPath[i];
            if (ch < 0x20 || ch == 0x7F)
            {
                stderr.WriteLine($"Error: {role} path contains control characters.");
                return false;
            }
        }

        try
        {
            fullPath = Path.GetFullPath(rawPath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            stderr.WriteLine($"Error: invalid {role} path '{rawPath}': {ex.Message}");
            return false;
        }

        string fileName = Path.GetFileName(fullPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
        if (!string.IsNullOrEmpty(fileName) && SafePathValidator.IsWindowsReservedDeviceName(fileName))
        {
            stderr.WriteLine($"Error: {role} path '{rawPath}' uses reserved device name '{fileName}'.");
            return false;
        }

        return true;
    }
}
