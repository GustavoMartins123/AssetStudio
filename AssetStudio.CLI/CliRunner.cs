using AssetStudio.BatchExport;
using AssetStudio.Editing;
using AssetStudio.Models;
using AssetStudio.Scheduling;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.CLI
{
    public static partial class CliRunner
    {
        public const int ExitSuccess = 0;
        public const int ExitRuntimeError = 1;
        public const int ExitInvalidArguments = 2;
        public const int ExitPartialFailure = 3;
        public const int ExitCancelled = 130;

        internal static readonly JsonSerializerOptions JsonIndentedOptions = new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        internal static readonly JsonSerializerOptions JsonCompactOptions = new JsonSerializerOptions
        {
            WriteIndented = false,
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        };

        private static readonly AsyncLocal<IReadOnlyList<string>?> AmbientTypeTreeSchemaPaths = new();
        private static readonly AsyncLocal<DecryptionOptions?> AmbientDecryptionOptions = new();
        private static readonly AsyncLocal<StrongBox<bool>?> AmbientDecryptionLoaded = new();

        private static bool IsCoreInputCommand(string command) =>
            command.ToLowerInvariant() is "scan" or "list" or "inspect" or "export" or "batch-export"
                or "export-scene" or "export-object" or "extract-bundle" or "deps" or "impact"
                or "snapshot" or "compare" or "diff" or "compute";

        internal static void EnsurePendingDecryptionLoaded(string? inputPath)
        {
            var options = AmbientDecryptionOptions.Value;
            var loadedFlag = AmbientDecryptionLoaded.Value;
            if (options == null || loadedFlag == null || loadedFlag.Value)
            {
                return;
            }

            loadedFlag.Value = true;
            CliDecryption.LoadForPath(options, inputPath);
        }

        private enum OutputFormat
        {
            Text,
            Json,
            Jsonl,
            Ndjson,
            Csv
        }

        private sealed record ScanFileRow(
            string Path,
            string Kind,
            long Size,
            string? BundleSignature,
            string? BundleUnityVersion);

        private sealed record ListAssetRow(
            long PathId,
            string Type,
            int ClassId,
            string Name,
            string Container,
            string SourceFile,
            long ByteSize,
            string UnityVersion,
            string OriginalPath,
            long FullSize);

        public static int Run(string[] args, TextWriter stdout, TextWriter stderr)
            => Run(args, stdout, stderr, CancellationToken.None);

        public static int Run(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
        {
            if (stdout == null) throw new ArgumentNullException(nameof(stdout));
            if (stderr == null) throw new ArgumentNullException(nameof(stderr));

            if (args == null || args.Length == 0)
            {
                stderr.WriteLine("Error: missing command.");
                PrintUsage(stderr);
                return ExitInvalidArguments;
            }

            string command = args[0];
            if (IsHelpToken(command) || string.Equals(command, "help", StringComparison.OrdinalIgnoreCase))
            {
                PrintUsage(stdout);
                return ExitSuccess;
            }

            if (string.Equals(command, "--version", StringComparison.Ordinal) || string.Equals(command, "-v", StringComparison.Ordinal))
            {
                var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
                stdout.WriteLine($"AssetStudio.CLI v{identity.DisplayVersion}");
                return ExitSuccess;
            }

            string[] subArgs = args.Skip(1).ToArray();
            if (subArgs.Any(IsHelpToken))
            {
                if (string.Equals(command, "batch-export", StringComparison.OrdinalIgnoreCase))
                {
                    CliBatchExportCommand.PrintHelp(stdout);
                }
                else if (string.Equals(command, CliSceneExport.CommandName, StringComparison.OrdinalIgnoreCase))
                {
                    CliSceneExport.PrintHelp(stdout);
                }
                else if (string.Equals(command, CliSceneExport.UnityRoundtripCommandName, StringComparison.OrdinalIgnoreCase))
                {
                    CliSceneExport.PrintUnityRoundtripHelp(stdout);
                }
                else if (string.Equals(command, "export-object", StringComparison.OrdinalIgnoreCase))
                {
                    PrintObjectExportHelp(stdout);
                }
                else if (string.Equals(command, "extract-bundle", StringComparison.OrdinalIgnoreCase))
                {
                    PrintExtractBundleHelp(stdout);
                }
                else if (CliUpdateCommand.TryPrintCommandHelp(command, stdout))
                {
                    return ExitSuccess;
                }
                else if (CliExternalMiddlewareCommands.TryPrintCommandHelp(command, stdout)
                    || CliAddressablesCommands.TryPrintCommandHelp(command, stdout)
                    || CliPluginCommands.TryPrintCommandHelp(command, stdout)
                    || CliProfileCommands.TryPrintCommandHelp(command, stdout)
                    || CliRecipeRunner.TryPrintCommandHelp(command, stdout)
                    || CliTransactionalEditCommands.TryPrintCommandHelp(command, stdout)
                    || CliDiagnosticReportCommands.TryPrintCommandHelp(command, stdout)
                    || CliComputeShaderCommands.TryPrintCommandHelp(command, subArgs, stdout))
                {
                    return ExitSuccess;
                }
                else if (!CliAnalysisCommands.TryPrintCommandHelp(command, subArgs, stdout))
                {
                    PrintUsage(stdout);
                }
                return ExitSuccess;
            }

            if (!CliPerformanceDiagnostics.TryExtractOption(subArgs, stderr, out subArgs, out string? perfReportPath))
            {
                return ExitInvalidArguments;
            }

            if (perfReportPath == null)
            {
                return DispatchCommand(command, subArgs, stdout, stderr, cancellationToken);
            }

            int exitCode = ExitRuntimeError;
            using (var perfScope = CliPerformanceDiagnostics.BeginScope(perfReportPath))
            {
                try
                {
                    exitCode = DispatchCommand(command, subArgs, stdout, stderr, cancellationToken);
                }
                finally
                {
                    if (!perfScope.CompleteAndExport(stderr) && exitCode == ExitSuccess)
                    {
                        exitCode = ExitRuntimeError;
                    }
                }
            }

            return exitCode;
        }

        private static int DispatchCommand(string command, string[] subArgs, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
        {
            if (CliExternalMiddlewareCommands.TryDispatch(command, subArgs, stdout, stderr, cancellationToken, out int middlewareExitCode))
            {
                return middlewareExitCode;
            }

            if (CliPluginCommands.TryDispatch(command, subArgs, stdout, stderr, cancellationToken, out int pluginsExitCode))
            {
                return pluginsExitCode;
            }

            if (CliProfileCommands.TryDispatch(command, subArgs, stdout, stderr, cancellationToken, out int profilesExitCode))
            {
                return profilesExitCode;
            }

            if (CliRecipeRunner.TryDispatch(command, subArgs, stdout, stderr, cancellationToken, out int recipeExitCode))
            {
                return recipeExitCode;
            }

            if (CliTransactionalEditCommands.TryDispatch(command, subArgs, stdout, stderr, cancellationToken, out int txEditExitCode))
            {
                return txEditExitCode;
            }

            if (CliDiagnosticReportCommands.TryDispatch(command, subArgs, stdout, stderr, cancellationToken, out int diagExitCode))
            {
                return diagExitCode;
            }

            if (string.Equals(command, "capture-keys", StringComparison.OrdinalIgnoreCase))
            {
                return CliKeyCapture.Run(subArgs, stdout, stderr, cancellationToken);
            }

            if (CliUpdateCommand.TryDispatch(command, subArgs, stdout, stderr, cancellationToken, out int updateExitCode))
            {
                return updateExitCode;
            }

            if (string.Equals(command, "edit-text", StringComparison.OrdinalIgnoreCase))
                return CliTextEditing.Run(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "edit-texture", StringComparison.OrdinalIgnoreCase))
                return CliAssetEditing.RunEditTexture(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "edit-monobehaviour", StringComparison.OrdinalIgnoreCase))
                return CliAssetEditing.RunEditMonoBehaviour(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "edit-mesh", StringComparison.OrdinalIgnoreCase))
                return CliAssetEditing.RunEditMesh(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "edit-material", StringComparison.OrdinalIgnoreCase))
                return CliModdingCommands.RunEditMaterial(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "edit-audio", StringComparison.OrdinalIgnoreCase))
                return CliModdingCommands.RunEditAudio(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "edit-animation", StringComparison.OrdinalIgnoreCase))
                return CliModdingCommands.RunEditAnimation(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "edit-batch", StringComparison.OrdinalIgnoreCase))
                return CliBatchEditing.Run(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "mod-pack", StringComparison.OrdinalIgnoreCase))
                return CliModdingCommands.RunModPack(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "mod-validate", StringComparison.OrdinalIgnoreCase))
                return CliModdingCommands.RunModValidate(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "mod-apply", StringComparison.OrdinalIgnoreCase))
                return CliModdingCommands.RunModApply(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "mod-restore", StringComparison.OrdinalIgnoreCase))
                return CliModdingCommands.RunModRestore(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "mod-conflicts", StringComparison.OrdinalIgnoreCase))
                return CliModdingCommands.RunModConflicts(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "mod-history", StringComparison.OrdinalIgnoreCase))
                return CliModdingCommands.RunModHistory(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, "update-catalog", StringComparison.OrdinalIgnoreCase))
                return CliAssetEditing.RunUpdateCatalog(subArgs, stdout, stderr, cancellationToken);

            if (CliAddressablesCommands.TryDispatch(command, subArgs, stdout, stderr, cancellationToken, out int addressablesExitCode))
            {
                return addressablesExitCode;
            }

            if (string.Equals(command, "export-live2d", StringComparison.OrdinalIgnoreCase))
                return CliLive2DExport.Run(subArgs, stdout, stderr, cancellationToken);

            if (string.Equals(command, CliSceneExport.UnityRoundtripCommandName, StringComparison.OrdinalIgnoreCase))
                return CliSceneExport.RunUnityRoundtrip(subArgs, stdout, stderr, cancellationToken);

            if (!IsCoreInputCommand(command))
            {
                return InvalidArg(stderr, $"Unknown command '{command}'.");
            }

            if (!CliDecryption.TryExtractOptions(subArgs, stderr, out string[] remaining, out DecryptionOptions decryptionOptions))
            {
                return ExitInvalidArguments;
            }

            if (!CliModdingCommands.TryExtractTypeTreeOptions(remaining, stderr, out remaining, out var typeTreeSchemaPaths))
            {
                return ExitInvalidArguments;
            }

            subArgs = CliCaching.RemoveOption(remaining, out bool useDecompressionCache);

            var previousSchemas = AmbientTypeTreeSchemaPaths.Value;
            var previousDecryptionOptions = AmbientDecryptionOptions.Value;
            var previousDecryptionLoaded = AmbientDecryptionLoaded.Value;
            AmbientTypeTreeSchemaPaths.Value = typeTreeSchemaPaths;
            AmbientDecryptionOptions.Value = decryptionOptions;
            AmbientDecryptionLoaded.Value = new StrongBox<bool>(false);
            try
            {
                if (CliComputeShaderCommands.TryDispatch(command, subArgs, stdout, stderr, useDecompressionCache, cancellationToken, out int computeExitCode))
                {
                    return computeExitCode;
                }

                return command.ToLowerInvariant() switch
                {
                    "scan" => RunScan(subArgs, stdout, stderr, cancellationToken),
                    "list" => RunList(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "inspect" => RunInspect(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "export" => RunExport(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "batch-export" => CliBatchExportCommand.Run(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "export-scene" => CliSceneExport.Run(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "export-object" => RunObjectExport(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "extract-bundle" => RunExtractBundle(subArgs, stdout, stderr, cancellationToken),
                    "deps" => CliAnalysisCommands.RunDeps(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "impact" => CliAnalysisCommands.RunImpact(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "snapshot" => CliAnalysisCommands.RunSnapshot(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "compare" or "diff" => CliAnalysisCommands.RunCompare(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    _ => InvalidArg(stderr, $"Unknown command '{command}'.")
                };
            }
            finally
            {
                AmbientTypeTreeSchemaPaths.Value = previousSchemas;
                AmbientDecryptionOptions.Value = previousDecryptionOptions;
                AmbientDecryptionLoaded.Value = previousDecryptionLoaded;
            }
        }

        private static int RunScan(string[] args, TextWriter stdout, TextWriter stderr, CancellationToken cancellationToken)
        {
            string? targetPath = null;
            OutputFormat format = OutputFormat.Text;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                        || !TryParseOutputFormat(val!, allowStructuredTables: true, stderr, out format))
                    {
                        return ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    format = OutputFormat.Json;
                }
                else if (arg.StartsWith('-'))
                {
                    return InvalidArg(stderr, $"Unknown option '{arg}' for 'scan'.");
                }
                else if (targetPath == null)
                {
                    targetPath = arg;
                }
                else
                {
                    return InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'scan'.");
                }
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return InvalidArg(stderr, "Missing required <path> argument for 'scan'.");
            }

            if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
            {
                stderr.WriteLine($"Error: path does not exist: {targetPath}");
                return ExitRuntimeError;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                EnsurePendingDecryptionLoaded(targetPath);
                ProjectScanResult scanResult = Directory.Exists(targetPath)
                    ? ProjectScanner.ScanFolder(targetPath, cancellationToken)
                    : ScanSingleFile(targetPath);
                cancellationToken.ThrowIfCancellationRequested();

                var rows = scanResult.Files
                    .OrderBy(f => f.Path, StringComparer.Ordinal)
                    .Select(f => new ScanFileRow(
                        f.Path,
                        f.Kind.ToString(),
                        f.Size,
                        f.BundleSignature,
                        f.BundleUnityVersion))
                    .ToList();

                switch (format)
                {
                    case OutputFormat.Text:
                        stdout.WriteLine($"Root: {scanResult.RootPath}");
                        stdout.WriteLine(
                            $"Files: {scanResult.TotalFiles} | Bytes: {scanResult.TotalBytes} | " +
                            $"Bundles: {scanResult.UnityBundleCount} | Serialized: {scanResult.SerializedFileCount} | " +
                            $"Resources: {scanResult.ResourceFileCount} | Encrypted: {scanResult.EncryptedFileCount} | " +
                            $"Other: {scanResult.OtherFileCount} | Coverage: {scanResult.CoveragePercent.ToString("0.0", CultureInfo.InvariantCulture)}%");
                        foreach (var row in rows)
                        {
                            string extra = string.IsNullOrEmpty(row.BundleSignature)
                                ? string.Empty
                                : $" [{row.BundleSignature} {row.BundleUnityVersion}]";
                            stdout.WriteLine($"{row.Kind,-14} {row.Size,12}  {row.Path}{extra}");
                        }
                        break;
                    case OutputFormat.Json:
                        var payload = new
                        {
                            schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                            rootPath = scanResult.RootPath,
                            totalFiles = scanResult.TotalFiles,
                            totalBytes = scanResult.TotalBytes,
                            unityBundleCount = scanResult.UnityBundleCount,
                            serializedFileCount = scanResult.SerializedFileCount,
                            resourceFileCount = scanResult.ResourceFileCount,
                            encryptedFileCount = scanResult.EncryptedFileCount,
                            otherFileCount = scanResult.OtherFileCount,
                            errorCount = scanResult.ErrorCount,
                            coveragePercent = scanResult.CoveragePercent,
                            files = rows
                        };
                        CliStructuredJson.WriteJsonLine(stdout, payload, JsonIndentedOptions);
                        break;
                    case OutputFormat.Jsonl:
                        using (var jsonlWriter = new CliNdjsonWriter(stdout, JsonCompactOptions, leaveOpen: true))
                        {
                            foreach (var row in rows)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                jsonlWriter.WriteRawLine(row);
                            }
                        }
                        break;
                    case OutputFormat.Ndjson:
                        using (var ndjsonWriter = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true))
                        {
                            foreach (var row in rows)
                            {
                                cancellationToken.ThrowIfCancellationRequested();
                                ndjsonWriter.WriteRecord("file", row);
                            }
                            ndjsonWriter.WriteSummary(
                                new
                                {
                                    rootPath = scanResult.RootPath,
                                    totalFiles = scanResult.TotalFiles,
                                    totalBytes = scanResult.TotalBytes,
                                    unityBundleCount = scanResult.UnityBundleCount,
                                    serializedFileCount = scanResult.SerializedFileCount,
                                    resourceFileCount = scanResult.ResourceFileCount,
                                    encryptedFileCount = scanResult.EncryptedFileCount,
                                    otherFileCount = scanResult.OtherFileCount,
                                    errorCount = scanResult.ErrorCount,
                                    coveragePercent = scanResult.CoveragePercent
                                },
                                command: "scan",
                                status: "Completed",
                                exitCode: ExitSuccess);
                        }
                        break;
                    case OutputFormat.Csv:
                        stdout.WriteLine("path,kind,size,bundleSignature,bundleUnityVersion");
                        foreach (var row in rows)
                        {
                            stdout.WriteLine(string.Join(",",
                                EscapeCsv(row.Path),
                                EscapeCsv(row.Kind),
                                row.Size.ToString(CultureInfo.InvariantCulture),
                                EscapeCsv(row.BundleSignature ?? string.Empty),
                                EscapeCsv(row.BundleUnityVersion ?? string.Empty)));
                        }
                        break;
                }

                return ExitSuccess;
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Scan cancelled.");
                return ExitCancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Read, $"Error scanning '{targetPath}'"));
                return ExitRuntimeError;
            }
        }

        private static ProjectScanResult ScanSingleFile(string filePath)
        {
            string fullPath = Path.GetFullPath(filePath);
            var info = new FileInfo(fullPath);
            ProjectFileKind kind = ProjectFileKind.Other;
            string? bundleSig = null;
            uint bundleVer = 0;
            string? bundleUnityVer = null;
            string? appliedProvider = null;

            using (var reader = new FileReader(fullPath))
            {
                appliedProvider = reader.AppliedDecryptionProvider;
                switch (reader.FileType)
                {
                    case FileType.BundleFile:
                        kind = ProjectFileKind.UnityBundle;
                        try
                        {
                            using var bundle = new BundleFile(reader);
                            bundleSig = bundle.m_Header.signature;
                            bundleVer = bundle.m_Header.version;
                            bundleUnityVer = bundle.m_Header.unityRevision;
                        }
                        catch
                        {
                            // Keep UnityBundle classification even if header detail probe fails.
                        }
                        break;
                    case FileType.AssetsFile:
                        kind = ProjectFileKind.SerializedFile;
                        break;
                    case FileType.ResourceFile:
                        kind = ProjectFileKind.ResourceFile;
                        break;
                    default:
                        if (reader.EncryptionBarrier != null)
                        {
                            kind = ProjectFileKind.Encrypted;
                        }
                        break;
                }
            }

            var scanned = new ScannedFileInfo(
                fullPath,
                info.Length,
                kind,
                info.LastWriteTimeUtc.Ticks,
                contentSampleHash: 0,
                appliedDecryptionProvider: appliedProvider);

            // ScannedFileInfo setters for bundle metadata are internal to AssetStudio; expose via ProjectScanResult.
            _ = bundleSig;
            _ = bundleVer;
            _ = bundleUnityVer;
            return new ProjectScanResult(Path.GetDirectoryName(fullPath) ?? fullPath, new[] { scanned });
        }

        private static int RunList(string[] args, TextWriter stdout, TextWriter stderr, bool useDecompressionCache, CancellationToken cancellationToken)
        {
            string? targetPath = null;
            ClassIDType? typeFilter = null;
            string? nameFilter = null;
            string? fileFilter = null;
            long? pathId = null;
            bool displayAll = true;
            OutputFormat format = OutputFormat.Text;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--type", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--type", stderr, out string? val)
                        || !TryParseClassId(val!, stderr, out var parsedType))
                    {
                        return ExitInvalidArguments;
                    }
                    typeFilter = parsedType;
                }
                else if (string.Equals(arg, "--filter", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--filter", stderr, out nameFilter))
                    {
                        return ExitInvalidArguments;
                    }
                }
                else if (arg == "--file")
                {
                    if (!TryReadOptionValue(args, ref i, arg, stderr, out fileFilter))
                    {
                        return ExitInvalidArguments;
                    }
                    if (string.IsNullOrWhiteSpace(fileFilter) || fileFilter.StartsWith("--", StringComparison.Ordinal))
                    {
                        return InvalidArg(stderr, $"Expected a value for {arg}.");
                    }
                }
                else if (arg == "--path-id")
                {
                    if (!TryReadOptionValue(args, ref i, arg, stderr, out string? value)
                        || !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedPathId))
                    {
                        return InvalidArg(stderr, "Invalid --path-id value.");
                    }
                    pathId = parsedPathId;
                }
                else if (arg == "--exportable")
                {
                    displayAll = false;
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                        || !TryParseOutputFormat(val!, allowStructuredTables: true, stderr, out format))
                    {
                        return ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    format = OutputFormat.Json;
                }
                else if (arg.StartsWith('-'))
                {
                    return InvalidArg(stderr, $"Unknown option '{arg}' for 'list'.");
                }
                else if (targetPath == null)
                {
                    targetPath = arg;
                }
                else
                {
                    return InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'list'.");
                }
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return InvalidArg(stderr, "Missing required <path> argument for 'list'.");
            }

            if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
            {
                stderr.WriteLine($"Error: path does not exist: {targetPath}");
                return ExitRuntimeError;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var assetsManager = CreateHeadlessAssetsManager(useDecompressionCache, targetPath, stderr);
                try
                {
                    LoadPath(assetsManager, targetPath, cancellationToken);

                var types = typeFilter.HasValue ? new HashSet<ClassIDType> { typeFilter.Value } : null;
                if (format == OutputFormat.Ndjson)
                {
                    using var ndjsonWriter = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
                    long count = 0;
                    foreach (var item in SelectAssets(assetsManager, types, nameFilter, fileFilter, pathId, cancellationToken, displayAll, includeFullSize: true))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = new ListAssetRow(
                            item.PathID,
                            item.TypeString,
                            (int)item.Type,
                            item.Name,
                            item.Container,
                            item.Handle!.SerializedFileName,
                            item.Size,
                            item.Handle.UnityVersion,
                            item.Handle.OriginalPath,
                            item.FullSize);
                        ndjsonWriter.WriteRecord("asset", row);
                        count++;
                    }
                    ndjsonWriter.WriteSummary(
                        new
                        {
                            count,
                            input = targetPath
                        },
                        command: "list",
                        status: "Completed",
                        exitCode: ExitSuccess);
                    return ExitSuccess;
                }

                if (format == OutputFormat.Jsonl)
                {
                    using var jsonlWriter = new CliNdjsonWriter(stdout, JsonCompactOptions, leaveOpen: true);
                    foreach (var item in SelectAssets(assetsManager, types, nameFilter, fileFilter, pathId, cancellationToken, displayAll, includeFullSize: true))
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        var row = new ListAssetRow(
                            item.PathID,
                            item.TypeString,
                            (int)item.Type,
                            item.Name,
                            item.Container,
                            item.Handle!.SerializedFileName,
                            item.Size,
                            item.Handle.UnityVersion,
                            item.Handle.OriginalPath,
                            item.FullSize);
                        jsonlWriter.WriteRawLine(row);
                    }
                    return ExitSuccess;
                }

                var rows = SelectAssets(assetsManager, types, nameFilter, fileFilter, pathId, cancellationToken, displayAll, includeFullSize: true)
                    .Select(item => new ListAssetRow(
                        item.PathID,
                        item.TypeString,
                        (int)item.Type,
                        item.Name,
                        item.Container,
                        item.Handle!.SerializedFileName,
                        item.Size,
                        item.Handle.UnityVersion,
                        item.Handle.OriginalPath,
                        item.FullSize))
                    .OrderBy(row => row.SourceFile, StringComparer.Ordinal)
                    .ThenBy(row => row.PathId)
                    .ThenBy(row => row.Type, StringComparer.Ordinal)
                    .ThenBy(row => row.Name, StringComparer.Ordinal)
                    .ThenBy(row => row.OriginalPath, StringComparer.Ordinal)
                    .ToList();

                cancellationToken.ThrowIfCancellationRequested();
                switch (format)
                {
                    case OutputFormat.Text:
                        stdout.WriteLine($"Assets: {rows.Count}");
                        foreach (var row in rows)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            string containerPart = string.IsNullOrEmpty(row.Container) ? string.Empty : $" container={row.Container}";
                            stdout.WriteLine($"[{row.PathId}] {row.Type,-16} {row.Name} ({row.SourceFile}, {row.FullSize} B){containerPart}");
                        }
                        break;
                    case OutputFormat.Json:
                        CliStructuredJson.WriteJsonLine(stdout, new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, count = rows.Count, assets = rows }, JsonIndentedOptions);
                        break;
                    case OutputFormat.Csv:
                        stdout.WriteLine("pathId,type,classId,name,container,sourceFile,byteSize,unityVersion,originalPath,fullSize");
                        foreach (var row in rows)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            stdout.WriteLine(string.Join(",",
                                row.PathId.ToString(CultureInfo.InvariantCulture),
                                EscapeCsv(row.Type),
                                row.ClassId.ToString(CultureInfo.InvariantCulture),
                                EscapeCsv(row.Name),
                                EscapeCsv(row.Container),
                                EscapeCsv(row.SourceFile),
                                row.ByteSize.ToString(CultureInfo.InvariantCulture),
                                EscapeCsv(row.UnityVersion),
                                EscapeCsv(row.OriginalPath),
                                row.FullSize.ToString(CultureInfo.InvariantCulture)));
                        }
                        break;
                }

                return ExitSuccess;
                }
                finally
                {
                    CliPerformanceDiagnostics.CaptureManagerIfActive(assetsManager);
                }
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("List cancelled.");
                return ExitCancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Read, $"Error listing '{targetPath}'"));
                return ExitRuntimeError;
            }
        }

        private static int RunInspect(string[] args, TextWriter stdout, TextWriter stderr, bool useDecompressionCache, CancellationToken cancellationToken)
        {
            string? targetPath = null;
            long? pathId = null;
            string? fileFilter = null;
            OutputFormat format = OutputFormat.Text;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--path-id", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--path-id", stderr, out string? val)
                        || !long.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsedId))
                    {
                        return InvalidArg(stderr, $"Invalid --path-id value.");
                    }
                    pathId = parsedId;
                }
                else if (string.Equals(arg, "--file", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--file", stderr, out fileFilter))
                    {
                        return ExitInvalidArguments;
                    }
                    if (string.IsNullOrWhiteSpace(fileFilter) || fileFilter.StartsWith("--", StringComparison.Ordinal))
                    {
                        return InvalidArg(stderr, "Expected a value for --file.");
                    }
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                        || !TryParseOutputFormat(val!, allowStructuredTables: false, stderr, out format))
                    {
                        return ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    format = OutputFormat.Json;
                }
                else if (arg.StartsWith('-'))
                {
                    return InvalidArg(stderr, $"Unknown option '{arg}' for 'inspect'.");
                }
                else if (targetPath == null)
                {
                    targetPath = arg;
                }
                else
                {
                    return InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'inspect'.");
                }
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return InvalidArg(stderr, "Missing required <path> argument for 'inspect'.");
            }

            if (!pathId.HasValue)
            {
                return InvalidArg(stderr, "Missing required --path-id <id> option for 'inspect'.");
            }

            if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
            {
                stderr.WriteLine($"Error: path does not exist: {targetPath}");
                return ExitRuntimeError;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var assetsManager = CreateHeadlessAssetsManager(useDecompressionCache, targetPath, stderr);
                try
                {
                    LoadPath(assetsManager, targetPath, cancellationToken);

                var matches = SelectAssets(assetsManager, null, null, fileFilter, pathId, cancellationToken, includeFullSize: true)
                    .Take(2)
                    .ToList();

                if (matches.Count == 0)
                {
                    stderr.WriteLine($"Error: asset with PathID {pathId.Value} not found.");
                    return ExitRuntimeError;
                }
                if (matches.Count > 1)
                {
                    stderr.WriteLine($"Error: PathID {pathId.Value} matches multiple assets. Specify --file or narrow the input to a single source.");
                    return ExitRuntimeError;
                }

                var item = matches[0];
                var handle = item.Handle!;
                if (handle.SourceFile is not { } file || !file.ObjectInfoDic.TryGetValue(handle.PathID, out var info))
                    throw new InvalidDataException($"Missing serialized metadata for PathID {handle.PathID}.");
                string? typeTreeDump = file.DumpObject(info);
                bool hasTypeTree = typeTreeDump != null;
                var formatProfile = UnityFormatProfile.FromSerializedFile(file);
                uint serializedFormatVersion = (uint)file.header.m_Version;
                string endianness = formatProfile.IsBigEndian ? "BigEndian" : "LittleEndian";
                AssetEditCapabilityAssessment editAssessment = AssetEditCapabilityRegistry.Default.AssessSerializedFileObject(file, info);

                cancellationToken.ThrowIfCancellationRequested();
                if (format == OutputFormat.Json)
                {
                    var payload = new
                    {
                        schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                        pathId = handle.PathID,
                        name = item.Name,
                        type = item.TypeString,
                        classId = (int)item.Type,
                        sourceFile = handle.SerializedFileName,
                        originalPath = handle.OriginalPath,
                        container = item.Container,
                        byteStart = handle.ByteStart,
                        byteSize = handle.ByteSize,
                        fullSize = item.FullSize,
                        unityVersion = handle.UnityVersion,
                        serializedFormatVersion,
                        endianness,
                        editCapability = new
                        {
                            supportLevel = editAssessment.SupportLevel.ToString(),
                            canWrite = editAssessment.CanWrite,
                            reason = editAssessment.Reason
                        },
                        hasTypeTree,
                        typeTreeDump
                    };
                    CliStructuredJson.WriteJsonLine(stdout, payload, JsonIndentedOptions);
                }
                else
                {
                    stdout.WriteLine($"PathID:       {handle.PathID}");
                    stdout.WriteLine($"Name:         {item.Name}");
                    stdout.WriteLine($"Type:         {item.TypeString} ({(int)item.Type})");
                    stdout.WriteLine($"SourceFile:   {handle.SerializedFileName}");
                    stdout.WriteLine($"OriginalPath: {handle.OriginalPath}");
                    if (!string.IsNullOrEmpty(item.Container))
                    {
                        stdout.WriteLine($"Container:    {item.Container}");
                    }
                    stdout.WriteLine($"ByteRange:    {handle.ByteStart}..{handle.ByteStart + handle.ByteSize} ({handle.ByteSize} bytes)");
                    if (item.FullSize != handle.ByteSize)
                    {
                        stdout.WriteLine($"FullSize:     {item.FullSize} bytes");
                    }
                    stdout.WriteLine($"UnityVersion: {handle.UnityVersion}");
                    stdout.WriteLine($"FormatVer:    {serializedFormatVersion}");
                    stdout.WriteLine($"Endianness:   {endianness}");
                    stdout.WriteLine($"EditSupport:  {editAssessment.SupportLevel} ({editAssessment.Reason})");
                    stdout.WriteLine($"HasTypeTree:  {hasTypeTree}");
                    if (!string.IsNullOrEmpty(typeTreeDump))
                    {
                        stdout.WriteLine("--- TypeTree Dump ---");
                        stdout.WriteLine(typeTreeDump.TrimEnd());
                    }
                }

                return ExitSuccess;
                }
                finally
                {
                    CliPerformanceDiagnostics.CaptureManagerIfActive(assetsManager);
                }
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Inspect cancelled.");
                return ExitCancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Read, $"Error inspecting '{targetPath}'"));
                return ExitRuntimeError;
            }
        }

        private static int RunExport(string[] args, TextWriter stdout, TextWriter stderr, bool useDecompressionCache, CancellationToken cancellationToken)
        {
            string? targetPath = null;
            string? outputDir = null;
            string? nameFilter = null;
            string? serializedFileName = null;
            long? pathId = null;
            var requestedTypes = new HashSet<ClassIDType>();
            var options = new ExportOptionsState();
            bool dryRun = false;
            string? assembliesDir = null;
            string? reportPath = null;
            OutputFormat outputFormat = OutputFormat.Text;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, arg, stderr, out outputDir))
                    {
                        return ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--type", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--type", stderr, out string? typeVal))
                    {
                        return ExitInvalidArguments;
                    }

                    foreach (var token in typeVal!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (string.Equals(token, "all", StringComparison.OrdinalIgnoreCase))
                        {
                            requestedTypes.UnionWith(CliAssetExporter.AllTypes);
                            continue;
                        }

                        if (!TryParseExportableType(token, stderr, out var exportType))
                        {
                            return ExitInvalidArguments;
                        }
                        requestedTypes.Add(exportType);
                    }

                    if (requestedTypes.Count == 0)
                    {
                        return InvalidArg(stderr, "Empty --type filter.");
                    }
                }
                else if (arg == "--filter" || arg == "--file")
                {
                    if (!TryReadOptionValue(args, ref i, arg, stderr, out string? value)
                        || string.IsNullOrWhiteSpace(value) || value.StartsWith("--", StringComparison.Ordinal))
                        return InvalidArg(stderr, $"Expected a value for {arg}.");
                    if (arg == "--filter")
                        nameFilter = value;
                    else
                        serializedFileName = value;
                }
                else if (arg == "--path-id")
                {
                    if (!TryReadOptionValue(args, ref i, arg, stderr, out string? value)
                        || !long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long parsed))
                        return InvalidArg(stderr, "Invalid --path-id value.");
                    pathId = parsed;
                }
                else if (string.Equals(arg, "--image-format", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--image-format", stderr, out string? imgVal)
                        || !TryParseImageFormat(imgVal!, stderr, out var imageFormat))
                    {
                        return ExitInvalidArguments;
                    }
                    options.ConvertTextureFormat = imageFormat;
                }
                else if (string.Equals(arg, "--model-format", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--model-format", stderr, out string? modelVal))
                    {
                        return ExitInvalidArguments;
                    }

                    if (!CliAssetExporter.TryParseModelFormat(modelVal!, out var modelFormat))
                    {
                        return InvalidArg(stderr, $"Unsupported model format '{modelVal}'. Supported: glb, gltf, fbx.");
                    }
                    options.ModelFormat = modelFormat;
                }
                else if (arg == "--audio-mode")
                {
                    if (!TryReadOptionValue(args, ref i, arg, stderr, out string? audioMode))
                    {
                        return ExitInvalidArguments;
                    }

                    if (string.Equals(audioMode, "wav", StringComparison.OrdinalIgnoreCase))
                    {
                        options.ConvertAudio = true;
                    }
                    else if (string.Equals(audioMode, "preserve", StringComparison.OrdinalIgnoreCase))
                    {
                        options.ConvertAudio = false;
                    }
                    else
                    {
                        return InvalidArg(stderr, $"Unsupported audio mode '{audioMode}'. Supported: wav, preserve.");
                    }
                }
                else if (string.Equals(arg, "--assemblies", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--assemblies", stderr, out assembliesDir))
                    {
                        return ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--report", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--report", stderr, out reportPath))
                    {
                        return ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--format", stderr, out string? fmtVal)
                        || !TryParseOutputFormat(fmtVal!, allowStructuredTables: false, stderr, out outputFormat))
                    {
                        return ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    outputFormat = OutputFormat.Json;
                }
                else if (string.Equals(arg, "--dry-run", StringComparison.Ordinal))
                {
                    dryRun = true;
                }
                else if (arg.StartsWith('-'))
                {
                    return InvalidArg(stderr, $"Unknown option '{arg}' for 'export'.");
                }
                else if (targetPath == null)
                {
                    targetPath = arg;
                }
                else
                {
                    return InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'export'.");
                }
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return InvalidArg(stderr, "Missing required <path> argument for 'export'.");
            }

            if (string.IsNullOrWhiteSpace(outputDir))
            {
                return InvalidArg(stderr, "Missing required --output <dir> option for 'export'.");
            }

            if (pathId.HasValue != (serializedFileName != null))
                return InvalidArg(stderr, "Use --file and --path-id together to identify an asset.");

            bool hasSelection = pathId.HasValue || nameFilter != null;
            if (requestedTypes.Count == 0)
            {
                requestedTypes.UnionWith(CliAssetExporter.AllTypes);
            }

            bool structuredJsonStdout = outputFormat == OutputFormat.Json;
            if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
            {
                string missingMsg = $"path does not exist: {targetPath}";
                stderr.WriteLine($"Error: {missingMsg}");
                if (!string.IsNullOrWhiteSpace(reportPath) || structuredJsonStdout)
                {
                    var missingReport = CliExportAutomation.BuildFailureReport(
                        "CliExport",
                        targetPath,
                        outputDir,
                        "InputNotFound",
                        missingMsg,
                        elapsedMs: 0,
                        dryRun: dryRun);
                    if (!string.IsNullOrWhiteSpace(reportPath))
                    {
                        missingReport.WriteJson(reportPath);
                    }
                    if (structuredJsonStdout)
                    {
                        CliStructuredJson.WriteJsonLine(stdout, missingReport, ExportReport.JsonOptions);
                    }
                }
                return ExitRuntimeError;
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();
            string fullOutputRoot = string.Empty;
            var diagnostics = new List<ExportDiagnostic>();
            var missingDependencies = new HashSet<string>(StringComparer.Ordinal);
            int exportedCount = 0;
            int skippedCount = 0;
            int partialCount = 0;
            int failedCount = 0;
            int remainingCount = 1;
            var sync = new object();

            try
            {
                fullOutputRoot = Path.GetFullPath(outputDir);
                cancellationToken.ThrowIfCancellationRequested();

                using var assetsManager = CreateHeadlessAssetsManager(useDecompressionCache, targetPath, stderr);
                try
                {
                    LoadPath(assetsManager, targetPath, cancellationToken);
                    var selection = SelectAssets(assetsManager, requestedTypes, nameFilter, serializedFileName, pathId, cancellationToken,
                    onPresentationError: (handle, error) => RecordFailure(handle, handle.Name, error, partial: false, code: "ReadAssetPresentation"));
                var items = AssetExportService.OrderConvertedAssetsForExport(selection);
                cancellationToken.ThrowIfCancellationRequested();

                if (hasSelection && items.Count == 0 && failedCount == 0)
                    throw new InvalidDataException("No exportable asset matches the requested selection.");
                if (pathId.HasValue && items.Count + failedCount > 1)
                    throw new InvalidDataException($"Multiple assets match '{serializedFileName}' and PathID {pathId}. Specify the input bundle or serialized file.");

                remainingCount = items.Count;
                var modelHandles = items.Where(item => ContextualModelExport.CanExport(item.Type))
                    .Select(item => item.Handle!)
                    .ToArray();
                var modelHierarchy = modelHandles.Length == 0
                    ? null
                    : ContextualModelExport.PrepareHierarchy(assetsManager, modelHandles, cancellationToken);
                var currentItemExported = new AsyncLocal<StrongBox<bool>?>();
                using var context = new ExportConversionContext(assetsManager)
                {
                    CancellationToken = cancellationToken,
                    DryRun = dryRun,
                    OutputRoot = fullOutputRoot,
                    OverwriteExistingFiles = true,
                    FileExported = (item, path) =>
                    {
                        Interlocked.Increment(ref exportedCount);
                        if (currentItemExported.Value != null)
                        {
                            currentItemExported.Value.Value = true;
                        }
                        if (!structuredJsonStdout)
                        {
                            lock (sync)
                            {
                                stdout.WriteLine(dryRun
                                    ? $"[dry-run] {item.TypeString} {item.PathID} -> {path}"
                                    : $"Exported: {path}");
                            }
                        }
                    }
                };
                using var exporter = new CliAssetExporter(assembliesDir, stderr, diagnostics, missingDependencies);
                var assemblyLoaderLock = new object();

                int processedItems = 0;
                ExportCliItemsWithBoundedPipeline(
                    targetPath,
                    fullOutputRoot,
                    assetsManager,
                    items,
                    options,
                    context,
                    modelHierarchy,
                    exporter,
                    dryRun,
                    sync,
                    cancellationToken,
                    item =>
                    {
                        var exportedFlag = new StrongBox<bool>(false);
                        currentItemExported.Value = exportedFlag;
                        var handle = item.Handle!;
                        Object? asset = null;
                        try
                        {
                            asset = AssetExportService.ShouldSkipConvertedAsset(item) ? null : item.Asset;
                            var exportPath = AssetExportService.GetExportDirectory(fullOutputRoot, item, options.AssetGrouping);
                            bool converted;
                            if (asset != null && ContextualModelExport.CanExport(item.Type))
                            {
                                converted = ContextualModelExport.Export(
                                    item,
                                    exportPath,
                                    context,
                                    options,
                                    hierarchy: modelHierarchy,
                                    gltfStats: stats =>
                                    {
                                        lock (sync)
                                        {
                                            foreach (var diagnostic in stats.MaterialDiagnostics.Where(diagnostic => diagnostic.HasApproximations))
                                            {
                                                diagnostics.Add(diagnostic.ToExportDiagnostic(handle.SerializedFileName, item.PathID));
                                            }
                                        }
                                    });
                            }
                            else if (asset != null)
                            {
                                AssemblyLoader? loader;
                                lock (assemblyLoaderLock)
                                {
                                    loader = exporter.GetAssemblyLoader(item, dryRun);
                                }
                                converted = AssetExportService.ExportStandardConvertedAsset(item, exportPath, context, options, loader);
                            }
                            else
                            {
                                converted = false;
                            }

                            if (!converted)
                            {
                                lock (sync)
                                {
                                    exporter.RecordSkipped(item, asset);
                                }
                                Interlocked.Increment(ref skippedCount);
                            }
                        }
                        catch (Exception ex) when (asset is AudioClip && ex is (FileNotFoundException or DirectoryNotFoundException or EndOfStreamException))
                        {
                            lock (sync)
                            {
                                exporter.RecordSkipped(item, asset, ex);
                            }
                            Interlocked.Increment(ref skippedCount);
                        }
                        catch (Exception ex) when (ex is not OperationCanceledException)
                        {
                            RecordFailure(handle, item.Name, ex, exportedFlag.Value);
                        }
                        finally
                        {
                            currentItemExported.Value = null;
                            if (asset is Mesh exportedMesh)
                            {
                                exportedMesh.ReleaseProcessedData();
                            }
                            if (AssetExportService.CanUnloadLazyItemImmediately(item.Type, ExportMode.Convert))
                            {
                                LazyAssetResolutionService.UnloadAsset(handle);
                            }
                            item.ClearAsset();
                            Interlocked.Decrement(ref remainingCount);
                            if ((Interlocked.Increment(ref processedItems) & 7) == 0)
                            {
                                SkiaGraphicsLifecycle.PurgeAllCachesIfUsed();
                                assetsManager.LruCache.EvictToBudget();
                            }
                        }
                    });
                SkiaGraphicsLifecycle.PurgeAllCachesIfUsed();

                sw.Stop();
                var outcomeStatus = ExportReport.ComputeOutcomeStatus(exportedCount, skippedCount, partialCount, failedCount);
                if (!string.IsNullOrWhiteSpace(reportPath) || structuredJsonStdout)
                {
                    var report = BuildCliExportReport(
                        outcomeStatus, sw.ElapsedMilliseconds, targetPath, fullOutputRoot, dryRun,
                        requestedTypes, options, assembliesDir,
                        exportedCount, skippedCount, partialCount, failedCount, cancelledCount: 0,
                        missingDependencies.OrderBy(s => s, StringComparer.Ordinal).ToList(), diagnostics);
                    if (!string.IsNullOrWhiteSpace(reportPath))
                    {
                        report.WriteJson(reportPath);
                    }
                    if (structuredJsonStdout)
                    {
                        CliStructuredJson.WriteJsonLine(stdout, report, ExportReport.JsonOptions);
                    }
                }

                if (!structuredJsonStdout)
                {
                    string partialSuffix = partialCount > 0 ? $", {partialCount} partial" : string.Empty;
                    string failedSuffix = failedCount > 0 ? $", {failedCount} failed" : string.Empty;
                    stdout.WriteLine(dryRun
                        ? $"Dry-run complete: {exportedCount} planned, {skippedCount} skipped{partialSuffix}{failedSuffix}."
                        : $"Export complete: {exportedCount} exported, {skippedCount} skipped{partialSuffix}{failedSuffix}.");
                }

                return MapOutcomeToExitCode(outcomeStatus);
                }
                finally
                {
                    CliPerformanceDiagnostics.CaptureManagerIfActive(assetsManager);
                }
            }
            catch (OperationCanceledException)
            {
                return FinalizeCancelledExport(
                    sw, targetPath, fullOutputRoot, dryRun, requestedTypes, options,
                    assembliesDir, reportPath, structuredJsonStdout, exportedCount, skippedCount, partialCount,
                    failedCount, Math.Max(1, Volatile.Read(ref remainingCount)),
                    missingDependencies.OrderBy(s => s, StringComparer.Ordinal).ToList(), diagnostics, stdout, stderr);
            }
            catch (Exception ex)
            {
                sw.Stop();
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Export, $"Error exporting '{targetPath}'"));
                if (!string.IsNullOrWhiteSpace(reportPath) || structuredJsonStdout)
                {
                    var failReport = CliExportAutomation.BuildFailureReport(
                        "CliExport",
                        targetPath,
                        string.IsNullOrWhiteSpace(fullOutputRoot) ? outputDir : fullOutputRoot,
                        "ExportFatalError",
                        ex.Message,
                        sw.ElapsedMilliseconds,
                        dryRun: dryRun,
                        exportedCount: exportedCount,
                        skippedCount: skippedCount,
                        partialCount: partialCount,
                        existingDiagnostics: diagnostics,
                        missingDependencies: missingDependencies.OrderBy(s => s, StringComparer.Ordinal).ToList());
                    if (!string.IsNullOrWhiteSpace(reportPath))
                    {
                        try { failReport.WriteJson(reportPath); } catch (Exception reportEx) { stderr.WriteLine($"Error writing report '{reportPath}': {reportEx.Message}"); }
                    }
                    if (structuredJsonStdout)
                    {
                        CliStructuredJson.WriteJsonLine(stdout, failReport, ExportReport.JsonOptions);
                    }
                }
                return ExitRuntimeError;
            }

            void RecordFailure(AssetHandle handle, string assetName, Exception error, bool partial, string code = "ExportError")
            {
                lock (sync)
                {
                    if (partial)
                    {
                        partialCount++;
                    }
                    else
                    {
                        failedCount++;
                    }

                    stderr.WriteLine($"Failed: {handle.TypeString} {handle.PathID} ({assetName}): {error.Message}");
                    diagnostics.Add(new ExportDiagnostic
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = partial ? ExportItemOutcome.Partial : ExportItemOutcome.Failed,
                        Code = code,
                        AssetName = assetName,
                        AssetType = handle.TypeString,
                        SourceFile = handle.SerializedFileName,
                        PathId = handle.PathID,
                        Message = error.Message
                    });
                }
            }
        }

        private static void ExportCliItemsWithBoundedPipeline(
            string targetPath,
            string fullOutputRoot,
            AssetsManager assetsManager,
            List<AssetItem> items,
            ExportOptionsState options,
            ExportConversionContext context,
            ContextualModelExport.Hierarchy? modelHierarchy,
            CliAssetExporter exporter,
            bool dryRun,
            object sync,
            CancellationToken cancellationToken,
            Action<AssetItem> exportSingle)
        {
            _ = exporter;
            _ = dryRun;
            if (items.Count <= 1)
            {
                for (int i = 0; i < items.Count; i++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    exportSingle(items[i]);
                }
                return;
            }

            var phases = AssetExportService.BuildBatchExecutionPhases(items, ExportMode.Convert);
            var coordinatedMaxDop = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
                WorkloadKind.CpuBound,
                WorkloadPriority.Normal,
                AssetExportService.GetExportThreadCount(0));
            var basePlan = AdaptivePipelineConcurrency.Calculate(
                targetPath,
                fullOutputRoot,
                estimatedBytesPerItem: 4L * 1024 * 1024,
                maxDegreeOfParallelism: coordinatedMaxDop,
                memoryBudget: assetsManager.MemoryBudget);

            for (int phaseIndex = 0; phaseIndex < phases.Count; phaseIndex++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var phaseItems = phases[phaseIndex];
                if (phaseItems.Count == 0)
                {
                    continue;
                }

                var groups = BuildCliCollisionSafeGroups(phaseItems, fullOutputRoot, options.AssetGrouping, modelHierarchy);
                var lightGroups = new List<List<AssetItem>>();
                var imageGroups = new List<List<AssetItem>>();
                var heavyGroups = new List<List<AssetItem>>();
                for (int g = 0; g < groups.Count; g++)
                {
                    int kind = ClassifyCliGroup(groups[g], options);
                    if (kind == 1)
                    {
                        heavyGroups.Add(groups[g]);
                    }
                    else if (kind == 2)
                    {
                        imageGroups.Add(groups[g]);
                    }
                    else
                    {
                        lightGroups.Add(groups[g]);
                    }
                }

                RunCliBucket(lightGroups, basePlan, basePlan.DecodeAndConvert);
                RunCliBucket(imageGroups, basePlan, Math.Min(basePlan.DecodeAndConvert, ExportConversionContext.ImageDecodeConcurrency));
                RunCliBucket(heavyGroups, basePlan, Math.Min(basePlan.DecodeAndConvert, ExportConversionContext.HeavyDecodeConcurrency));
            }

            void RunCliBucket(List<List<AssetItem>> bucket, PipelineStageConcurrency plan, int maxDecode)
            {
                if (bucket.Count == 0)
                {
                    return;
                }

                var ordered = AdaptivePipelineConcurrency.OrderBySourceLocality(
                    bucket,
                    static group => group[0].Handle?.SourceFile ?? group[0].SourceFile,
                    static group => group[0].Handle?.ByteStart ?? 0L);

                int clampedDecode = Math.Max(1, Math.Min(maxDecode, ordered.Count));
                int clampedWrite = Math.Max(1, Math.Min(plan.Write, clampedDecode));
                var bucketPlan = plan with
                {
                    DecodeAndConvert = clampedDecode,
                    Write = clampedWrite,
                    BoundedQueueCapacity = Math.Max(2, clampedWrite * 2)
                };

                BoundedStagedPipeline.RunAsync<LocalityOrderedItem<List<AssetItem>>, List<AssetItem>, bool>(
                    ordered,
                    bucketPlan,
                    prepareStage: static (entry, _, ct) =>
                    {
                        ct.ThrowIfCancellationRequested();
                        return ValueTask.FromResult(entry.Item);
                    },
                    estimatePendingBytes: static group =>
                    {
                        long total = 0;
                        for (int i = 0; i < group.Count; i++)
                        {
                            total += Math.Max(1024L, group[i].Handle?.ByteSize ?? group[i].Size);
                        }
                        return total;
                    },
                    writeStage: (group, ct) =>
                    {
                        for (int i = 0; i < group.Count; i++)
                        {
                            ct.ThrowIfCancellationRequested();
                            exportSingle(group[i]);
                        }
                        return ValueTask.FromResult(true);
                    },
                    onError: (_, _, ex) =>
                    {
                        if (ex is OperationCanceledException && cancellationToken.IsCancellationRequested)
                        {
                            return;
                        }
                        ExceptionDispatchInfo.Capture(ex).Throw();
                    },
                    cancellationToken: cancellationToken,
                    preserveFinalizationOrder: false).GetAwaiter().GetResult();
            }
        }

        private static List<List<AssetItem>> BuildCliCollisionSafeGroups(
            IReadOnlyList<AssetItem> items,
            string outputRoot,
            AssetGroupOption grouping,
            ContextualModelExport.Hierarchy? modelHierarchy)
        {
            _ = modelHierarchy;
            var result = new List<List<AssetItem>>();
            var byDirectory = items.GroupBy(
                item => Path.GetFullPath(AssetExportService.GetExportDirectory(outputRoot, item, grouping)),
                ExportConversionContext.OutputPathComparer);

            foreach (var dirGroup in byDirectory)
            {
                var dirItems = dirGroup.ToList();
                if (dirItems.Count == 1)
                {
                    result.Add(dirItems);
                    continue;
                }

                bool hasTextAssets = dirItems.Any(static i => i.Type == ClassIDType.TextAsset);
                var parents = Enumerable.Range(0, dirItems.Count).ToArray();
                var owners = new Dictionary<string, int>(ExportConversionContext.OutputPathComparer);
                int firstModelIndex = -1;

                for (int i = 0; i < dirItems.Count; i++)
                {
                    var item = dirItems[i];
                    if (ContextualModelExport.CanExport(item.Type))
                    {
                        if (firstModelIndex < 0)
                        {
                            firstModelIndex = i;
                        }
                        else
                        {
                            parents[Find(i)] = Find(firstModelIndex);
                        }
                        continue;
                    }

                    var name = AssetExportService.FixFileName(item.Name);
                    int dotIdx = name.IndexOf('.', 1);
                    string stem = hasTextAssets && dotIdx > 0 ? AssetExportService.FixFileName(name[..dotIdx]) : name;
                    Link(owners, $"{item.TypeString}\0{stem}", i);
                }

                var buckets = new Dictionary<int, List<AssetItem>>();
                for (int i = 0; i < dirItems.Count; i++)
                {
                    int root = Find(i);
                    if (!buckets.TryGetValue(root, out var list))
                    {
                        list = new List<AssetItem>();
                        buckets[root] = list;
                        result.Add(list);
                    }
                    list.Add(dirItems[i]);
                }

                void Link(Dictionary<string, int> map, string key, int idx)
                {
                    if (map.TryGetValue(key, out int existing))
                    {
                        parents[Find(idx)] = Find(existing);
                    }
                    else
                    {
                        map[key] = idx;
                    }
                }

                int Find(int idx)
                {
                    while (parents[idx] != idx)
                    {
                        parents[idx] = parents[parents[idx]];
                        idx = parents[idx];
                    }
                    return idx;
                }
            }

            return result;
        }

        private static int ClassifyCliGroup(List<AssetItem> group, ExportOptionsState exportOptions)
        {
            int result = 0;
            for (int i = 0; i < group.Count; i++)
            {
                var type = group[i].Type;
                if (type is ClassIDType.Mesh or ClassIDType.Animator or ClassIDType.Avatar)
                {
                    return 1;
                }
                if ((type == ClassIDType.AudioClip && exportOptions.ConvertAudio)
                    || (type is ClassIDType.Texture2D or ClassIDType.Sprite or ClassIDType.Texture2DArray or ClassIDType.Cubemap && exportOptions.ConvertTexture))
                {
                    result = 2;
                }
            }
            return result;
        }

        private static int MapOutcomeToExitCode(ExportOutcomeStatus status) => status switch
        {
            ExportOutcomeStatus.Completed => ExitSuccess,
            ExportOutcomeStatus.Partial => ExitPartialFailure,
            ExportOutcomeStatus.Cancelled => ExitCancelled,
            _ => ExitRuntimeError
        };

        private static int FinalizeCancelledExport(
            System.Diagnostics.Stopwatch sw,
            string targetPath,
            string fullOutputRoot,
            bool dryRun,
            HashSet<ClassIDType> requestedTypes,
            ExportOptionsState options,
            string? assembliesDir,
            string? reportPath,
            bool structuredJsonStdout,
            int exportedCount,
            int skippedCount,
            int partialCount,
            int failedCount,
            int cancelledCount,
            IReadOnlyList<string> missingDependencies,
            List<ExportDiagnostic> diagnostics,
            TextWriter stdout,
            TextWriter stderr)
        {
            sw.Stop();
            var report = BuildCliExportReport(
                ExportOutcomeStatus.Cancelled,
                sw.ElapsedMilliseconds,
                targetPath,
                fullOutputRoot,
                dryRun,
                requestedTypes,
                options,
                assembliesDir,
                exportedCount,
                skippedCount,
                partialCount,
                failedCount,
                cancelledCount,
                missingDependencies,
                diagnostics);

            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                report.WriteJson(reportPath);
            }

            if (structuredJsonStdout)
            {
                CliStructuredJson.WriteJsonLine(stdout, report, ExportReport.JsonOptions);
            }

            stderr.WriteLine(report.FormatSummaryLine());
            return ExitCancelled;
        }

        private static ExportReport BuildCliExportReport(
            ExportOutcomeStatus status,
            long elapsedMs,
            string targetPath,
            string fullOutputRoot,
            bool dryRun,
            HashSet<ClassIDType> requestedTypes,
            ExportOptionsState options,
            string? assembliesDir,
            int exportedCount,
            int skippedCount,
            int partialCount,
            int failedCount,
            int cancelledCount,
            IReadOnlyList<string> missingDependencies,
            List<ExportDiagnostic> diagnostics)
        {
            var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
            return new ExportReport
            {
                Operation = "CliExport",
                Status = status,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                ElapsedMs = elapsedMs,
                InputPath = Path.GetFullPath(targetPath),
                OutputDirectory = fullOutputRoot,
                DryRun = dryRun,
                Options = new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["types"] = string.Join(",", requestedTypes.Select(t => t.ToString()).OrderBy(s => s, StringComparer.Ordinal)),
                    ["imageFormat"] = options.ConvertTextureFormat.ToString().ToLowerInvariant(),
                    ["modelFormat"] = options.ModelFormat.ToString().ToLowerInvariant(),
                    ["audioMode"] = options.ConvertAudio ? "wav" : "preserve",
                    ["assemblies"] = assembliesDir ?? string.Empty,
                    ["dryRun"] = dryRun.ToString(CultureInfo.InvariantCulture)
                },
                ExportedCount = exportedCount,
                SkippedCount = skippedCount,
                PartialCount = partialCount,
                FailedCount = failedCount,
                CancelledCount = cancelledCount,
                MissingDependencies = missingDependencies.ToList(),
                Diagnostics = diagnostics
            };
        }

        internal static AssetsManager CreateHeadlessAssetsManager(bool useDecompressionCache, string targetPath, TextWriter stderr, bool lazyLoading = true)
        {
            EnsurePendingDecryptionLoaded(targetPath);
            var assetsManager = new AssetsManager
            {
                LazyLoading = lazyLoading,
                ReportInputFailures = true,
                AutoLoadCatalogDependencies = false,
                AutoLoadExternalDependencies = false
            };
            var schemaPaths = AmbientTypeTreeSchemaPaths.Value;
            if (schemaPaths != null && schemaPaths.Count > 0)
            {
                CliModdingCommands.ApplyTypeTreeSchemas(assetsManager, schemaPaths, stderr);
            }
            var configured = useDecompressionCache ? CliCaching.Attach(assetsManager, targetPath, stderr) : assetsManager;
            CliPerformanceDiagnostics.RegisterManagerIfActive(configured);
            return configured;
        }

        internal static void LoadPath(AssetsManager assetsManager, string targetPath, CancellationToken cancellationToken)
        {
            if (Directory.Exists(targetPath))
            {
                assetsManager.LoadFolder(targetPath, cancellationToken);
            }
            else
            {
                assetsManager.AutoLoadCatalogDependencies = true;
                assetsManager.AutoLoadExternalDependencies = true;
                assetsManager.LoadFiles(
                    new[] { targetPath }, cancellationToken, includeCatalogDependenciesWhenLazy: true);
            }

            CliPerformanceDiagnostics.CaptureManagerIfActive(assetsManager);
        }

        private static IEnumerable<AssetItem> SelectAssets(
            AssetsManager assetsManager,
            IReadOnlySet<ClassIDType>? types,
            string? filter,
            string? fileFilter,
            long? pathId,
            CancellationToken cancellationToken,
            bool displayAll = true,
            bool includeFullSize = false,
            Action<AssetHandle, Exception>? onPresentationError = null)
        {
            var searchText = filter?.Trim();
            var textFilter = AssetListQuery.TextFilter.Create(searchText);
            var arena = assetsManager.ProjectIndex.Arena;
            var ordinal = 0;

            var orderedFiles = assetsManager.SnapshotAssetsFiles()
                .OrderBy(static file => file.originalPath ?? file.fullName, StringComparer.Ordinal)
                .ThenBy(static file => file.fullName, StringComparer.Ordinal)
                .ThenBy(static file => file.fileName, StringComparer.Ordinal);

            foreach (var file in orderedFiles)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (fileFilter != null && !MatchesFileFilter(file.fileName ?? string.Empty, file.originalPath, fileFilter))
                {
                    ordinal += file.m_Objects.Count;
                    continue;
                }

                var origin = AssetHandleOrigin.Intern(file);
                var sfName = file.fileName ?? string.Empty;
                var sfNameMatchesSearch = textFilter != null
                    && !string.IsNullOrEmpty(searchText)
                    && sfName.Contains(searchText, StringComparison.OrdinalIgnoreCase);

                foreach (var info in file.m_Objects)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var index = ordinal++;
                    if (pathId.HasValue && info.m_PathID != pathId.Value)
                    {
                        continue;
                    }

                    var assetType = ClassIDTypeHelper.FromClassId(info.classID);
                    if ((types != null && !types.Contains(assetType))
                        || (!displayAll && !CliAssetCatalog.IsLazyExportableType(assetType)))
                    {
                        continue;
                    }

                    var key = new AssetHandleKey(origin.KeyOriginId, info.m_PathID);
                    if (!arena.TryGetIndex(key, out int arenaIndex))
                    {
                        continue;
                    }

                    if (textFilter != null && !sfNameMatchesSearch && CanPreFilterNameFromArena(assetType))
                    {
                        bool preMatched = arena.ExecuteReadLocked(
                            (ArenaIndex: arenaIndex, Type: assetType, PathId: info.m_PathID, Filter: textFilter),
                            static (view, state) =>
                            {
                                var nameUtf8 = view.GetNameUtf8(state.ArenaIndex);
                                if (IsUnnamedPlaceholderUtf8(nameUtf8, state.Type, state.PathId))
                                {
                                    return true;
                                }

                                return state.Filter.Matches(view, state.ArenaIndex, state.Type);
                            });
                        if (!preMatched)
                        {
                            continue;
                        }
                    }

                    if (!arena.TryGetHandleByKey(key, out var handle) || handle == null)
                    {
                        continue;
                    }

                    AssetItem item;
                    try
                    {
                        item = CliAssetCatalog.CreateAssetItem(handle, index, includeFullSize);
                    }
                    catch (Exception ex) when (onPresentationError != null && ex is not OperationCanceledException)
                    {
                        onPresentationError(handle, ex);
                        continue;
                    }

                    if (textFilter == null || textFilter.Matches(item) || sfNameMatchesSearch)
                    {
                        yield return item;
                    }
                }
            }
        }

        private static bool CanPreFilterNameFromArena(ClassIDType type) =>
            type is not ClassIDType.Animator and not ClassIDType.VideoPlayer and not ClassIDType.Shader;

        private static bool IsUnnamedPlaceholderUtf8(ReadOnlySpan<byte> nameUtf8, ClassIDType type, long pathId)
        {
            if (nameUtf8.IsEmpty)
            {
                return true;
            }

            Span<byte> buf = stackalloc byte[128];
            return System.Text.Unicode.Utf8.TryWrite(buf, CultureInfo.InvariantCulture, $"Unnamed_{AssetItem.GetCachedTypeString(type)}_{pathId}", out int length)
                && nameUtf8.SequenceEqual(buf[..length]);
        }

        private static bool MatchesFileFilter(string serializedFileName, string? originalPath, string fileFilter) =>
            string.Equals(serializedFileName, fileFilter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(originalPath, fileFilter,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static bool IsHelpToken(string arg) =>
            string.Equals(arg, "--help", StringComparison.Ordinal)
            || string.Equals(arg, "-h", StringComparison.Ordinal)
            || string.Equals(arg, "-?", StringComparison.Ordinal);

        internal static int InvalidArg(TextWriter stderr, string message)
        {
            stderr.WriteLine($"Error: {message}");
            return ExitInvalidArguments;
        }

        internal static bool TryReadOptionValue(string[] args, ref int index, string optionName, TextWriter stderr, out string? value)
        {
            if (index + 1 >= args.Length)
            {
                stderr.WriteLine($"Error: missing value for {optionName}.");
                value = null;
                return false;
            }
            index++;
            value = args[index];
            return true;
        }

        private static bool TryParseOutputFormat(string raw, bool allowStructuredTables, TextWriter stderr, out OutputFormat format)
        {
            switch (raw.ToLowerInvariant())
            {
                case "text":
                    format = OutputFormat.Text;
                    return true;
                case "json":
                    format = OutputFormat.Json;
                    return true;
                case "jsonl" when allowStructuredTables:
                    format = OutputFormat.Jsonl;
                    return true;
                case "ndjson" when allowStructuredTables:
                    format = OutputFormat.Ndjson;
                    return true;
                case "csv" when allowStructuredTables:
                    format = OutputFormat.Csv;
                    return true;
                default:
                    format = OutputFormat.Text;
                    stderr.WriteLine($"Error: unsupported format '{raw}'.");
                    return false;
            }
        }

        internal static bool TryParseClassId(string raw, TextWriter stderr, out ClassIDType classId)
        {
            if (int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numeric))
            {
                classId = (ClassIDType)numeric;
                return Enum.IsDefined(typeof(ClassIDType), classId);
            }

            if (Enum.TryParse<ClassIDType>(raw, ignoreCase: true, out classId))
            {
                return true;
            }

            stderr.WriteLine($"Error: unknown ClassID type '{raw}'.");
            return false;
        }

        private static bool TryParseExportableType(string raw, TextWriter stderr, out ClassIDType classId)
        {
            if (CliAssetExporter.TryParseType(raw, out classId))
            {
                return true;
            }

            stderr.WriteLine($"Error: unsupported export type '{raw}'. Supported: {CliAssetExporter.SupportedTypeList}.");
            return false;
        }

        private static bool TryParseImageFormat(string raw, TextWriter stderr, out ImageFormat format)
        {
            switch (raw.ToLowerInvariant())
            {
                case "png":
                    format = ImageFormat.Png;
                    return true;
                case "webp":
                    format = ImageFormat.Webp;
                    return true;
                case "tga":
                    format = ImageFormat.Tga;
                    return true;
                case "jpeg":
                case "jpg":
                    format = ImageFormat.Jpeg;
                    return true;
                case "bmp":
                    format = ImageFormat.Bmp;
                    return true;
                default:
                    format = ImageFormat.Png;
                    stderr.WriteLine($"Error: unsupported image format '{raw}'. Supported: png, webp, tga, jpeg, bmp.");
                    return false;
            }
        }

        internal static string EscapeCsv(string value)
        {
            if (value.IndexOfAny(new[] { ',', '"', '\r', '\n' }) < 0)
            {
                return value;
            }
            return "\"" + value.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
        }

        private static void PrintUsage(TextWriter writer)
        {
            writer.WriteLine("AssetStudio.CLI - Headless Unity asset inspection & export tool");
            writer.WriteLine("Usage:");
            writer.WriteLine($"  AssetStudio.CLI {CliTextEditing.Usage}");
            writer.WriteLine($"  AssetStudio.CLI {CliAssetEditing.EditTextureUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliAssetEditing.EditMonoBehaviourUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliAssetEditing.EditMeshUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliModdingCommands.EditMaterialUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliModdingCommands.EditAudioUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliModdingCommands.EditAnimationUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliBatchEditing.Usage}");
            writer.WriteLine($"  AssetStudio.CLI {CliModdingCommands.ModPackUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliModdingCommands.ModValidateUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliModdingCommands.ModApplyUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliModdingCommands.ModRestoreUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliModdingCommands.ModConflictsUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliModdingCommands.ModHistoryUsage}");
            writer.WriteLine($"  AssetStudio.CLI {CliAssetEditing.UpdateCatalogUsage}");
            CliAddressablesCommands.WriteUsageSummary(writer);
            writer.WriteLine($"  AssetStudio.CLI {CliLive2DExport.Usage}");
            CliExternalMiddlewareCommands.WriteUsageSummary(writer);
            writer.WriteLine("  AssetStudio.CLI plugins <list|inspect|verify|enable|disable|run> [options]");
            CliProfileCommands.WriteUsageSummary(writer);
            CliRecipeRunner.WriteUsageSummary(writer);
            CliTransactionalEditCommands.WriteUsageSummary(writer);
            CliDiagnosticReportCommands.WriteUsageSummary(writer);
            CliComputeShaderCommands.WriteUsageSummary(writer);
            writer.WriteLine("  AssetStudio.CLI --help | -h | --version");
            writer.WriteLine($"  AssetStudio.CLI {CliUpdateCommand.Usage}");
            writer.WriteLine($"  AssetStudio.CLI {CliSceneExport.Usage}");
            writer.WriteLine($"  AssetStudio.CLI {CliSceneExport.UnityRoundtripUsage}");
            writer.WriteLine($"  AssetStudio.CLI {ObjectExportUsage}");
            writer.WriteLine($"  AssetStudio.CLI {ExtractBundleUsage}");
            writer.WriteLine("  AssetStudio.CLI scan <path> [--format text|json|jsonl|ndjson|csv] [--json]");
            writer.WriteLine("  AssetStudio.CLI list <path> [--type <ClassID>] [--filter <text>] [--file <name or source path>] [--path-id <id>] [--exportable] [--format text|json|jsonl|ndjson|csv] [--json]");
            writer.WriteLine("  AssetStudio.CLI inspect <path> --path-id <id> [--file <name or source path>] [--format text|json] [--json]");
            writer.WriteLine("  AssetStudio.CLI export <path> --output <dir> [--filter <substring>] [--file <serialized file name> --path-id <id>] [--type <type>[,<type>...]|all] [--image-format png|webp|tga|jpeg|bmp] [--model-format glb|gltf|fbx] [--audio-mode wav|preserve] [--assemblies <Managed folder>] [--format text|json] [--json] [--report <json file>] [--dry-run]");
            writer.WriteLine($"  AssetStudio.CLI {CliBatchExportCommand.Usage}");
            writer.WriteLine($"      export types: {CliAssetExporter.SupportedTypeList}");
            writer.WriteLine("      without --type: all supported types");
            writer.WriteLine("      exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 3=partial failure, 130=cancelled");
            writer.WriteLine("  AssetStudio.CLI capture-keys <path> [--exe <game executable>] [--timeout <seconds>] [--format text|json]");
            writer.WriteLine();
            writer.WriteLine("Decryption profiles: scan/list/inspect/export load the profiles and plugins of the user folder by default;");
            writer.WriteLine("  --profiles <json file|directory>  load additional profiles (repeatable)");
            writer.WriteLine($"  --no-local-profiles               skip the user and application profile folders (user folder override: {DecryptionHelper.UserDataDirectoryVariable})");
            writer.WriteLine("Decompression cache: list/inspect/export keep decompressed bundles in the same disk cache the GUI uses;");
            writer.WriteLine($"  {CliCaching.DisableOption}  always decompress from scratch (cache folder override: {CliCaching.CacheDirectoryVariable})");
            writer.WriteLine("External TypeTree schemas: list/inspect/export/export-object can load external schemas for stripped builds;");
            writer.WriteLine($"  {CliModdingCommands.TypeTreeOption} <.tpk|.json|directory>  load external TypeTree schemas (repeatable)");
            writer.WriteLine("Performance report: any command accepts opt-in diagnostics export (disabled by default);");
            writer.WriteLine($"  {CliPerformanceDiagnostics.OptionName} <json file>  capture privacy-safe performance metrics and write JSON on completion");
            CliAnalysisCommands.WriteStructuredCommandsUsage(writer);
        }
    }
}
