using SkiaSharp;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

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

        private enum OutputFormat
        {
            Text,
            Json,
            Jsonl,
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
            string UnityVersion);

        private sealed record ExportPlanEntry(
            AssetHandle Handle,
            ClassIDType AssetType,
            string OutputPath,
            int? SliceIndex);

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
                else if (!CliAnalysisCommands.TryPrintCommandHelp(command, subArgs, stdout))
                {
                    PrintUsage(stdout);
                }
                return ExitSuccess;
            }

            if (string.Equals(command, "capture-keys", StringComparison.OrdinalIgnoreCase))
            {
                return CliKeyCapture.Run(subArgs, stdout, stderr);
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

            if (string.Equals(command, "export-live2d", StringComparison.OrdinalIgnoreCase))
                return CliLive2DExport.Run(subArgs, stdout, stderr, cancellationToken);

            if (!CliDecryption.TryExtractOptions(subArgs, stderr, out string[] remaining, out DecryptionOptions decryptionOptions))
            {
                return ExitInvalidArguments;
            }

            if (!CliModdingCommands.TryExtractTypeTreeOptions(remaining, stderr, out remaining, out var typeTreeSchemaPaths))
            {
                return ExitInvalidArguments;
            }

            subArgs = CliCaching.RemoveOption(remaining, out bool useDecompressionCache);
            CliDecryption.Load(decryptionOptions, subArgs);

            var previousSchemas = AmbientTypeTreeSchemaPaths.Value;
            AmbientTypeTreeSchemaPaths.Value = typeTreeSchemaPaths;
            try
            {
                return command.ToLowerInvariant() switch
                {
                    "scan" => RunScan(subArgs, stdout, stderr, cancellationToken),
                    "list" => RunList(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "inspect" => RunInspect(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "export" => RunExport(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                    "batch-export" => CliBatchExportCommand.Run(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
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
                ProjectScanResult scanResult = Directory.Exists(targetPath)
                    ? ProjectScanner.ScanFolder(targetPath)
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
                        stdout.WriteLine(JsonSerializer.Serialize(payload, JsonIndentedOptions));
                        break;
                    case OutputFormat.Jsonl:
                        foreach (var row in rows)
                        {
                            stdout.WriteLine(JsonSerializer.Serialize(row, JsonCompactOptions));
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
                stderr.WriteLine($"Error scanning '{targetPath}': {ex.Message}");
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
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                        || !TryParseOutputFormat(val!, allowStructuredTables: true, stderr, out format))
                    {
                        return ExitInvalidArguments;
                    }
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
                LoadPath(assetsManager, targetPath);
                cancellationToken.ThrowIfCancellationRequested();

                var rows = assetsManager.ProjectIndex.GetHandles()
                    .Where(h => !typeFilter.HasValue || h.Type == typeFilter.Value)
                    .Where(h => MatchesListFilter(h, nameFilter))
                    .OrderBy(h => h.SerializedFileName, StringComparer.Ordinal)
                    .ThenBy(h => h.PathID)
                    .ThenBy(h => h.TypeString, StringComparer.Ordinal)
                    .ThenBy(h => h.Name, StringComparer.Ordinal)
                    .Select(h => new ListAssetRow(
                        h.PathID,
                        h.TypeString,
                        (int)h.Type,
                        h.Name,
                        h.Container,
                        h.SerializedFileName,
                        h.ByteSize,
                        h.UnityVersion))
                    .ToList();

                switch (format)
                {
                    case OutputFormat.Text:
                        stdout.WriteLine($"Assets: {rows.Count}");
                        foreach (var row in rows)
                        {
                            string containerPart = string.IsNullOrEmpty(row.Container) ? string.Empty : $" container={row.Container}";
                            stdout.WriteLine($"[{row.PathId}] {row.Type,-16} {row.Name} ({row.SourceFile}, {row.ByteSize} B){containerPart}");
                        }
                        break;
                    case OutputFormat.Json:
                        stdout.WriteLine(JsonSerializer.Serialize(new { count = rows.Count, assets = rows }, JsonIndentedOptions));
                        break;
                    case OutputFormat.Jsonl:
                        foreach (var row in rows)
                        {
                            stdout.WriteLine(JsonSerializer.Serialize(row, JsonCompactOptions));
                        }
                        break;
                    case OutputFormat.Csv:
                        stdout.WriteLine("pathId,type,classId,name,container,sourceFile,byteSize,unityVersion");
                        foreach (var row in rows)
                        {
                            stdout.WriteLine(string.Join(",",
                                row.PathId.ToString(CultureInfo.InvariantCulture),
                                EscapeCsv(row.Type),
                                row.ClassId.ToString(CultureInfo.InvariantCulture),
                                EscapeCsv(row.Name),
                                EscapeCsv(row.Container),
                                EscapeCsv(row.SourceFile),
                                row.ByteSize.ToString(CultureInfo.InvariantCulture),
                                EscapeCsv(row.UnityVersion)));
                        }
                        break;
                }

                return ExitSuccess;
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("List cancelled.");
                return ExitCancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error listing '{targetPath}': {ex.Message}");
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
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--format", stderr, out string? val)
                        || !TryParseOutputFormat(val!, allowStructuredTables: false, stderr, out format))
                    {
                        return ExitInvalidArguments;
                    }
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
                LoadPath(assetsManager, targetPath);
                cancellationToken.ThrowIfCancellationRequested();

                var matches = assetsManager.ProjectIndex.GetHandles()
                    .Where(h => h.PathID == pathId.Value)
                    .Where(h => string.IsNullOrEmpty(fileFilter) || MatchesFileFilter(h, fileFilter))
                    .OrderBy(h => h.SerializedFileName, StringComparer.Ordinal)
                    .ThenBy(h => h.OriginalPath, StringComparer.Ordinal)
                    .ToList();

                if (matches.Count == 0)
                {
                    stderr.WriteLine($"Error: asset with PathID {pathId.Value} not found.");
                    return ExitRuntimeError;
                }

                var handle = matches[0];
                if (handle.SourceFile is not { } file || !file.ObjectInfoDic.TryGetValue(handle.PathID, out var info))
                    throw new InvalidDataException($"Missing serialized metadata for PathID {handle.PathID}.");
                string? typeTreeDump = file.DumpObject(info);
                bool hasTypeTree = typeTreeDump != null;

                if (format == OutputFormat.Json)
                {
                    var payload = new
                    {
                        pathId = handle.PathID,
                        name = handle.Name,
                        type = handle.TypeString,
                        classId = (int)handle.Type,
                        sourceFile = handle.SerializedFileName,
                        originalPath = handle.OriginalPath,
                        container = handle.Container,
                        byteStart = handle.ByteStart,
                        byteSize = handle.ByteSize,
                        unityVersion = handle.UnityVersion,
                        hasTypeTree,
                        typeTreeDump
                    };
                    stdout.WriteLine(JsonSerializer.Serialize(payload, JsonIndentedOptions));
                }
                else
                {
                    stdout.WriteLine($"PathID:       {handle.PathID}");
                    stdout.WriteLine($"Name:         {handle.Name}");
                    stdout.WriteLine($"Type:         {handle.TypeString} ({(int)handle.Type})");
                    stdout.WriteLine($"SourceFile:   {handle.SerializedFileName}");
                    stdout.WriteLine($"OriginalPath: {handle.OriginalPath}");
                    if (!string.IsNullOrEmpty(handle.Container))
                    {
                        stdout.WriteLine($"Container:    {handle.Container}");
                    }
                    stdout.WriteLine($"ByteRange:    {handle.ByteStart}..{handle.ByteStart + handle.ByteSize} ({handle.ByteSize} bytes)");
                    stdout.WriteLine($"UnityVersion: {handle.UnityVersion}");
                    stdout.WriteLine($"HasTypeTree:  {hasTypeTree}");
                    if (!string.IsNullOrEmpty(typeTreeDump))
                    {
                        stdout.WriteLine("--- TypeTree Dump ---");
                        stdout.WriteLine(typeTreeDump.TrimEnd());
                    }
                }

                return ExitSuccess;
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Inspect cancelled.");
                return ExitCancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error inspecting '{targetPath}': {ex.Message}");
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
            ImageFormat imageFormat = ImageFormat.Png;
            bool dryRun = false;
            ModelExportFormat modelFormat = ModelExportFormat.Glb;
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
                        || !TryParseImageFormat(imgVal!, stderr, out imageFormat))
                    {
                        return ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--model-format", StringComparison.Ordinal))
                {
                    if (!TryReadOptionValue(args, ref i, "--model-format", stderr, out string? modelVal))
                    {
                        return ExitInvalidArguments;
                    }

                    if (!CliAssetExporter.TryParseModelFormat(modelVal!, out modelFormat))
                    {
                        return InvalidArg(stderr, $"Unsupported model format '{modelVal}'. Supported: glb, gltf, fbx.");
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
            if (requestedTypes.Count == 0 && hasSelection)
                requestedTypes.UnionWith(CliAssetExporter.AllTypes);
            else if (requestedTypes.Count == 0)
            {
                requestedTypes.Add(ClassIDType.Texture2D);
                requestedTypes.Add(ClassIDType.Texture2DArray);
                requestedTypes.Add(ClassIDType.TextAsset);
                requestedTypes.Add(ClassIDType.Mesh);
            }

            if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
            {
                stderr.WriteLine($"Error: path does not exist: {targetPath}");
                return ExitRuntimeError;
            }

            try
            {
                var sw = System.Diagnostics.Stopwatch.StartNew();
                string fullOutputRoot = Path.GetFullPath(outputDir);
                bool structuredJsonStdout = outputFormat == OutputFormat.Json;

                void WriteProgress(string line)
                {
                    if (!structuredJsonStdout)
                    {
                        stdout.WriteLine(line);
                    }
                }

                if (cancellationToken.IsCancellationRequested)
                {
                    return FinalizeCancelledExport(
                        sw,
                        targetPath,
                        fullOutputRoot,
                        dryRun,
                        requestedTypes,
                        imageFormat,
                        modelFormat,
                        assembliesDir,
                        reportPath,
                        structuredJsonStdout,
                        exportedCount: 0,
                        skippedCount: 0,
                        failedCount: 0,
                        cancelledCount: 1,
                        missingDependencies: Array.Empty<string>(),
                        diagnostics: new List<ExportDiagnostic>(),
                        stdout,
                        stderr);
                }

                using var assetsManager = CreateHeadlessAssetsManager(useDecompressionCache, targetPath, stderr);
                LoadPath(assetsManager, targetPath);
                HashSet<Texture2D>? normalMaps = null;

                var handles = assetsManager.ProjectIndex.GetHandles()
                    .Where(h => requestedTypes.Contains(h.Type))
                    .Where(h => !pathId.HasValue || (h.PathID == pathId.Value
                        && string.Equals(h.SerializedFileName, serializedFileName, StringComparison.OrdinalIgnoreCase)))
                    .Where(h => MatchesListFilter(h, nameFilter))
                    .OrderBy(h => h.SerializedFileName, StringComparer.Ordinal)
                    .ThenBy(h => h.PathID)
                    .ToList();

                if (hasSelection && handles.Count == 0)
                    throw new InvalidDataException("No exportable asset matches the requested selection.");
                if (pathId.HasValue && handles.Count > 1)
                    throw new InvalidDataException($"Multiple assets match '{serializedFileName}' and PathID {pathId}. Specify the input bundle or serialized file.");

                var pathComparer = OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
                var reservedPaths = new HashSet<string>(pathComparer);
                var diagnostics = new List<ExportDiagnostic>();
                var missingDependencies = new HashSet<string>(StringComparer.Ordinal);
                var extraExporter = new CliAssetExporter(
                    assetsManager,
                    new CliExportSettings
                    {
                        ImageFormat = imageFormat,
                        ModelFormat = modelFormat,
                        AssembliesDirectory = assembliesDir,
                        DryRun = dryRun,
                        SuppressStdoutProgress = structuredJsonStdout
                    },
                    stdout,
                    stderr,
                    diagnostics,
                    missingDependencies);

                int exportedCount = 0;
                int skippedCount = 0;
                int failedCount = 0;
                int processedCount = 0;
                bool wasCancelled = false;

                foreach (var handle in handles)
                {
                    if (cancellationToken.IsCancellationRequested)
                    {
                        wasCancelled = true;
                        break;
                    }

                    processedCount++;
                    string baseName = !string.IsNullOrWhiteSpace(handle.Name)
                        ? handle.Name
                        : $"{handle.TypeString}_{handle.PathID.ToString(CultureInfo.InvariantCulture)}";

                    try
                    {
                        var obj = assetsManager.ResolveHandle(handle);
                        if (obj == null)
                        {
                            skippedCount++;
                            diagnostics.Add(new ExportDiagnostic
                            {
                                Severity = ExportDiagnosticSeverity.Warning,
                                Outcome = ExportItemOutcome.Skipped,
                                Code = "ResolveFailed",
                                AssetName = baseName,
                                AssetType = handle.Type.ToString(),
                                SourceFile = handle.SerializedFileName ?? string.Empty,
                                PathId = handle.PathID,
                                Message = "Asset handle could not be resolved from its serialized file."
                            });
                            continue;
                        }

                        baseName = GetExportBaseName(handle, obj);
                        string typeFolder = handle.Type.ToString();

                        switch (handle.Type)
                        {
                            case ClassIDType.Texture2D when obj is Texture2D tex2d:
                            {
                                string outPath = ResolveSafeOutputPath(fullOutputRoot, typeFolder, baseName, imageFormat.GetFileExtension(), reservedPaths);
                                if (dryRun)
                                {
                                    WriteProgress($"[dry-run] Texture2D {handle.PathID} -> {outPath}");
                                    exportedCount++;
                                }
                                else
                                {
                                    normalMaps ??= AssetExportHelper.BuildKnownNormalMapLookup(assetsManager.assetsFileList);
                                    if (!AssetExportHelper.ExportTextureToFile(tex2d, outPath, imageFormat, normalMaps.Contains(tex2d)))
                                    {
                                        skippedCount++;
                                        var streamPath = tex2d.m_StreamData?.path ?? string.Empty;
                                        if (!string.IsNullOrEmpty(streamPath))
                                        {
                                            missingDependencies.Add(streamPath);
                                        }
                                        diagnostics.Add(new ExportDiagnostic
                                        {
                                            Severity = ExportDiagnosticSeverity.Warning,
                                            Outcome = ExportItemOutcome.Skipped,
                                            Code = string.IsNullOrEmpty(streamPath) ? "DecodeFailed" : "MissingStreamedResource",
                                            AssetName = baseName,
                                            AssetType = handle.Type.ToString(),
                                            SourceFile = handle.SerializedFileName ?? string.Empty,
                                            PathId = handle.PathID,
                                            FieldOrResource = streamPath,
                                            Message = string.IsNullOrEmpty(streamPath)
                                                ? $"Texture2D '{baseName}' ({tex2d.m_TextureFormat}) could not be decoded."
                                                : $"Texture2D '{baseName}' could not be decoded (streamed resource: {streamPath})."
                                        });
                                        break;
                                    }
                                    WriteProgress($"Exported: {outPath}");
                                    exportedCount++;
                                }
                                break;
                            }
                            case ClassIDType.Cubemap when obj is Cubemap:
                            case ClassIDType.Texture2DArray when obj is Texture2DArray:
                            {
                                var converter = obj is Cubemap cube ? Texture2DArrayConverter.FromCubemap(cube) : new Texture2DArrayConverter((Texture2DArray)obj);
                                if (converter.IsTruncated || !converter.IsFormatSupported || converter.SliceCount <= 0)
                                {
                                    skippedCount++;
                                    diagnostics.Add(new ExportDiagnostic
                                    {
                                        Severity = ExportDiagnosticSeverity.Warning, Outcome = ExportItemOutcome.Skipped,
                                        Code = "DecodeFailed", AssetName = baseName, AssetType = handle.TypeString,
                                        SourceFile = handle.SerializedFileName ?? string.Empty, PathId = handle.PathID,
                                        Message = $"Cannot decode {handle.TypeString} '{baseName}' ({converter.Format})."
                                    });
                                    break;
                                }
                                string ReserveSlice(string name) => ResolveSafeOutputPath(fullOutputRoot, typeFolder, name,
                                    imageFormat.GetFileExtension(), reservedPaths);
                                if (dryRun)
                                {
                                    for (int slice = 0; slice < converter.SliceCount; slice++)
                                    {
                                        string path = ReserveSlice(converter.GetSliceName(baseName, slice));
                                        WriteProgress($"[dry-run] {handle.TypeString} {handle.PathID}[{slice}] -> {path}");
                                        exportedCount++;
                                    }
                                }
                                else
                                {
                                    exportedCount += AssetExportHelper.ExportTextureSlices(converter, baseName, imageFormat, name =>
                                    {
                                        string path = ReserveSlice(name);
                                        EnsureParentDirectory(path);
                                        return path;
                                    });
                                }
                                break;
                            }
                            case ClassIDType.TextAsset when obj is TextAsset textAsset:
                            {
                                string extension = AssetExportHelper.GetTextAssetExtension(baseName, handle.Container, () => textAsset.m_Script, restoreExtension: true);
                                string outPath = ResolveSafeOutputPath(fullOutputRoot, typeFolder,
                                    AssetExportHelper.GetTextAssetBaseName(baseName, extension), extension, reservedPaths);
                                if (dryRun)
                                {
                                    WriteProgress($"[dry-run] TextAsset {handle.PathID} -> {outPath}");
                                    exportedCount++;
                                }
                                else
                                {
                                    EnsureParentDirectory(outPath);
                                    AssetExportHelper.WriteBytesExport(outPath, textAsset.m_Script);
                                    WriteProgress($"Exported: {outPath}");
                                    exportedCount++;
                                }
                                break;
                            }
                            case ClassIDType.Mesh when obj is Mesh mesh:
                            {
                                mesh.EnsureProcessed();
                                if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length == 0)
                                {
                                    skippedCount++;
                                    diagnostics.Add(new ExportDiagnostic
                                    {
                                        Severity = ExportDiagnosticSeverity.Warning,
                                        Outcome = ExportItemOutcome.Skipped,
                                        Code = "EmptyGeometry",
                                        AssetName = baseName,
                                        AssetType = handle.Type.ToString(),
                                        SourceFile = handle.SerializedFileName ?? string.Empty,
                                        PathId = handle.PathID,
                                        Message = $"Mesh '{baseName}' has no vertex data."
                                    });
                                    break;
                                }

                                string outPath = ResolveSafeOutputPath(fullOutputRoot, typeFolder, baseName, ".obj", reservedPaths);
                                if (dryRun)
                                {
                                    WriteProgress($"[dry-run] Mesh {handle.PathID} -> {outPath}");
                                    exportedCount++;
                                }
                                else
                                {
                                    EnsureParentDirectory(outPath);
                                    if (AssetExportHelper.ExportMeshToObj(mesh, outPath))
                                    {
                                        WriteProgress($"Exported: {outPath}");
                                        exportedCount++;
                                    }
                                    else
                                    {
                                        skippedCount++;
                                        diagnostics.Add(new ExportDiagnostic
                                        {
                                            Severity = ExportDiagnosticSeverity.Warning,
                                            Outcome = ExportItemOutcome.Skipped,
                                            Code = "EmptyGeometry",
                                            AssetName = baseName,
                                            AssetType = handle.Type.ToString(),
                                            SourceFile = handle.SerializedFileName ?? string.Empty,
                                            PathId = handle.PathID,
                                            Message = $"Mesh '{baseName}' produced no writable OBJ geometry."
                                        });
                                    }
                                }
                                break;
                            }
                            default:
                            {
                                int written = extraExporter.Export(handle, obj, fullOutputRoot, baseName, reservedPaths, cancellationToken);
                                if (written > 0)
                                {
                                    exportedCount += written;
                                }
                                else
                                {
                                    skippedCount++;
                                }
                                break;
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        wasCancelled = true;
                        break;
                    }
                    catch (Exception ex)
                    {
                        failedCount++;
                        stderr.WriteLine($"Failed: {handle.Type} {handle.PathID} ({baseName}): {ex.Message}");
                        diagnostics.Add(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Error,
                            Outcome = ExportItemOutcome.Failed,
                            Code = "ExportError",
                            AssetName = baseName,
                            AssetType = handle.Type.ToString(),
                            SourceFile = handle.SerializedFileName ?? string.Empty,
                            PathId = handle.PathID,
                            Message = ex.Message
                        });
                    }
                }

                if (wasCancelled)
                {
                    int remainingCount = Math.Max(1, handles.Count - processedCount);
                    return FinalizeCancelledExport(
                        sw,
                        targetPath,
                        fullOutputRoot,
                        dryRun,
                        requestedTypes,
                        imageFormat,
                        modelFormat,
                        assembliesDir,
                        reportPath,
                        structuredJsonStdout,
                        exportedCount,
                        skippedCount,
                        failedCount,
                        remainingCount,
                        missingDependencies.OrderBy(s => s, StringComparer.Ordinal).ToList(),
                        diagnostics,
                        stdout,
                        stderr);
                }

                sw.Stop();
                var outcomeStatus = ExportReport.ComputeOutcomeStatus(exportedCount, skippedCount, partialCount: 0, failedCount);
                ExportReport? report = null;
                if (!string.IsNullOrWhiteSpace(reportPath) || structuredJsonStdout)
                {
                    report = BuildCliExportReport(
                        outcomeStatus,
                        sw.ElapsedMilliseconds,
                        targetPath,
                        fullOutputRoot,
                        dryRun,
                        requestedTypes,
                        imageFormat,
                        modelFormat,
                        assembliesDir,
                        exportedCount,
                        skippedCount,
                        failedCount,
                        cancelledCount: 0,
                        missingDependencies.OrderBy(s => s, StringComparer.Ordinal).ToList(),
                        diagnostics);

                    if (!string.IsNullOrWhiteSpace(reportPath))
                    {
                        report.WriteJson(reportPath);
                    }
                }

                if (structuredJsonStdout)
                {
                    stdout.WriteLine(report!.ToJson());
                }
                else
                {
                    string failedSuffix = failedCount > 0 ? $", {failedCount} failed" : string.Empty;
                    stdout.WriteLine(dryRun
                        ? $"Dry-run complete: {exportedCount} planned, {skippedCount} skipped{failedSuffix}."
                        : $"Export complete: {exportedCount} exported, {skippedCount} skipped{failedSuffix}.");
                }

                return MapOutcomeToExitCode(outcomeStatus);
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Export cancelled.");
                return ExitCancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error exporting '{targetPath}': {ex.Message}");
                return ExitRuntimeError;
            }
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
            ImageFormat imageFormat,
            ModelExportFormat modelFormat,
            string? assembliesDir,
            string? reportPath,
            bool structuredJsonStdout,
            int exportedCount,
            int skippedCount,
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
                imageFormat,
                modelFormat,
                assembliesDir,
                exportedCount,
                skippedCount,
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
                stdout.WriteLine(report.ToJson());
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
            ImageFormat imageFormat,
            ModelExportFormat modelFormat,
            string? assembliesDir,
            int exportedCount,
            int skippedCount,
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
                    ["imageFormat"] = imageFormat.ToString().ToLowerInvariant(),
                    ["modelFormat"] = modelFormat.ToString().ToLowerInvariant(),
                    ["assemblies"] = assembliesDir ?? string.Empty,
                    ["dryRun"] = dryRun.ToString(CultureInfo.InvariantCulture)
                },
                ExportedCount = exportedCount,
                SkippedCount = skippedCount,
                PartialCount = 0,
                FailedCount = failedCount,
                CancelledCount = cancelledCount,
                MissingDependencies = missingDependencies.ToList(),
                Diagnostics = diagnostics
            };
        }

        public static string ResolveSafeOutputPath(
            string outputRoot,
            string subDirectory,
            string rawAssetName,
            string extension,
            ISet<string> reservedPaths)
        {
            if (string.IsNullOrWhiteSpace(outputRoot))
            {
                throw new ArgumentException("Output root must not be empty.", nameof(outputRoot));
            }

            string normalizedRoot = Path.GetFullPath(outputRoot);
            string rootWithSep = normalizedRoot.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedRoot
                : normalizedRoot + Path.DirectorySeparatorChar;

            string safeFolder = SanitizePathSegment(subDirectory, "Assets");
            string safeName = SanitizeFileName(rawAssetName, "unnamed");
            string safeExt = string.IsNullOrWhiteSpace(extension)
                ? string.Empty
                : (extension.StartsWith('.') ? extension : "." + extension);

            string folderPath = Path.GetFullPath(Path.Combine(normalizedRoot, safeFolder));
            EnsurePathInsideRoot(folderPath, rootWithSep);

            string candidate = Path.GetFullPath(Path.Combine(folderPath, safeName + safeExt));
            EnsurePathInsideRoot(candidate, rootWithSep);

            int suffix = 1;
            while (!reservedPaths.Add(candidate))
            {
                candidate = Path.GetFullPath(Path.Combine(folderPath, $"{safeName}_{suffix.ToString(CultureInfo.InvariantCulture)}{safeExt}"));
                EnsurePathInsideRoot(candidate, rootWithSep);
                suffix++;
            }

            return candidate;
        }

        private static void EnsurePathInsideRoot(string candidateFullPath, string rootWithSeparator)
        {
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!candidateFullPath.StartsWith(rootWithSeparator, comparison))
            {
                throw new InvalidOperationException($"Resolved output path escapes the configured output root: {candidateFullPath}");
            }
        }

        private static string SanitizePathSegment(string? segment, string fallback)
        {
            return SanitizeFileName(segment, fallback);
        }

        private static string SanitizeFileName(string? rawName, string fallback)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return fallback;
            }

            // Collapse traversal sequences and directory separators so asset names never escape outputRoot.
            string cleaned = rawName
                .Replace('\\', '_')
                .Replace('/', '_')
                .Replace(':', '_')
                .Replace("..", "_", StringComparison.Ordinal);

            var invalidChars = Path.GetInvalidFileNameChars();
            var sb = new StringBuilder(cleaned.Length);
            foreach (char c in cleaned)
            {
                if (Array.IndexOf(invalidChars, c) >= 0 || char.IsControl(c))
                {
                    sb.Append('_');
                }
                else
                {
                    sb.Append(c);
                }
            }

            string result = sb.ToString().Trim().TrimEnd('.');
            if (string.IsNullOrEmpty(result) || result == "." || result == "..")
            {
                return fallback;
            }

            return result;
        }

        private static string GetExportBaseName(AssetHandle handle, Object obj)
        {
            string? name = obj is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name)
                ? named.m_Name
                : handle.Name;

            if (string.IsNullOrWhiteSpace(name))
            {
                name = $"{handle.TypeString}_{handle.PathID.ToString(CultureInfo.InvariantCulture)}";
            }

            return name;
        }

        private static void EnsureParentDirectory(string filePath)
        {
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        internal static AssetsManager CreateHeadlessAssetsManager(bool useDecompressionCache, string targetPath, TextWriter stderr, bool lazyLoading = true)
        {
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
            return useDecompressionCache ? CliCaching.Attach(assetsManager, targetPath, stderr) : assetsManager;
        }

        private static void LoadPath(AssetsManager assetsManager, string targetPath)
        {
            if (Directory.Exists(targetPath))
            {
                assetsManager.LoadFolder(targetPath);
            }
            else
            {
                assetsManager.LoadFiles(targetPath);
            }
        }

        private static bool MatchesListFilter(AssetHandle handle, string? filter) =>
            string.IsNullOrEmpty(filter)
            || handle.Name.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || handle.Container.Contains(filter, StringComparison.OrdinalIgnoreCase)
            || handle.SerializedFileName.Contains(filter, StringComparison.OrdinalIgnoreCase);

        private static bool MatchesFileFilter(AssetHandle handle, string fileFilter)
        {
            if (string.Equals(handle.SerializedFileName, fileFilter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            if (!string.IsNullOrEmpty(handle.OriginalPath)
                && handle.OriginalPath.EndsWith(fileFilter, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
            return handle.SerializedFileName.Contains(fileFilter, StringComparison.OrdinalIgnoreCase);
        }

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
            switch (raw.ToLowerInvariant())
            {
                case "texture2d":
                    classId = ClassIDType.Texture2D;
                    return true;
                case "texture2darray":
                    classId = ClassIDType.Texture2DArray;
                    return true;
                case "textasset":
                    classId = ClassIDType.TextAsset;
                    return true;
                case "mesh":
                    classId = ClassIDType.Mesh;
                    return true;
                default:
                    if (CliAssetExporter.TryParseType(raw, out classId))
                    {
                        return true;
                    }

                    stderr.WriteLine($"Error: unsupported export type '{raw}'. Supported: {CliAssetExporter.SupportedTypeList}.");
                    return false;
            }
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
            writer.WriteLine($"  AssetStudio.CLI {CliLive2DExport.Usage}");
            writer.WriteLine("  AssetStudio.CLI --help | -h | --version");
            writer.WriteLine($"  AssetStudio.CLI {ObjectExportUsage}");
            writer.WriteLine("  AssetStudio.CLI extract-bundle <input file> --output <directory>");
            writer.WriteLine("  AssetStudio.CLI scan <path> [--format text|json|jsonl|csv]");
            writer.WriteLine("  AssetStudio.CLI list <path> [--type <ClassID>] [--filter <substring>] [--format text|json|jsonl|csv]");
            writer.WriteLine("  AssetStudio.CLI inspect <path> --path-id <id> [--file <name>] [--format text|json]");
            writer.WriteLine("  AssetStudio.CLI export <path> --output <dir> [--filter <substring>] [--file <serialized file name> --path-id <id>] [--type <type>[,<type>...]|all] [--image-format png|webp|tga|jpeg|bmp] [--model-format glb|gltf|fbx] [--assemblies <Managed folder>] [--format text|json] [--report <json file>] [--dry-run]");
            writer.WriteLine($"  AssetStudio.CLI {CliBatchExportCommand.Usage}");
            writer.WriteLine($"      export types: {CliAssetExporter.SupportedTypeList}");
            writer.WriteLine("      without --type: all supported types for a selection, or Texture2D, Texture2DArray, TextAsset and Mesh for bulk export");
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
            CliAnalysisCommands.WriteStructuredCommandsUsage(writer);
        }
    }
}
