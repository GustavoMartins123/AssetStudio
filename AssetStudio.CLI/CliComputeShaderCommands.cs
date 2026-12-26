#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Threading;

namespace AssetStudio.CLI;

public static class CliComputeShaderCommands
{
    public const string CommandName = "compute";
    public const string InspectUsage =
        "compute inspect <input> [--name <filter>] [--platform <renderer>] [--kernel <name>] [--disasm] [--format text|json|ndjson] [--json]";
    public const string ExportUsage =
        "compute export <input> --output <dir> [--name <filter>] [--platform <renderer>] [--disasm] [--meta] [--format text|json|ndjson] [--json]";

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private const int StreamBufferSize = 64 * 1024;

    private enum ComputeOutputFormat
    {
        Text = 0,
        Json = 1,
        Ndjson = 2
    }

    public static bool TryDispatch(
        string command,
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        CancellationToken cancellationToken,
        out int exitCode) =>
        TryDispatch(command, subArgs, stdout, stderr, useDecompressionCache: true, cancellationToken, out exitCode);

    public static bool TryDispatch(
        string command,
        string[] subArgs,
        TextWriter stdout,
        TextWriter stderr,
        bool useDecompressionCache,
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

        if (subArgs.Length == 0)
        {
            stderr.WriteLine("Error: missing subcommand for 'compute'. Supported: inspect, export.");
            PrintHelp(stderr);
            exitCode = CliRunner.ExitInvalidArguments;
            return true;
        }

        string subCommand = subArgs[0];
        if (IsHelpToken(subCommand) || string.Equals(subCommand, "help", StringComparison.OrdinalIgnoreCase))
        {
            PrintHelp(stdout);
            exitCode = CliRunner.ExitSuccess;
            return true;
        }

        string[] remaining = subArgs.Skip(1).ToArray();
        if (remaining.Any(IsHelpToken))
        {
            if (string.Equals(subCommand, "inspect", StringComparison.OrdinalIgnoreCase))
            {
                PrintInspectHelp(stdout);
            }
            else if (string.Equals(subCommand, "export", StringComparison.OrdinalIgnoreCase))
            {
                PrintExportHelp(stdout);
            }
            else
            {
                PrintHelp(stdout);
            }
            exitCode = CliRunner.ExitSuccess;
            return true;
        }

        exitCode = subCommand.ToLowerInvariant() switch
        {
            "inspect" => RunInspect(remaining, stdout, stderr, useDecompressionCache, cancellationToken),
            "export" => RunExport(remaining, stdout, stderr, useDecompressionCache, cancellationToken),
            _ => CliRunner.InvalidArg(stderr, $"Unknown 'compute' subcommand '{subCommand}'. Supported: inspect, export.")
        };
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

    public static bool TryPrintCommandHelp(string command, string[] subArgs, TextWriter stdout)
    {
        if (!string.Equals(command, CommandName, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ArgumentNullException.ThrowIfNull(stdout);
        if (subArgs is { Length: > 0 })
        {
            if (string.Equals(subArgs[0], "inspect", StringComparison.OrdinalIgnoreCase))
            {
                PrintInspectHelp(stdout);
                return true;
            }
            if (string.Equals(subArgs[0], "export", StringComparison.OrdinalIgnoreCase))
            {
                PrintExportHelp(stdout);
                return true;
            }
        }

        PrintHelp(stdout);
        return true;
    }

    public static void WriteUsageSummary(TextWriter writer)
    {
        ArgumentNullException.ThrowIfNull(writer);
        writer.WriteLine($"  AssetStudio.CLI {InspectUsage}");
        writer.WriteLine($"  AssetStudio.CLI {ExportUsage}");
    }

    private static void PrintHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI compute - Inspect and reconstruct compiled Unity ComputeShader (ClassID 72) assets");
        writer.WriteLine("Usage:");
        WriteUsageSummary(writer);
        writer.WriteLine("Subcommands:");
        writer.WriteLine("  inspect    Inspect variants, kernels, thread groups, keywords, resources, bytecode metadata, and optional disassembly.");
        writer.WriteLine("  export     Stream reconstructed .compute source, optional canonical .compute.meta, and optional .disasm.txt.");
        writer.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 3=partial failure, 130=cancelled.");
    }

    private static void PrintInspectHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI compute inspect - Inspect compiled ComputeShader assets");
        writer.WriteLine("Usage:");
        writer.WriteLine($"  AssetStudio.CLI {InspectUsage}");
        writer.WriteLine("Options:");
        writer.WriteLine("  --name <filter>          Case-insensitive substring filter on ComputeShader asset name.");
        writer.WriteLine("  --platform <renderer>    Filter variants by renderer (e.g., Direct3D11, Direct3D12, Vulkan, WebGPU, Metal, OpenGLCore, OpenGLES3).");
        writer.WriteLine("  --kernel <name>          Case-insensitive substring filter on kernel name.");
        writer.WriteLine("  --disasm                 Include per-kernel bytecode disassembly.");
        writer.WriteLine("  --format text|json|ndjson Output format (default: text).");
        writer.WriteLine("  --json                   Shorthand for --format json.");
    }

    private static void PrintExportHelp(TextWriter writer)
    {
        writer.WriteLine("AssetStudio.CLI compute export - Reconstruct and export ComputeShader assets");
        writer.WriteLine("Usage:");
        writer.WriteLine($"  AssetStudio.CLI {ExportUsage}");
        writer.WriteLine("Options:");
        writer.WriteLine("  -o, --output <dir>       Destination output directory (required).");
        writer.WriteLine("  --name <filter>          Case-insensitive substring filter on ComputeShader asset name.");
        writer.WriteLine("  --platform <renderer>    Filter assets by renderer and select preferred reconstruction/disassembly platform.");
        writer.WriteLine("  --disasm                 Emit companion <Name>.disasm.txt disassembly file.");
        writer.WriteLine("  --meta                   Emit canonical <Name>.compute.meta (ComputeShaderImporter or ShaderIncludeImporter).");
        writer.WriteLine("  --format text|json|ndjson Output format (default: text).");
        writer.WriteLine("  --json                   Shorthand for --format json.");
    }

    private static int RunInspect(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        bool useDecompressionCache,
        CancellationToken cancellationToken)
    {
        string? inputPath = null;
        string? nameFilter = null;
        ComputeShaderRenderer? platformFilter = null;
        string? kernelFilter = null;
        bool includeDisasm = false;
        ComputeOutputFormat format = ComputeOutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--name", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--name", stderr, out nameFilter))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--platform", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--platform", stderr, out string? rawPlatform)
                    || !TryParseRenderer(rawPlatform!, stderr, out var parsedRenderer))
                {
                    return CliRunner.ExitInvalidArguments;
                }
                platformFilter = parsedRenderer;
            }
            else if (string.Equals(arg, "--kernel", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--kernel", stderr, out kernelFilter))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--disasm", StringComparison.Ordinal))
            {
                includeDisasm = true;
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? rawFormat)
                    || !TryParseFormat(rawFormat!, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                format = ComputeOutputFormat.Json;
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for 'compute inspect'.");
            }
            else if (inputPath == null)
            {
                inputPath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'compute inspect'.");
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            return CliRunner.InvalidArg(stderr, "Missing required <input> argument for 'compute inspect'.");
        }

        if (!Directory.Exists(inputPath) && !File.Exists(inputPath))
        {
            stderr.WriteLine($"Error: path does not exist: {inputPath}");
            return CliRunner.ExitRuntimeError;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var assetsManager = CliRunner.CreateHeadlessAssetsManager(useDecompressionCache, inputPath, stderr);
            CliRunner.LoadPath(assetsManager, inputPath, cancellationToken);

            long inspectedCount = 0;
            long succeededCount = 0;
            long failedCount = 0;
            int processed = 0;

            using var ndjsonWriter = format == ComputeOutputFormat.Ndjson
                ? new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true)
                : null;

            if (format == ComputeOutputFormat.Json)
            {
                stdout.WriteLine("{");
                stdout.WriteLine($"  \"schemaVersion\": {CliStructuredJson.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)},");
                stdout.WriteLine("  \"command\": \"compute inspect\",");
                stdout.WriteLine($"  \"input\": {JsonSerializer.Serialize(inputPath, CliRunner.JsonCompactOptions)},");
                stdout.WriteLine("  \"computeShaders\": [");
            }

            foreach (var (handle, _) in CliAssetCatalog.EnumerateAssetHandles(assetsManager, ClassIDType.ComputeShader, pathId: null, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!MatchesPreliminaryNameFilter(handle.Name, nameFilter))
                {
                    continue;
                }

                Object? resolved = null;
                try
                {
                    resolved = ResolveComputeShaderObject(assetsManager, handle);
                    if (resolved == null)
                    {
                        failedCount++;
                        stderr.WriteLine($"Error: failed to resolve ComputeShader PathID {handle.PathID} in '{handle.SerializedFileName}'.");
                        continue;
                    }

                    var report = ComputeShaderInspector.TryInspect(resolved);
                    string effectiveName = !string.IsNullOrEmpty(report.Name)
                        ? report.Name
                        : (resolved is NamedObject named && !string.IsNullOrEmpty(named.m_Name) ? named.m_Name : handle.Name);

                    if (!MatchesNameFilter(effectiveName, nameFilter))
                    {
                        continue;
                    }

                    var dto = BuildInspectDto(handle, effectiveName, report, platformFilter, kernelFilter, includeDisasm, cancellationToken);
                    if (dto == null)
                    {
                        continue;
                    }

                    if (report.Success)
                    {
                        succeededCount++;
                    }
                    else
                    {
                        failedCount++;
                    }

                    switch (format)
                    {
                        case ComputeOutputFormat.Text:
                            WriteInspectText(stdout, dto);
                            break;
                        case ComputeOutputFormat.Ndjson:
                            ndjsonWriter!.WriteRecord("computeShader", dto);
                            break;
                        case ComputeOutputFormat.Json:
                            if (inspectedCount > 0)
                            {
                                stdout.WriteLine(",");
                            }
                            stdout.Write(IndentJsonLines(JsonSerializer.Serialize(dto, CliRunner.JsonIndentedOptions), "    "));
                            break;
                    }

                    inspectedCount++;
                }
                finally
                {
                    LazyAssetResolutionService.UnloadAsset(handle);
                    processed++;
                    if ((processed & 7) == 0)
                    {
                        assetsManager.LruCache.EvictToBudget();
                    }
                }
            }

            sw.Stop();

            if (format == ComputeOutputFormat.Json)
            {
                if (inspectedCount > 0)
                {
                    stdout.WriteLine();
                }
                stdout.WriteLine("  ],");
                stdout.WriteLine($"  \"count\": {inspectedCount.ToString(CultureInfo.InvariantCulture)},");
                stdout.WriteLine($"  \"failedCount\": {failedCount.ToString(CultureInfo.InvariantCulture)},");
                stdout.WriteLine($"  \"elapsedMs\": {sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)}");
                stdout.WriteLine("}");
            }
            else if (format == ComputeOutputFormat.Ndjson)
            {
                int exit = failedCount == 0 ? CliRunner.ExitSuccess : (succeededCount > 0 ? CliRunner.ExitPartialFailure : CliRunner.ExitRuntimeError);
                string status = failedCount == 0 ? "Completed" : (succeededCount > 0 ? "Partial" : "Failed");
                ndjsonWriter!.WriteSummary(
                    new
                    {
                        input = inputPath,
                        count = inspectedCount,
                        failedCount,
                        elapsedMs = sw.ElapsedMilliseconds
                    },
                    command: "compute inspect",
                    status: status,
                    exitCode: exit);
                return exit;
            }
            else
            {
                stdout.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"Inspected {inspectedCount} ComputeShader asset(s) ({failedCount} failed, {sw.ElapsedMilliseconds} ms)."));
            }

            if (failedCount == 0)
            {
                return CliRunner.ExitSuccess;
            }
            return succeededCount > 0 ? CliRunner.ExitPartialFailure : CliRunner.ExitRuntimeError;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("ComputeShader inspection cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error inspecting ComputeShaders in '{inputPath}': {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    private static int RunExport(
        string[] args,
        TextWriter stdout,
        TextWriter stderr,
        bool useDecompressionCache,
        CancellationToken cancellationToken)
    {
        string? inputPath = null;
        string? outputDir = null;
        string? nameFilter = null;
        ComputeShaderRenderer? platformFilter = null;
        bool includeDisasm = false;
        bool includeMeta = false;
        ComputeOutputFormat format = ComputeOutputFormat.Text;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputDir))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--name", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--name", stderr, out nameFilter))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--platform", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--platform", stderr, out string? rawPlatform)
                    || !TryParseRenderer(rawPlatform!, stderr, out var parsedRenderer))
                {
                    return CliRunner.ExitInvalidArguments;
                }
                platformFilter = parsedRenderer;
            }
            else if (string.Equals(arg, "--disasm", StringComparison.Ordinal))
            {
                includeDisasm = true;
            }
            else if (string.Equals(arg, "--meta", StringComparison.Ordinal))
            {
                includeMeta = true;
            }
            else if (string.Equals(arg, "--format", StringComparison.Ordinal))
            {
                if (!CliRunner.TryReadOptionValue(args, ref i, "--format", stderr, out string? rawFormat)
                    || !TryParseFormat(rawFormat!, stderr, out format))
                {
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else if (string.Equals(arg, "--json", StringComparison.Ordinal))
            {
                format = ComputeOutputFormat.Json;
            }
            else if (arg.StartsWith('-'))
            {
                return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for 'compute export'.");
            }
            else if (inputPath == null)
            {
                inputPath = arg;
            }
            else
            {
                return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'compute export'.");
            }
        }

        if (string.IsNullOrWhiteSpace(inputPath))
        {
            return CliRunner.InvalidArg(stderr, "Missing required <input> argument for 'compute export'.");
        }

        if (string.IsNullOrWhiteSpace(outputDir))
        {
            return CliRunner.InvalidArg(stderr, "Missing required --output <dir> option for 'compute export'.");
        }

        if (!Directory.Exists(inputPath) && !File.Exists(inputPath))
        {
            stderr.WriteLine($"Error: path does not exist: {inputPath}");
            return CliRunner.ExitRuntimeError;
        }

        var sw = Stopwatch.StartNew();
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            string fullOutputDir = Path.GetFullPath(outputDir);
            Directory.CreateDirectory(fullOutputDir);

            using var assetsManager = CliRunner.CreateHeadlessAssetsManager(useDecompressionCache, inputPath, stderr);
            CliRunner.LoadPath(assetsManager, inputPath, cancellationToken);

            var usedStems = new HashSet<string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
            var exportOptions = platformFilter.HasValue
                ? ComputeShaderExportOptions.Default with { PreferredRenderer = platformFilter }
                : ComputeShaderExportOptions.Default;

            long exportedCount = 0;
            long failedCount = 0;
            int processed = 0;

            using var ndjsonWriter = format == ComputeOutputFormat.Ndjson
                ? new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true)
                : null;

            if (format == ComputeOutputFormat.Json)
            {
                stdout.WriteLine("{");
                stdout.WriteLine($"  \"schemaVersion\": {CliStructuredJson.CurrentSchemaVersion.ToString(CultureInfo.InvariantCulture)},");
                stdout.WriteLine("  \"command\": \"compute export\",");
                stdout.WriteLine($"  \"input\": {JsonSerializer.Serialize(inputPath, CliRunner.JsonCompactOptions)},");
                stdout.WriteLine($"  \"outputDirectory\": {JsonSerializer.Serialize(fullOutputDir, CliRunner.JsonCompactOptions)},");
                stdout.WriteLine($"  \"includeMeta\": {(includeMeta ? "true" : "false")},");
                stdout.WriteLine($"  \"includeDisassembly\": {(includeDisasm ? "true" : "false")},");
                stdout.WriteLine("  \"exported\": [");
            }

            foreach (var (handle, _) in CliAssetCatalog.EnumerateAssetHandles(assetsManager, ClassIDType.ComputeShader, pathId: null, cancellationToken))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!MatchesPreliminaryNameFilter(handle.Name, nameFilter))
                {
                    continue;
                }

                try
                {
                    var resolved = ResolveComputeShaderObject(assetsManager, handle);
                    if (resolved == null)
                    {
                        failedCount++;
                        stderr.WriteLine($"Error: failed to resolve ComputeShader PathID {handle.PathID} in '{handle.SerializedFileName}'.");
                        continue;
                    }

                    var report = ComputeShaderInspector.TryInspect(resolved);
                    string effectiveName = !string.IsNullOrEmpty(report.Name)
                        ? report.Name
                        : (resolved is NamedObject named && !string.IsNullOrEmpty(named.m_Name) ? named.m_Name : handle.Name);

                    if (!MatchesNameFilter(effectiveName, nameFilter))
                    {
                        continue;
                    }

                    if (!report.Success)
                    {
                        failedCount++;
                        var firstError = report.Diagnostics.FirstOrDefault(static d => d.Severity == ComputeShaderDiagnosticSeverity.Error);
                        string detail = firstError != null ? $"{firstError.Code}: {firstError.Message}" : "Failed to parse ComputeShader payload.";
                        stderr.WriteLine($"Failed: ComputeShader {handle.PathID} ({effectiveName}): {detail}");
                        continue;
                    }

                    if (platformFilter.HasValue && !report.Variants.Any(v => v.TargetRenderer == platformFilter.Value))
                    {
                        continue;
                    }

                    string stem = AllocateUniqueStem(usedStems, effectiveName, handle.PathID);
                    string computePath = EnsureChildPath(fullOutputDir, stem + ".compute");
                    SafePathValidator.ValidateWritableOutputFilePath(computePath);

                    using (var fs = new FileStream(computePath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize))
                    using (var writer = new StreamWriter(fs, Utf8NoBom, StreamBufferSize) { NewLine = "\n" })
                    {
                        ComputeShaderExporter.WriteReconstructedComputeShader(writer, report, exportOptions, cancellationToken);
                    }

                    string guid = UnityProjectGuidUtility.ComputeAssetGuid("ComputeShader", handle.SerializedFileName, handle.PathID, stem);
                    string? metaPath = null;
                    if (includeMeta)
                    {
                        metaPath = EnsureChildPath(fullOutputDir, stem + ".compute.meta");
                        SafePathValidator.ValidateWritableOutputFilePath(metaPath);
                        using var metaFs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 8 * 1024);
                        using var metaWriter = new StreamWriter(metaFs, Utf8NoBom, 4 * 1024) { NewLine = "\n" };
                        ComputeShaderExporter.WriteComputeShaderMeta(metaWriter, guid, report);
                    }

                    string? disasmPath = null;
                    if (includeDisasm)
                    {
                        string disasmFileName = stem + ".disasm.txt";
                        disasmPath = EnsureChildPath(fullOutputDir, disasmFileName);
                        SafePathValidator.ValidateWritableOutputFilePath(disasmPath);
                        using (var disasmFs = new FileStream(disasmPath, FileMode.Create, FileAccess.Write, FileShare.None, StreamBufferSize))
                        using (var disasmWriter = new StreamWriter(disasmFs, Utf8NoBom, StreamBufferSize) { NewLine = "\n" })
                        {
                            ComputeShaderExporter.WriteDisassembly(disasmWriter, report, platformFilter, cancellationToken);
                        }

                        if (includeMeta)
                        {
                            string disasmMetaPath = EnsureChildPath(fullOutputDir, disasmFileName + ".meta");
                            SafePathValidator.ValidateWritableOutputFilePath(disasmMetaPath);
                            string disasmGuid = UnityProjectGuidUtility.ComputeAssetGuid("ComputeShaderDisassembly", handle.SerializedFileName, handle.PathID, disasmFileName);
                            WriteDisassemblyMeta(disasmMetaPath, disasmGuid);
                        }
                    }

                    var platforms = report.Variants
                        .Select(static v => ComputeShaderInspector.GetRendererDisplayName(v.TargetRenderer))
                        .Distinct(StringComparer.Ordinal)
                        .ToList();
                    int counterCount = report.Variants.Sum(static v => v.KernelParents.Sum(static p => p.UniqueVariants.Sum(static u => u.CounterResources.Count)));
                    int indirectCount = report.Variants.Sum(static v => v.KernelParents.Sum(static p => p.UniqueVariants.Sum(static u => u.IndirectArgumentBuffers.Count)));
                    var diagnostics = CollectDiagnosticStrings(report);

                    var exportDto = new ComputeShaderExportRecord(
                        Name: effectiveName,
                        PathId: handle.PathID,
                        SourceFile: handle.SerializedFileName,
                        ComputePath: computePath,
                        MetaPath: metaPath,
                        DisassemblyPath: disasmPath,
                        DeterministicGuid: guid,
                        RecoveryKind: "StructuralReconstruction",
                        ImporterKind: report.IsIncludeOnly ? "ShaderIncludeImporter" : "ComputeShaderImporter",
                        IsIncludeOnly: report.IsIncludeOnly,
                        Success: report.Success,
                        Platforms: platforms,
                        KernelCount: report.TotalKernelParentCount,
                        UniqueVariantCount: report.TotalUniqueVariantCount,
                        CounterResourceCount: counterCount,
                        IndirectArgBufferCount: indirectCount,
                        Diagnostics: diagnostics);

                    switch (format)
                    {
                        case ComputeOutputFormat.Text:
                            string extras = string.Concat(
                                metaPath != null ? " + .meta" : string.Empty,
                                disasmPath != null ? " + .disasm.txt" : string.Empty);
                            stdout.WriteLine($"Exported: {computePath}{extras} ({exportDto.KernelCount} kernel(s), {exportDto.UniqueVariantCount} variant(s), {exportDto.ImporterKind})");
                            break;
                        case ComputeOutputFormat.Ndjson:
                            ndjsonWriter!.WriteRecord("computeShaderExport", exportDto);
                            break;
                        case ComputeOutputFormat.Json:
                            if (exportedCount > 0)
                            {
                                stdout.WriteLine(",");
                            }
                            stdout.Write(IndentJsonLines(JsonSerializer.Serialize(exportDto, CliRunner.JsonIndentedOptions), "    "));
                            break;
                    }

                    exportedCount++;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failedCount++;
                    stderr.WriteLine($"Failed: ComputeShader {handle.PathID} ({handle.Name}): {ex.Message}");
                }
                finally
                {
                    LazyAssetResolutionService.UnloadAsset(handle);
                    processed++;
                    if ((processed & 7) == 0)
                    {
                        assetsManager.LruCache.EvictToBudget();
                    }
                }
            }

            sw.Stop();
            int exitCode = failedCount == 0
                ? CliRunner.ExitSuccess
                : (exportedCount > 0 ? CliRunner.ExitPartialFailure : CliRunner.ExitRuntimeError);

            if (format == ComputeOutputFormat.Json)
            {
                if (exportedCount > 0)
                {
                    stdout.WriteLine();
                }
                stdout.WriteLine("  ],");
                stdout.WriteLine($"  \"exportedCount\": {exportedCount.ToString(CultureInfo.InvariantCulture)},");
                stdout.WriteLine($"  \"failedCount\": {failedCount.ToString(CultureInfo.InvariantCulture)},");
                stdout.WriteLine($"  \"elapsedMs\": {sw.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture)}");
                stdout.WriteLine("}");
            }
            else if (format == ComputeOutputFormat.Ndjson)
            {
                ndjsonWriter!.WriteSummary(
                    new
                    {
                        input = inputPath,
                        outputDirectory = fullOutputDir,
                        includeMeta,
                        includeDisassembly = includeDisasm,
                        exportedCount,
                        failedCount,
                        elapsedMs = sw.ElapsedMilliseconds
                    },
                    command: "compute export",
                    status: failedCount == 0 ? "Completed" : (exportedCount > 0 ? "Partial" : "Failed"),
                    exitCode: exitCode);
            }
            else
            {
                stdout.WriteLine(string.Create(
                    CultureInfo.InvariantCulture,
                    $"ComputeShader export complete: {exportedCount} exported, {failedCount} failed ({sw.ElapsedMilliseconds} ms) -> {fullOutputDir}"));
            }

            return exitCode;
        }
        catch (OperationCanceledException)
        {
            stderr.WriteLine("ComputeShader export cancelled.");
            return CliRunner.ExitCancelled;
        }
        catch (Exception ex)
        {
            stderr.WriteLine($"Error exporting ComputeShaders from '{inputPath}': {ex.Message}");
            return CliRunner.ExitRuntimeError;
        }
    }

    private static Object? ResolveComputeShaderObject(AssetsManager assetsManager, AssetHandle handle)
    {
        if (handle.RealObject != null)
        {
            return handle.RealObject;
        }

        if (handle.SourceFile != null && handle.SourceFile.TryGetObject(handle.PathID, out var existing) && existing != null)
        {
            return existing;
        }

        return assetsManager.ResolveHandle(handle);
    }

    private static ComputeShaderInspectRecord? BuildInspectDto(
        AssetHandle handle,
        string effectiveName,
        ComputeShaderInspectionReport report,
        ComputeShaderRenderer? platformFilter,
        string? kernelFilter,
        bool includeDisasm,
        CancellationToken cancellationToken)
    {
        var variants = new List<ComputeShaderVariantDto>(report.Variants.Count);
        int totalKernels = 0;
        int totalUniqueVariants = 0;
        int totalCounters = 0;
        int totalIndirect = 0;

        for (int v = 0; v < report.Variants.Count; v++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var variant = report.Variants[v];
            if (platformFilter.HasValue && variant.TargetRenderer != platformFilter.Value)
            {
                continue;
            }

            var kernelParents = new List<ComputeShaderKernelParentDto>(variant.KernelParents.Count);
            for (int p = 0; p < variant.KernelParents.Count; p++)
            {
                var parent = variant.KernelParents[p];
                if (!string.IsNullOrWhiteSpace(kernelFilter)
                    && !parent.Name.Contains(kernelFilter, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                var uniqueVariants = new List<ComputeShaderKernelVariantDto>(parent.UniqueVariants.Count);
                for (int u = 0; u < parent.UniqueVariants.Count; u++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var uv = parent.UniqueVariants[u];
                    totalCounters += uv.CounterResources.Count;
                    totalIndirect += uv.IndirectArgumentBuffers.Count;

                    ComputeShaderDisassemblyDto? disasmDto = null;
                    if (includeDisasm)
                    {
                        var disasm = ComputeShaderInspector.DisassembleKernel(uv, cancellationToken);
                        disasmDto = new ComputeShaderDisassemblyDto(
                            disasm.Success,
                            disasm.Format.ToString(),
                            disasm.Text,
                            disasm.Diagnostic);
                    }

                    uniqueVariants.Add(new ComputeShaderKernelVariantDto(
                        KernelName: uv.KernelName,
                        UniqueVariantIndex: uv.UniqueVariantIndex,
                        CacheKey: uv.CacheKey,
                        Keywords: uv.Keywords,
                        KeywordAliases: uv.KeywordAliases,
                        ThreadGroupSize: [uv.ThreadGroupSizeX, uv.ThreadGroupSizeY, uv.ThreadGroupSizeZ],
                        Requirements: uv.Requirements,
                        RequirementsHex: $"0x{uv.Requirements:X}",
                        BytecodeFormat: uv.BytecodeFormat.ToString(),
                        BytecodeSize: uv.BytecodeSize,
                        ConstantBufferVariantIndices: uv.ConstantBufferVariantIndices,
                        ConstantBuffers: uv.ConstantBuffers.Select(MapResource).ToList(),
                        Textures: uv.Textures.Select(MapResource).ToList(),
                        BuiltinSamplers: uv.BuiltinSamplers.Select(MapSampler).ToList(),
                        InBuffers: uv.InBuffers.Select(MapResource).ToList(),
                        OutBuffers: uv.OutBuffers.Select(MapResource).ToList(),
                        CounterResources: uv.CounterResources.Select(MapResource).ToList(),
                        IndirectArgumentBuffers: uv.IndirectArgumentBuffers.Select(MapResource).ToList(),
                        BytecodeReflection: MapReflection(uv.BytecodeReflection),
                        Diagnostics: uv.Diagnostics.Select(MapDiagnostic).ToList(),
                        Disassembly: disasmDto));
                }

                totalKernels++;
                totalUniqueVariants += uniqueVariants.Count;
                kernelParents.Add(new ComputeShaderKernelParentDto(
                    Name: parent.Name,
                    GlobalKeywords: parent.GlobalKeywords,
                    LocalKeywords: parent.LocalKeywords,
                    DynamicKeywords: parent.DynamicKeywords,
                    ValidKeywords: parent.ValidKeywords,
                    InvalidKeywords: parent.InvalidKeywords,
                    VariantAliases: parent.VariantAliases.Select(static a => new ComputeShaderVariantAliasDto(a.KeywordKey, a.Keywords, a.UniqueVariantIndex)).ToList(),
                    UniqueVariants: uniqueVariants));
            }

            if (!string.IsNullOrWhiteSpace(kernelFilter) && kernelParents.Count == 0)
            {
                continue;
            }

            variants.Add(new ComputeShaderVariantDto(
                TargetRenderer: variant.TargetRenderer.ToString(),
                RendererName: ComputeShaderInspector.GetRendererDisplayName(variant.TargetRenderer),
                RawTargetRenderer: variant.RawTargetRenderer,
                MappedPlatform: variant.MappedPlatform.ToString(),
                TargetLevel: variant.TargetLevel,
                ResourcesResolved: variant.ResourcesResolved,
                ConstantBuffers: variant.ConstantBuffers.Select(MapConstantBuffer).ToList(),
                KernelParents: kernelParents));
        }

        if ((platformFilter.HasValue || !string.IsNullOrWhiteSpace(kernelFilter)) && variants.Count == 0)
        {
            return null;
        }

        return new ComputeShaderInspectRecord(
            Name: effectiveName,
            PathId: handle.PathID,
            SourceFile: handle.SerializedFileName,
            OriginalPath: handle.OriginalPath,
            Success: report.Success,
            IsIncludeOnly: report.IsIncludeOnly,
            UnityVersion: FormatVersion(report.UnityVersion),
            EffectiveUnityVersion: FormatVersion(report.EffectiveUnityVersion),
            ParsedWithTypeTreeFallback: report.ParsedWithTypeTreeFallback,
            BytesConsumed: report.BytesConsumed,
            TotalPayloadBytes: report.TotalPayloadBytes,
            TrailingBytes: report.TrailingBytes,
            VariantCount: variants.Count,
            KernelCount: totalKernels,
            UniqueVariantCount: totalUniqueVariants,
            CounterResourceCount: totalCounters,
            IndirectArgBufferCount: totalIndirect,
            Variants: variants,
            Diagnostics: report.Diagnostics.Select(MapDiagnostic).ToList());
    }

    private static void WriteInspectText(TextWriter stdout, ComputeShaderInspectRecord record)
    {
        stdout.WriteLine($"ComputeShader: {record.Name} [PathID={record.PathId}, Source={record.SourceFile}]");
        stdout.WriteLine($"  UnityVersion: {record.UnityVersion} (Effective: {record.EffectiveUnityVersion}) | Success: {record.Success} | IncludeOnly: {record.IsIncludeOnly} | Payload: {record.BytesConsumed}/{record.TotalPayloadBytes} B (Trailing: {record.TrailingBytes} B)");
        if (record.ParsedWithTypeTreeFallback)
        {
            stdout.WriteLine("  ParserMode:   Embedded TypeTree Fallback");
        }
        stdout.WriteLine($"  Summary:      {record.VariantCount} platform variant(s), {record.KernelCount} kernel parent(s), {record.UniqueVariantCount} unique variant(s), {record.CounterResourceCount} counter resource(s), {record.IndirectArgBufferCount} indirect arg buffer(s)");

        foreach (var diag in record.Diagnostics)
        {
            stdout.WriteLine($"  Diagnostic [{diag.Severity}] {diag.Code}: {diag.Message}");
        }

        foreach (var variant in record.Variants)
        {
            stdout.WriteLine($"  Platform: {variant.RendererName} (raw={variant.RawTargetRenderer}, targetLevel={variant.TargetLevel}, mapped={variant.MappedPlatform}, resourcesResolved={variant.ResourcesResolved})");
            if (variant.ConstantBuffers.Count > 0)
            {
                stdout.WriteLine($"    ConstantBuffers ({variant.ConstantBuffers.Count}):");
                foreach (var cb in variant.ConstantBuffers)
                {
                    stdout.WriteLine($"      [{cb.VariantBufferIndex}] {cb.Name} ({cb.ByteSize} B, {cb.Params.Count} param(s))");
                    foreach (var p in cb.Params)
                    {
                        stdout.WriteLine($"        - {p.Name}: {p.Type} ({p.RowCount}x{p.ColCount}, array={p.ArraySize}, offset={p.Offset})");
                    }
                }
            }

            foreach (var parent in variant.KernelParents)
            {
                stdout.WriteLine($"    Kernel: {parent.Name} ({parent.UniqueVariants.Count} unique variant(s), {parent.VariantAliases.Count} alias(es))");
                if (parent.GlobalKeywords.Count > 0) stdout.WriteLine($"      GlobalKeywords:  {string.Join(", ", parent.GlobalKeywords)}");
                if (parent.LocalKeywords.Count > 0) stdout.WriteLine($"      LocalKeywords:   {string.Join(", ", parent.LocalKeywords)}");
                if (parent.DynamicKeywords.Count > 0) stdout.WriteLine($"      DynamicKeywords: {string.Join(", ", parent.DynamicKeywords)}");
                if (parent.ValidKeywords.Count > 0) stdout.WriteLine($"      ValidKeywords:   {string.Join(", ", parent.ValidKeywords)}");
                if (parent.InvalidKeywords.Count > 0) stdout.WriteLine($"      InvalidKeywords: {string.Join(", ", parent.InvalidKeywords)}");

                foreach (var uv in parent.UniqueVariants)
                {
                    string kwLabel = uv.Keywords.Count > 0 ? string.Join(" ", uv.Keywords) : "<default>";
                    stdout.WriteLine($"      Variant #{uv.UniqueVariantIndex}: keywords=[{kwLabel}] [numthreads({uv.ThreadGroupSize[0]}, {uv.ThreadGroupSize[1]}, {uv.ThreadGroupSize[2]})] requirements={uv.RequirementsHex} bytecode={uv.BytecodeFormat} ({uv.BytecodeSize} B)");
                    if (uv.ConstantBuffers.Count > 0)
                    {
                        stdout.WriteLine($"        CBs:        {string.Join(", ", uv.ConstantBuffers.Select(static r => $"{r.Name}@b{r.Slot}"))}");
                    }
                    if (uv.Textures.Count > 0)
                    {
                        stdout.WriteLine($"        Textures:   {string.Join(", ", uv.Textures.Select(static r => $"{r.Name}@t{r.Slot}(dim={r.TextureDimension},smp={r.SecondaryBindPoint})"))}");
                    }
                    if (uv.BuiltinSamplers.Count > 0)
                    {
                        stdout.WriteLine($"        Samplers:   {string.Join(", ", uv.BuiltinSamplers.Select(static s => $"{s.HlslSamplerName}@s{s.Slot}"))}");
                    }
                    if (uv.InBuffers.Count > 0)
                    {
                        stdout.WriteLine($"        InBuffers:  {string.Join(", ", uv.InBuffers.Select(static r => $"{r.Name}:{r.InferredKind}@t{r.Slot}"))}");
                    }
                    if (uv.OutBuffers.Count > 0)
                    {
                        stdout.WriteLine($"        OutBuffers: {string.Join(", ", uv.OutBuffers.Select(static r => $"{r.Name}:{r.InferredKind}@u{r.Slot}"))}");
                    }
                    if (uv.CounterResources.Count > 0)
                    {
                        stdout.WriteLine($"        Counters:   {string.Join(", ", uv.CounterResources.Select(static r => $"{r.Name}@u{r.Slot}(counterSlot={r.CounterSlot})"))}");
                    }
                    if (uv.IndirectArgumentBuffers.Count > 0)
                    {
                        stdout.WriteLine($"        Indirect:   {string.Join(", ", uv.IndirectArgumentBuffers.Select(static r => $"{r.Name}@{r.Slot}"))}");
                    }
                    foreach (var d in uv.Diagnostics)
                    {
                        stdout.WriteLine($"        Diagnostic [{d.Severity}] {d.Code}: {d.Message}");
                    }
                    if (uv.Disassembly != null)
                    {
                        stdout.WriteLine($"        --- Disassembly ({uv.Disassembly.Format}, success={uv.Disassembly.Success}) ---");
                        foreach (var line in uv.Disassembly.Text.Split('\n'))
                        {
                            stdout.WriteLine("        " + line.TrimEnd('\r'));
                        }
                    }
                }
            }
        }
    }

    private static ComputeShaderConstantBufferDto MapConstantBuffer(ComputeShaderConstantBufferReport cb) =>
        new(
            cb.VariantBufferIndex,
            cb.Name,
            cb.ByteSize,
            cb.Params.Select(static p => new ComputeShaderParamDto(p.Name, p.Type.ToString(), p.RawType, p.Offset, p.ArraySize, p.RowCount, p.ColCount)).ToList());

    private static ComputeShaderResourceDto MapResource(ComputeShaderResourceReport r) =>
        new(
            Name: r.Name,
            GeneratedName: r.GeneratedName,
            Slot: r.Slot,
            RawBindPoint: r.RawBindPoint,
            SecondaryBindPoint: r.SecondaryBindPoint,
            DescriptorSet: r.DecodedBindPoint.DescriptorSet,
            BindingFlags: r.DecodedBindPoint.BindingFlags,
            IsBitPacked: r.DecodedBindPoint.IsBitPacked,
            CounterOffset: r.CounterOffset,
            CounterSlot: r.CounterSlot,
            TextureDimension: r.TextureDimension,
            ResourceType: r.ResourceType,
            InferredKind: r.InferredKind.ToString(),
            StorageFormat: r.StorageFormat,
            ConstantBufferVariantIndex: r.ConstantBufferVariantIndex,
            ConstantBufferLayout: r.ConstantBufferLayout != null ? MapConstantBuffer(r.ConstantBufferLayout) : null);

    private static ComputeShaderSamplerDto MapSampler(ComputeShaderBuiltinSamplerReport s) =>
        new(
            s.HlslSamplerName,
            s.Slot,
            s.RawBindPoint,
            s.RawSamplerState,
            s.FilterMode,
            s.WrapU,
            s.WrapV,
            s.WrapW,
            s.CompareMode,
            s.IsComparison);

    private static ComputeShaderBytecodeReflectionDto MapReflection(ComputeShaderBytecodeReflection r) =>
        new(
            Format: r.Format.ToString(),
            ReflectedThreadsX: r.ReflectedThreadsX,
            ReflectedThreadsY: r.ReflectedThreadsY,
            ReflectedThreadsZ: r.ReflectedThreadsZ,
            EntryPoint: r.EntryPoint,
            SourcePathComment: r.SourcePathComment,
            ShaderModel: r.ShaderModel,
            CounterUavSlots: r.CounterUavSlots,
            ContainerChunks: r.ContainerChunks,
            WebGpuStorageFormats: r.WebGpuStorageFormats.Select(static e => new ComputeShaderGwcsFormatDto(e.EncodedBindPoint, e.BindingSlot, e.WgslOffset, e.FormatName)).ToList(),
            Resources: r.Resources.Select(static res => new ComputeShaderReflectedResourceDto(res.Name, res.Kind.ToString(), res.BindPoint, res.BindCount, res.DescriptorSet, res.ByteStride, res.Format)).ToList());

    private static ComputeShaderDiagnosticDto MapDiagnostic(ComputeShaderDiagnostic d) =>
        new(d.Severity.ToString(), d.Code, d.Message, d.StreamOffset);

    private static List<string> CollectDiagnosticStrings(ComputeShaderInspectionReport report)
    {
        var list = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Add(ComputeShaderDiagnostic d)
        {
            string s = $"[{d.Severity}] {d.Code}: {d.Message}";
            if (seen.Add(s))
            {
                list.Add(s);
            }
        }

        foreach (var d in report.Diagnostics) Add(d);
        foreach (var v in report.Variants)
        {
            foreach (var p in v.KernelParents)
            {
                foreach (var u in p.UniqueVariants)
                {
                    foreach (var d in u.Diagnostics) Add(d);
                }
            }
        }
        return list;
    }

    private static void WriteDisassemblyMeta(string metaPath, string guid)
    {
        using var fs = new FileStream(metaPath, FileMode.Create, FileAccess.Write, FileShare.None, 8 * 1024);
        using var sw = new StreamWriter(fs, Utf8NoBom, 4 * 1024) { NewLine = "\n" };
        sw.WriteLine("fileFormatVersion: 2");
        sw.WriteLine($"guid: {guid.Trim().ToLowerInvariant()}");
        sw.WriteLine("TextScriptImporter:");
        sw.WriteLine("  externalObjects: {}");
        sw.WriteLine("  userData: ");
        sw.WriteLine("  assetBundleName: ");
        sw.WriteLine("  assetBundleVariant: ");
    }

    private static string AllocateUniqueStem(HashSet<string> usedStems, string? rawName, long pathId)
    {
        string sanitized = AssetExportService.FixFileName(rawName);
        if (string.IsNullOrWhiteSpace(sanitized))
        {
            sanitized = $"ComputeShader_{Math.Abs(pathId).ToString(CultureInfo.InvariantCulture)}";
        }

        if (usedStems.Add(sanitized))
        {
            return sanitized;
        }

        string withPathId = $"{sanitized}_{Math.Abs(pathId).ToString(CultureInfo.InvariantCulture)}";
        if (usedStems.Add(withPathId))
        {
            return withPathId;
        }

        for (int suffix = 2; ; suffix++)
        {
            string candidate = $"{sanitized}_{suffix.ToString(CultureInfo.InvariantCulture)}";
            if (usedStems.Add(candidate))
            {
                return candidate;
            }
        }
    }

    private static string EnsureChildPath(string fullOutputDir, string fileName)
    {
        string full = Path.GetFullPath(Path.Combine(fullOutputDir, fileName));
        if (!AssetExportService.IsPathWithinRoot(full, fullOutputDir))
        {
            throw new InvalidOperationException($"Refusing to write outside output directory: '{fileName}'.");
        }
        return full;
    }

    private static bool MatchesPreliminaryNameFilter(string? indexedName, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(indexedName) || indexedName.StartsWith("Unnamed_", StringComparison.Ordinal))
        {
            return true;
        }

        return indexedName.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static bool MatchesNameFilter(string? assetName, string? filter)
    {
        if (string.IsNullOrWhiteSpace(filter))
        {
            return true;
        }

        return !string.IsNullOrEmpty(assetName)
            && assetName.Contains(filter.Trim(), StringComparison.OrdinalIgnoreCase);
    }

    private static string FormatVersion(int[]? version)
    {
        if (version == null || version.Length == 0)
        {
            return "unknown";
        }
        return string.Join(".", version);
    }

    private static string IndentJsonLines(string json, string indent)
    {
        var sb = new StringBuilder(json.Length + 64);
        using var reader = new StringReader(json);
        bool first = true;
        string? line;
        while ((line = reader.ReadLine()) != null)
        {
            if (!first)
            {
                sb.AppendLine();
            }
            first = false;
            sb.Append(indent);
            sb.Append(line);
        }
        return sb.ToString();
    }

    private static bool TryParseFormat(string raw, TextWriter stderr, out ComputeOutputFormat format)
    {
        switch (raw.Trim().ToLowerInvariant())
        {
            case "text":
                format = ComputeOutputFormat.Text;
                return true;
            case "json":
                format = ComputeOutputFormat.Json;
                return true;
            case "ndjson":
                format = ComputeOutputFormat.Ndjson;
                return true;
            default:
                format = ComputeOutputFormat.Text;
                stderr.WriteLine($"Error: unsupported format '{raw}'. Supported: text, json, ndjson.");
                return false;
        }
    }

    internal static bool TryParseRenderer(string raw, TextWriter stderr, out ComputeShaderRenderer renderer)
    {
        string trimmed = raw.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out int numeric)
            && Enum.IsDefined(typeof(ComputeShaderRenderer), numeric))
        {
            renderer = (ComputeShaderRenderer)numeric;
            return true;
        }

        if (Enum.TryParse<ComputeShaderRenderer>(trimmed, ignoreCase: true, out renderer)
            && Enum.IsDefined(typeof(ComputeShaderRenderer), renderer))
        {
            return true;
        }

        switch (trimmed.ToLowerInvariant())
        {
            case "d3d11":
            case "dx11":
                renderer = ComputeShaderRenderer.Direct3D11;
                return true;
            case "d3d12":
            case "dx12":
                renderer = ComputeShaderRenderer.Direct3D12;
                return true;
            case "d3d9":
            case "dx9":
                renderer = ComputeShaderRenderer.Direct3D9;
                return true;
            case "vk":
                renderer = ComputeShaderRenderer.Vulkan;
                return true;
            case "wgpu":
            case "wgsl":
            case "webgpu":
                renderer = ComputeShaderRenderer.WebGpu;
                return true;
            case "mtl":
                renderer = ComputeShaderRenderer.Metal;
                return true;
            case "gl":
            case "gl2":
            case "opengl2":
                renderer = ComputeShaderRenderer.OpenGL;
                return true;
            case "glcore":
                renderer = ComputeShaderRenderer.OpenGLCore;
                return true;
            case "gles2":
            case "opengles2":
                renderer = ComputeShaderRenderer.OpenGLES20;
                return true;
            case "gles3":
            case "gles":
            case "opengles3":
                renderer = ComputeShaderRenderer.OpenGLES30;
                return true;
            case "ps4":
                renderer = ComputeShaderRenderer.PlayStation4;
                return true;
            case "ps5":
                renderer = ComputeShaderRenderer.PlayStation5;
                return true;
            case "ps5nggc":
            case "playstation5nggc":
                renderer = ComputeShaderRenderer.PlayStation5Nggc;
                return true;
            case "gamecorexboxseries":
            case "xboxseries":
            case "scarlett":
                renderer = ComputeShaderRenderer.GameCoreScarlett;
                return true;
        }

        renderer = default;
        stderr.WriteLine($"Error: unknown compute renderer '{raw}'. Examples: Direct3D11, Direct3D12, Vulkan, WebGPU, Metal, OpenGLCore, OpenGLES3.");
        return false;
    }

    private static bool IsHelpToken(string arg) =>
        string.Equals(arg, "--help", StringComparison.Ordinal)
        || string.Equals(arg, "-h", StringComparison.Ordinal)
        || string.Equals(arg, "-?", StringComparison.Ordinal);

    private sealed record ComputeShaderParamDto(
        string Name,
        string Type,
        int RawType,
        uint Offset,
        uint ArraySize,
        uint RowCount,
        uint ColCount);

    private sealed record ComputeShaderConstantBufferDto(
        int VariantBufferIndex,
        string Name,
        int ByteSize,
        IReadOnlyList<ComputeShaderParamDto> Params);

    private sealed record ComputeShaderResourceDto(
        string Name,
        string GeneratedName,
        int Slot,
        int RawBindPoint,
        int SecondaryBindPoint,
        int DescriptorSet,
        uint BindingFlags,
        bool IsBitPacked,
        int CounterOffset,
        int CounterSlot,
        int TextureDimension,
        int ResourceType,
        string InferredKind,
        string? StorageFormat,
        int ConstantBufferVariantIndex,
        ComputeShaderConstantBufferDto? ConstantBufferLayout);

    private sealed record ComputeShaderSamplerDto(
        string HlslSamplerName,
        int Slot,
        int RawBindPoint,
        uint RawSamplerState,
        int FilterMode,
        int WrapU,
        int WrapV,
        int WrapW,
        int CompareMode,
        bool IsComparison);

    private sealed record ComputeShaderGwcsFormatDto(
        uint EncodedBindPoint,
        int BindingSlot,
        uint WgslOffset,
        string FormatName);

    private sealed record ComputeShaderReflectedResourceDto(
        string Name,
        string Kind,
        int BindPoint,
        int BindCount,
        int DescriptorSet,
        uint ByteStride,
        string? Format);

    private sealed record ComputeShaderBytecodeReflectionDto(
        string Format,
        uint? ReflectedThreadsX,
        uint? ReflectedThreadsY,
        uint? ReflectedThreadsZ,
        string? EntryPoint,
        string? SourcePathComment,
        string? ShaderModel,
        IReadOnlyList<int> CounterUavSlots,
        IReadOnlyList<string> ContainerChunks,
        IReadOnlyList<ComputeShaderGwcsFormatDto> WebGpuStorageFormats,
        IReadOnlyList<ComputeShaderReflectedResourceDto> Resources);

    private sealed record ComputeShaderDiagnosticDto(
        string Severity,
        string Code,
        string Message,
        long? StreamOffset);

    private sealed record ComputeShaderDisassemblyDto(
        bool Success,
        string Format,
        string Text,
        string? Diagnostic);

    private sealed record ComputeShaderVariantAliasDto(
        string KeywordKey,
        IReadOnlyList<string> Keywords,
        uint UniqueVariantIndex);

    private sealed record ComputeShaderKernelVariantDto(
        string KernelName,
        int UniqueVariantIndex,
        string CacheKey,
        IReadOnlyList<string> Keywords,
        IReadOnlyList<string> KeywordAliases,
        uint[] ThreadGroupSize,
        long Requirements,
        string RequirementsHex,
        string BytecodeFormat,
        int BytecodeSize,
        IReadOnlyList<uint> ConstantBufferVariantIndices,
        IReadOnlyList<ComputeShaderResourceDto> ConstantBuffers,
        IReadOnlyList<ComputeShaderResourceDto> Textures,
        IReadOnlyList<ComputeShaderSamplerDto> BuiltinSamplers,
        IReadOnlyList<ComputeShaderResourceDto> InBuffers,
        IReadOnlyList<ComputeShaderResourceDto> OutBuffers,
        IReadOnlyList<ComputeShaderResourceDto> CounterResources,
        IReadOnlyList<ComputeShaderResourceDto> IndirectArgumentBuffers,
        ComputeShaderBytecodeReflectionDto BytecodeReflection,
        IReadOnlyList<ComputeShaderDiagnosticDto> Diagnostics,
        ComputeShaderDisassemblyDto? Disassembly);

    private sealed record ComputeShaderKernelParentDto(
        string Name,
        IReadOnlyList<string> GlobalKeywords,
        IReadOnlyList<string> LocalKeywords,
        IReadOnlyList<string> DynamicKeywords,
        IReadOnlyList<string> ValidKeywords,
        IReadOnlyList<string> InvalidKeywords,
        IReadOnlyList<ComputeShaderVariantAliasDto> VariantAliases,
        IReadOnlyList<ComputeShaderKernelVariantDto> UniqueVariants);

    private sealed record ComputeShaderVariantDto(
        string TargetRenderer,
        string RendererName,
        int RawTargetRenderer,
        string MappedPlatform,
        int TargetLevel,
        bool ResourcesResolved,
        IReadOnlyList<ComputeShaderConstantBufferDto> ConstantBuffers,
        IReadOnlyList<ComputeShaderKernelParentDto> KernelParents);

    private sealed record ComputeShaderInspectRecord(
        string Name,
        long PathId,
        string SourceFile,
        string OriginalPath,
        bool Success,
        bool IsIncludeOnly,
        string UnityVersion,
        string EffectiveUnityVersion,
        bool ParsedWithTypeTreeFallback,
        long BytesConsumed,
        long TotalPayloadBytes,
        long TrailingBytes,
        int VariantCount,
        int KernelCount,
        int UniqueVariantCount,
        int CounterResourceCount,
        int IndirectArgBufferCount,
        IReadOnlyList<ComputeShaderVariantDto> Variants,
        IReadOnlyList<ComputeShaderDiagnosticDto> Diagnostics);

    private sealed record ComputeShaderExportRecord(
        string Name,
        long PathId,
        string SourceFile,
        string ComputePath,
        string? MetaPath,
        string? DisassemblyPath,
        string DeterministicGuid,
        string RecoveryKind,
        string ImporterKind,
        bool IsIncludeOnly,
        bool Success,
        IReadOnlyList<string> Platforms,
        int KernelCount,
        int UniqueVariantCount,
        int CounterResourceCount,
        int IndirectArgBufferCount,
        IReadOnlyList<string> Diagnostics);
}
