using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Analysis;
using AssetStudio.Models;

namespace AssetStudio.CLI
{
    internal static class CliAnalysisCommands
    {
        private enum StructuredFormat
        {
            Summary,
            Json,
            Jsonl,
            Ndjson,
            Csv
        }

        private enum DepsMode
        {
            Full,
            Orphans,
            Shared,
            Broken,
            Groupings
        }

        private enum CompareChangeKindFilter
        {
            UnchangedContentVerified,
            UnchangedMetadataOnly,
            Unchanged,
            Modified,
            Added,
            Removed,
            Renamed,
            Moved,
            Repackaged,
            Repacked,
            Relocated,
            CompressionOnly,
            MetadataOnly
        }

        private static readonly JsonSerializerOptions SnapshotParseOptions = new()
        {
            PropertyNameCaseInsensitive = false,
            Converters = { new JsonStringEnumConverter() }
        };

        public static bool IsStructuredCommand(string command) =>
            string.Equals(command, "deps", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "impact", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "snapshot", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "compare", StringComparison.OrdinalIgnoreCase)
            || string.Equals(command, "diff", StringComparison.OrdinalIgnoreCase);

        public static bool TryPrintCommandHelp(string command, string[] subArgs, TextWriter stdout)
        {
            switch (command.ToLowerInvariant())
            {
                case "deps":
                    PrintDepsHelp(stdout);
                    return true;
                case "impact":
                    PrintImpactHelp(stdout);
                    return true;
                case "snapshot":
                    if (subArgs.Length > 0 && string.Equals(subArgs[0], "create", StringComparison.OrdinalIgnoreCase))
                    {
                        PrintSnapshotCreateHelp(stdout);
                    }
                    else if (subArgs.Length > 0 && string.Equals(subArgs[0], "verify", StringComparison.OrdinalIgnoreCase))
                    {
                        PrintSnapshotVerifyHelp(stdout);
                    }
                    else
                    {
                        PrintSnapshotHelp(stdout);
                    }
                    return true;
                case "compare":
                case "diff":
                    PrintCompareHelp(stdout);
                    return true;
                default:
                    return false;
            }
        }

        public static void WriteStructuredCommandsUsage(TextWriter writer)
        {
            writer.WriteLine();
            writer.WriteLine("Structured analysis & automation commands (headless, machine-readable):");
            writer.WriteLine("  AssetStudio.CLI deps --input <path> [--mode full|orphans|shared|broken|groupings] [--target <FileScopeKey#PathId>] [--to <FileScopeKey#PathId>] [--include-heuristics] [--format summary|json|jsonl|ndjson] [--output <file>] [--allow-overwrite|--force] [--manifest-out <file>] [--continue-on-error]");
            writer.WriteLine("  AssetStudio.CLI impact --input <path> (--target <FileScopeKey#PathId> | --name <name> | --type <ClassID>) [--operation modify|replace|remove|change-identity] [--include-heuristics] [--format summary|json|jsonl|ndjson] [--output <file>] [--allow-overwrite|--force] [--manifest-out <file>] [--continue-on-error]");
            writer.WriteLine("  AssetStudio.CLI snapshot create --input <path> --output <snapshot.json> [--content-hashes] [--incremental <prev.json>] [--format summary|json|ndjson] [--allow-overwrite|--force] [--manifest-out <file>] [--continue-on-error]");
            writer.WriteLine("  AssetStudio.CLI snapshot verify --input <snapshot.json> [--format summary|json|ndjson] [--output <file>] [--allow-overwrite|--force] [--manifest-out <file>]");
            writer.WriteLine("  AssetStudio.CLI compare|diff --baseline <path> --target <path> [--content-hashes] [--only-changes] [--change-kind <kinds>] [--format summary|json|jsonl|ndjson|csv] [--output <file>] [--allow-overwrite|--force] [--manifest-out <file>]");
            writer.WriteLine("  Use '<command> --help' for detailed options and examples.");
            WriteExitCodesTable(writer);
        }

        public static int RunDeps(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            bool useDecompressionCache,
            CancellationToken cancellationToken)
        {
            var startedUtc = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();

            var inputs = new List<string>();
            var format = StructuredFormat.Summary;
            var mode = DepsMode.Full;
            string? outputPath = null;
            string? manifestPath = null;
            string? rawTarget = null;
            string? rawTo = null;
            string? groupingFilter = null;
            int minConsumers = 2;
            bool includeHeuristics = false;
            bool allowOverwrite = false;
            bool continueOnError = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--input", StringComparison.Ordinal) || string.Equals(arg, "-i", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val) || string.IsNullOrWhiteSpace(val))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                    inputs.Add(val);
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseFormat(val!, allowJsonl: true, allowCsv: false, stderr, out format))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    format = StructuredFormat.Json;
                }
                else if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputPath) || string.IsNullOrWhiteSpace(outputPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--target", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out rawTarget) || string.IsNullOrWhiteSpace(rawTarget))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--to", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out rawTo) || string.IsNullOrWhiteSpace(rawTo))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--mode", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseDepsMode(val!, stderr, out mode))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--grouping", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out groupingFilter) || string.IsNullOrWhiteSpace(groupingFilter))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--min-consumers", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out minConsumers)
                        || minConsumers < 1)
                    {
                        return InvalidArg(stderr, "Invalid --min-consumers value (must be an integer >= 1).");
                    }
                }
                else if (string.Equals(arg, "--include-heuristics", StringComparison.Ordinal))
                {
                    includeHeuristics = true;
                }
                else if (string.Equals(arg, "--allow-overwrite", StringComparison.Ordinal) || string.Equals(arg, "--force", StringComparison.Ordinal))
                {
                    allowOverwrite = true;
                }
                else if (string.Equals(arg, "--manifest-out", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out manifestPath) || string.IsNullOrWhiteSpace(manifestPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--continue-on-error", StringComparison.Ordinal))
                {
                    continueOnError = true;
                }
                else if (arg.StartsWith('-'))
                {
                    return InvalidArg(stderr, $"Unknown option '{arg}' for 'deps'.");
                }
                else
                {
                    inputs.Add(arg);
                }
            }

            if (inputs.Count == 0)
            {
                return InvalidArg(stderr, "Missing required --input <path> option for 'deps'.");
            }

            ScopedAssetKey? targetKey = null;
            if (!string.IsNullOrWhiteSpace(rawTarget))
            {
                if (!ScopedAssetKey.TryParse(rawTarget, out var parsedTarget))
                {
                    return InvalidArg(stderr, $"Invalid --target value '{rawTarget}'. Expected '<FileScopeKey>#<PathId>'.");
                }
                targetKey = parsedTarget;
            }

            ScopedAssetKey? toKey = null;
            if (!string.IsNullOrWhiteSpace(rawTo))
            {
                if (!targetKey.HasValue)
                {
                    return InvalidArg(stderr, "--to requires --target to be specified.");
                }
                if (!ScopedAssetKey.TryParse(rawTo, out var parsedTo))
                {
                    return InvalidArg(stderr, $"Invalid --to value '{rawTo}'. Expected '<FileScopeKey>#<PathId>'.");
                }
                toKey = parsedTo;
            }

            List<AssetGroupingKind>? groupingKinds = null;
            if (!string.IsNullOrWhiteSpace(groupingFilter))
            {
                if (!TryParseGroupingKinds(groupingFilter, stderr, out groupingKinds))
                {
                    return (int)CliExitCode.InvalidArguments;
                }
            }

            if (!CliWritePolicy.TryValidateOutputTargets(
                new (string, string?)[] { ("--output", outputPath), ("--manifest-out", manifestPath) },
                allowOverwrite,
                stderr,
                out var writeCheckExit))
            {
                return (int)writeCheckExit;
            }

            var optionsMap = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["mode"] = mode.ToString().ToLowerInvariant(),
                ["format"] = format.ToString().ToLowerInvariant(),
                ["includeHeuristics"] = includeHeuristics.ToString(CultureInfo.InvariantCulture),
                ["continueOnError"] = continueOnError.ToString(CultureInfo.InvariantCulture),
                ["allowOverwrite"] = allowOverwrite.ToString(CultureInfo.InvariantCulture)
            };
            if (targetKey.HasValue) optionsMap["target"] = targetKey.Value.FormattedKey;
            if (toKey.HasValue) optionsMap["to"] = toKey.Value.FormattedKey;
            if (!string.IsNullOrWhiteSpace(groupingFilter)) optionsMap["grouping"] = groupingFilter;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!CliBatchInputLoader.TryLoadForAnalysis(
                    inputs,
                    useDecompressionCache,
                    continueOnError,
                    stderr,
                    cancellationToken,
                    out var batch,
                    out var loadExit,
                    out var failedInputs,
                    out var failedDiagnostics,
                    followFileDependencies: inputs.Count == 1,
                    lazyLoading: false))
                {
                    sw.Stop();
                    WriteFailureManifest(manifestPath, "deps", startedUtc, sw.ElapsedMilliseconds, loadExit, optionsMap, failedInputs, failedDiagnostics, stderr);
                    return (int)loadExit;
                }

                using (batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var graph = AssetDependencyGraph.Build(
                        batch.AssetsManager.assetsFileList,
                        new DependencyGraphBuildOptions
                        {
                            BaseDirectory = batch.BaseDirectory,
                            IncludeTypeTreeReferences = true,
                            IncludeHeuristicMatches = includeHeuristics
                        });
                    cancellationToken.ThrowIfCancellationRequested();

                    AssetGraphNode? targetNode = null;
                    if (targetKey.HasValue && (!graph.TryGetNode(targetKey.Value, out targetNode) || targetNode == null))
                    {
                        string msg = $"Target asset '{targetKey.Value.FormattedKey}' was not found in the dependency graph.";
                        stderr.WriteLine($"Error: {msg}");
                        batch.Diagnostics.Add(new CliDiagnosticEntry
                        {
                            Severity = "Error",
                            Code = "TargetNotFound",
                            Input = targetKey.Value.FormattedKey,
                            Message = msg
                        });
                        sw.Stop();
                        WriteFailureManifest(manifestPath, "deps", startedUtc, sw.ElapsedMilliseconds, CliExitCode.InputNotFound, optionsMap, batch.ManifestInputs, batch.Diagnostics, stderr);
                        return (int)CliExitCode.InputNotFound;
                    }

                    if (toKey.HasValue && !graph.TryGetNode(toKey.Value, out _))
                    {
                        string msg = $"Destination asset '{toKey.Value.FormattedKey}' was not found in the dependency graph.";
                        stderr.WriteLine($"Error: {msg}");
                        batch.Diagnostics.Add(new CliDiagnosticEntry
                        {
                            Severity = "Error",
                            Code = "TargetNotFound",
                            Input = toKey.Value.FormattedKey,
                            Message = msg
                        });
                        sw.Stop();
                        WriteFailureManifest(manifestPath, "deps", startedUtc, sw.ElapsedMilliseconds, CliExitCode.InputNotFound, optionsMap, batch.ManifestInputs, batch.Diagnostics, stderr);
                        return (int)CliExitCode.InputNotFound;
                    }

                    int provenEdgeCount = 0;
                    int brokenEdgeCount = 0;
                    int heuristicEdgeCount = 0;
                    for (int i = 0; i < graph.Edges.Count; i++)
                    {
                        var e = graph.Edges[i];
                        if (e.IsProven) provenEdgeCount++;
                        if (e.ResolutionStatus != DependencyResolutionStatus.Resolved) brokenEdgeCount++;
                        if (e.EvidenceKind == DependencyEvidenceKind.HeuristicMatch) heuristicEdgeCount++;
                    }

                    var statusLabel = batch.HasPartialFailure ? "Partial" : "Completed";
                    var summaryObj = new
                    {
                        fileCount = graph.FileCount,
                        nodeCount = graph.NodeCount,
                        edgeCount = graph.EdgeCount,
                        provenEdgeCount,
                        brokenEdgeCount,
                        heuristicEdgeCount,
                        failedInputCount = batch.FailedInputCount
                    };

                    var directDeps = targetKey.HasValue ? graph.GetDirectDependencies(targetKey.Value, includeHeuristics) : Array.Empty<AssetDependencyEdge>();
                    var transitiveDeps = targetKey.HasValue ? graph.GetTransitiveDependencies(targetKey.Value, includeHeuristics) : Array.Empty<AssetGraphNode>();
                    var directConsumers = targetKey.HasValue ? graph.GetDirectConsumers(targetKey.Value, includeHeuristics) : Array.Empty<AssetDependencyEdge>();
                    var transitiveConsumers = targetKey.HasValue ? graph.GetTransitiveConsumers(targetKey.Value, includeHeuristics) : Array.Empty<AssetGraphNode>();
                    var referencePaths = targetKey.HasValue
                        ? CollectReferencePaths(graph, targetKey.Value, toKey, transitiveDeps, transitiveConsumers, includeHeuristics)
                        : Array.Empty<DependencyReferencePath>();
                    var assetReferences = targetNode != null
                        ? BuildTargetReferences(batch.AssetsManager, graph, targetNode, cancellationToken)
                        : AssetReferencesSnapshot.Empty;

                    var allNodes = (!targetKey.HasValue && mode == DepsMode.Full && format == StructuredFormat.Json)
                        ? graph.Nodes.OrderBy(static n => n.Key).ToList()
                        : new List<AssetGraphNode>(0);
                    var allEdges = (!targetKey.HasValue && mode == DepsMode.Full && format == StructuredFormat.Json)
                        ? graph.Edges.Where(e => includeHeuristics || e.EvidenceKind != DependencyEvidenceKind.HeuristicMatch).ToList()
                        : new List<AssetDependencyEdge>(0);
                    var orphans = (!targetKey.HasValue && mode == DepsMode.Orphans)
                        ? graph.GetOrphanNodes(includeHeuristics)
                        : Array.Empty<AssetGraphNode>();
                    var shared = (!targetKey.HasValue && mode == DepsMode.Shared)
                        ? graph.GetSharedResources(minConsumers, includeHeuristics)
                        : Array.Empty<SharedResourceInfo>();
                    var broken = (!targetKey.HasValue && mode == DepsMode.Broken)
                        ? graph.GetBrokenEdges()
                        : Array.Empty<AssetDependencyEdge>();
                    var groupings = (!targetKey.HasValue && mode == DepsMode.Groupings)
                        ? CollectGroupings(graph, groupingKinds)
                        : new List<AssetNodeGroup>(0);

                    var exitCode = batch.HasPartialFailure ? CliExitCode.PartialFailure : CliExitCode.Success;
                    var outputs = new List<CliManifestOutputFile>();
                    if (format == StructuredFormat.Jsonl)
                    {
                        EmitStreamingOutput(
                            writer => StreamDepsJsonl(
                                writer,
                                statusLabel,
                                mode,
                                includeHeuristics,
                                summaryObj,
                                graph,
                                targetNode,
                                assetReferences,
                                directDeps,
                                transitiveDeps,
                                directConsumers,
                                transitiveConsumers,
                                referencePaths,
                                orphans,
                                shared,
                                broken,
                                groupings,
                                batch.Diagnostics,
                                cancellationToken),
                            outputPath,
                            "jsonl",
                            "deps",
                            stdout,
                            stderr,
                            outputs);
                    }
                    else if (format == StructuredFormat.Ndjson)
                    {
                        EmitStreamingOutput(
                            writer => StreamDepsNdjson(
                                writer,
                                statusLabel,
                                exitCode,
                                mode,
                                includeHeuristics,
                                summaryObj,
                                graph,
                                targetNode,
                                assetReferences,
                                directDeps,
                                transitiveDeps,
                                directConsumers,
                                transitiveConsumers,
                                referencePaths,
                                orphans,
                                shared,
                                broken,
                                groupings,
                                batch.Diagnostics,
                                cancellationToken),
                            outputPath,
                            "ndjson",
                            "deps",
                            stdout,
                            stderr,
                            outputs);
                    }
                    else
                    {
                        string rendered = format switch
                        {
                            StructuredFormat.Json => RenderDepsJson(
                                statusLabel,
                                mode,
                                includeHeuristics,
                                summaryObj,
                                graph,
                                targetNode,
                                assetReferences,
                                directDeps,
                                transitiveDeps,
                                directConsumers,
                                transitiveConsumers,
                                referencePaths,
                                allNodes,
                                allEdges,
                                orphans,
                                shared,
                                broken,
                                groupings,
                                batch.Diagnostics),
                            _ => RenderDepsSummary(
                                statusLabel,
                                mode,
                                graph,
                                provenEdgeCount,
                                brokenEdgeCount,
                                heuristicEdgeCount,
                                targetNode,
                                assetReferences,
                                directDeps,
                                transitiveDeps,
                                directConsumers,
                                transitiveConsumers,
                                referencePaths,
                                orphans,
                                shared,
                                broken,
                                groupings,
                                batch.FailedInputCount)
                        };

                        EmitRenderedOutput(rendered, outputPath, format.ToString().ToLowerInvariant(), "deps", stdout, stderr, outputs);
                    }

                    sw.Stop();

                    if (!string.IsNullOrWhiteSpace(manifestPath))
                    {
                        var manifest = new CliRunManifest
                        {
                            Command = "deps",
                            StartedUtc = startedUtc,
                            CompletedUtc = DateTimeOffset.UtcNow,
                            ElapsedMs = sw.ElapsedMilliseconds,
                            ExitCode = (int)exitCode,
                            ExitCodeName = exitCode.ToString(),
                            Options = optionsMap,
                            Inputs = batch.ManifestInputs,
                            Outputs = outputs,
                            Counts = new SortedDictionary<string, long>(StringComparer.Ordinal)
                            {
                                ["files"] = graph.FileCount,
                                ["nodes"] = graph.NodeCount,
                                ["edges"] = graph.EdgeCount,
                                ["provenEdges"] = provenEdgeCount,
                                ["brokenEdges"] = brokenEdgeCount,
                                ["heuristicEdges"] = heuristicEdgeCount,
                                ["failedInputs"] = batch.FailedInputCount
                            },
                            Diagnostics = batch.Diagnostics
                        };
                        CliWritePolicy.TryWriteRunManifest(manifestPath, manifest, stderr);
                    }

                    return (int)exitCode;
                }
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Dependency analysis cancelled.");
                return (int)CliExitCode.Cancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Read, "Error running 'deps'"));
                sw.Stop();
                WriteFailureManifest(
                    manifestPath,
                    "deps",
                    startedUtc,
                    sw.ElapsedMilliseconds,
                    CliExitCode.RuntimeError,
                    optionsMap,
                    CliWritePolicy.CollectInputHashes(inputs, CancellationToken.None),
                    new List<CliDiagnosticEntry>
                    {
                        new() { Severity = "Error", Code = "RuntimeError", Message = ex.Message }
                    },
                    stderr);
                return (int)CliExitCode.RuntimeError;
            }
        }

        public static int RunImpact(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            bool useDecompressionCache,
            CancellationToken cancellationToken)
        {
            var startedUtc = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();

            var inputs = new List<string>();
            var rawTargets = new List<string>();
            string? nameFilter = null;
            ClassIDType? typeFilter = null;
            var operation = ImpactOperationKind.Modify;
            var format = StructuredFormat.Summary;
            string? outputPath = null;
            string? manifestPath = null;
            bool includeHeuristics = false;
            bool allowOverwrite = false;
            bool continueOnError = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--input", StringComparison.Ordinal) || string.Equals(arg, "-i", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val) || string.IsNullOrWhiteSpace(val))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                    inputs.Add(val);
                }
                else if (string.Equals(arg, "--target", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val) || string.IsNullOrWhiteSpace(val))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                    rawTargets.Add(val);
                }
                else if (string.Equals(arg, "--name", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out nameFilter) || string.IsNullOrWhiteSpace(nameFilter))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--type", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !CliRunner.TryParseClassId(val!, stderr, out var parsedType))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                    typeFilter = parsedType;
                }
                else if (string.Equals(arg, "--operation", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseImpactOperation(val!, stderr, out operation))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--include-heuristics", StringComparison.Ordinal))
                {
                    includeHeuristics = true;
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseFormat(val!, allowJsonl: true, allowCsv: false, stderr, out format))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    format = StructuredFormat.Json;
                }
                else if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputPath) || string.IsNullOrWhiteSpace(outputPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--allow-overwrite", StringComparison.Ordinal) || string.Equals(arg, "--force", StringComparison.Ordinal))
                {
                    allowOverwrite = true;
                }
                else if (string.Equals(arg, "--manifest-out", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out manifestPath) || string.IsNullOrWhiteSpace(manifestPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--continue-on-error", StringComparison.Ordinal))
                {
                    continueOnError = true;
                }
                else if (arg.StartsWith('-'))
                {
                    return InvalidArg(stderr, $"Unknown option '{arg}' for 'impact'.");
                }
                else
                {
                    inputs.Add(arg);
                }
            }

            if (inputs.Count == 0)
            {
                return InvalidArg(stderr, "Missing required --input <path> option for 'impact'.");
            }

            if (rawTargets.Count == 0 && string.IsNullOrWhiteSpace(nameFilter) && !typeFilter.HasValue)
            {
                return InvalidArg(stderr, "Specify at least one target via --target <FileScopeKey#PathId>, --name <name>, or --type <ClassID>.");
            }

            var parsedTargets = new List<ScopedAssetKey>(rawTargets.Count);
            foreach (var raw in rawTargets)
            {
                if (!ScopedAssetKey.TryParse(raw, out var key))
                {
                    return InvalidArg(stderr, $"Invalid --target value '{raw}'. Expected '<FileScopeKey>#<PathId>'.");
                }
                parsedTargets.Add(key);
            }

            if (!CliWritePolicy.TryValidateOutputTargets(
                new (string, string?)[] { ("--output", outputPath), ("--manifest-out", manifestPath) },
                allowOverwrite,
                stderr,
                out var writeCheckExit))
            {
                return (int)writeCheckExit;
            }

            var optionsMap = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["operation"] = operation.ToString(),
                ["format"] = format.ToString().ToLowerInvariant(),
                ["includeHeuristics"] = includeHeuristics.ToString(CultureInfo.InvariantCulture),
                ["continueOnError"] = continueOnError.ToString(CultureInfo.InvariantCulture),
                ["allowOverwrite"] = allowOverwrite.ToString(CultureInfo.InvariantCulture)
            };
            if (parsedTargets.Count > 0) optionsMap["targets"] = string.Join(",", parsedTargets.Select(static k => k.FormattedKey));
            if (!string.IsNullOrWhiteSpace(nameFilter)) optionsMap["name"] = nameFilter;
            if (typeFilter.HasValue) optionsMap["type"] = typeFilter.Value.ToString();

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                if (!CliBatchInputLoader.TryLoadForAnalysis(
                    inputs,
                    useDecompressionCache,
                    continueOnError,
                    stderr,
                    cancellationToken,
                    out var batch,
                    out var loadExit,
                    out var failedInputs,
                    out var failedDiagnostics,
                    lazyLoading: false))
                {
                    sw.Stop();
                    WriteFailureManifest(manifestPath, "impact", startedUtc, sw.ElapsedMilliseconds, loadExit, optionsMap, failedInputs, failedDiagnostics, stderr);
                    return (int)loadExit;
                }

                using (batch)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var graph = AssetDependencyGraph.Build(
                        batch.AssetsManager.assetsFileList,
                        new DependencyGraphBuildOptions
                        {
                            BaseDirectory = batch.BaseDirectory,
                            IncludeTypeTreeReferences = true,
                            IncludeHeuristicMatches = includeHeuristics
                        });
                    cancellationToken.ThrowIfCancellationRequested();

                    var targetKeys = new List<ScopedAssetKey>(parsedTargets);
                    if (!string.IsNullOrWhiteSpace(nameFilter) || typeFilter.HasValue)
                    {
                        var matched = graph.Nodes
                            .Where(n => (!typeFilter.HasValue || n.Type == typeFilter.Value)
                                && (string.IsNullOrWhiteSpace(nameFilter)
                                    || string.Equals(n.Name, nameFilter, StringComparison.OrdinalIgnoreCase)))
                            .OrderBy(static n => n.Key)
                            .Select(static n => n.Key)
                            .ToList();

                        targetKeys.AddRange(matched);
                    }

                    if (targetKeys.Count == 0)
                    {
                        string msg = "No assets matched the requested --name / --type target filter.";
                        stderr.WriteLine($"Error: {msg}");
                        batch.Diagnostics.Add(new CliDiagnosticEntry
                        {
                            Severity = "Error",
                            Code = "TargetNotFound",
                            Message = msg
                        });
                        sw.Stop();
                        WriteFailureManifest(manifestPath, "impact", startedUtc, sw.ElapsedMilliseconds, CliExitCode.InputNotFound, optionsMap, batch.ManifestInputs, batch.Diagnostics, stderr);
                        return (int)CliExitCode.InputNotFound;
                    }

                    var report = AssetImpactAnalyzer.Analyze(graph, targetKeys, operation);
                    var statusLabel = batch.HasPartialFailure ? "Partial" : "Completed";
                    var exitCode = batch.HasPartialFailure ? CliExitCode.PartialFailure : CliExitCode.Success;

                    var outputs = new List<CliManifestOutputFile>();
                    if (format == StructuredFormat.Jsonl)
                    {
                        EmitStreamingOutput(
                            writer => StreamImpactJsonl(writer, statusLabel, includeHeuristics, report, batch.Diagnostics, cancellationToken),
                            outputPath,
                            "jsonl",
                            "impact",
                            stdout,
                            stderr,
                            outputs);
                    }
                    else if (format == StructuredFormat.Ndjson)
                    {
                        EmitStreamingOutput(
                            writer => StreamImpactNdjson(writer, statusLabel, exitCode, includeHeuristics, report, batch.Diagnostics, cancellationToken),
                            outputPath,
                            "ndjson",
                            "impact",
                            stdout,
                            stderr,
                            outputs);
                    }
                    else
                    {
                        string rendered = format switch
                        {
                            StructuredFormat.Json => RenderImpactJson(statusLabel, includeHeuristics, report, batch.Diagnostics),
                            _ => report.ToSummaryString()
                        };

                        EmitRenderedOutput(rendered, outputPath, format.ToString().ToLowerInvariant(), "impact", stdout, stderr, outputs);
                    }

                    sw.Stop();

                    if (!string.IsNullOrWhiteSpace(manifestPath))
                    {
                        var manifest = new CliRunManifest
                        {
                            Command = "impact",
                            StartedUtc = startedUtc,
                            CompletedUtc = DateTimeOffset.UtcNow,
                            ElapsedMs = sw.ElapsedMilliseconds,
                            ExitCode = (int)exitCode,
                            ExitCodeName = exitCode.ToString(),
                            Options = optionsMap,
                            Inputs = batch.ManifestInputs,
                            Outputs = outputs,
                            Counts = new SortedDictionary<string, long>(StringComparer.Ordinal)
                            {
                                ["targets"] = report.Targets.Count,
                                ["provenDirectConsumers"] = report.ProvenDirectConsumers.Count,
                                ["provenTransitiveConsumers"] = report.ProvenTransitiveConsumers.Count,
                                ["heuristicAssociations"] = report.HeuristicAssociations.Count,
                                ["affectedExternalFiles"] = report.AffectedExternalFiles.Count,
                                ["directReferenceFilesRequiringRewrite"] = report.DirectReferenceFilesRequiringRewrite.Count,
                                ["selectiveExportClosure"] = report.SelectiveExportClosure.Count,
                                ["warnings"] = report.AmbiguousOrBrokenWarnings.Count,
                                ["failedInputs"] = batch.FailedInputCount
                            },
                            Diagnostics = batch.Diagnostics
                        };
                        CliWritePolicy.TryWriteRunManifest(manifestPath, manifest, stderr);
                    }

                    return (int)exitCode;
                }
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Impact analysis cancelled.");
                return (int)CliExitCode.Cancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Read, "Error running 'impact'"));
                sw.Stop();
                WriteFailureManifest(
                    manifestPath,
                    "impact",
                    startedUtc,
                    sw.ElapsedMilliseconds,
                    CliExitCode.RuntimeError,
                    optionsMap,
                    CliWritePolicy.CollectInputHashes(inputs, CancellationToken.None),
                    new List<CliDiagnosticEntry>
                    {
                        new() { Severity = "Error", Code = "RuntimeError", Message = ex.Message }
                    },
                    stderr);
                return (int)CliExitCode.RuntimeError;
            }
        }

        public static int RunSnapshot(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            bool useDecompressionCache,
            CancellationToken cancellationToken)
        {
            if (args.Length == 0)
            {
                return InvalidArg(stderr, "Missing required subcommand for 'snapshot'. Expected 'create' or 'verify'.");
            }

            string subCommand = args[0];
            string[] subArgs = args.Skip(1).ToArray();
            return subCommand.ToLowerInvariant() switch
            {
                "create" => RunSnapshotCreate(subArgs, stdout, stderr, useDecompressionCache, cancellationToken),
                "verify" => RunSnapshotVerify(subArgs, stdout, stderr, cancellationToken),
                _ => InvalidArg(stderr, $"Unknown 'snapshot' subcommand '{subCommand}'. Expected 'create' or 'verify'.")
            };
        }

        private static int RunSnapshotCreate(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            bool useDecompressionCache,
            CancellationToken cancellationToken)
        {
            var startedUtc = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();

            var inputs = new List<string>();
            string? outputPath = null;
            string? incrementalPath = null;
            string? manifestPath = null;
            string? readProfile = null;
            bool includeContentHashes = false;
            bool allowOverwrite = false;
            bool continueOnError = false;
            var format = StructuredFormat.Summary;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--input", StringComparison.Ordinal) || string.Equals(arg, "-i", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val) || string.IsNullOrWhiteSpace(val))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                    inputs.Add(val);
                }
                else if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputPath) || string.IsNullOrWhiteSpace(outputPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--content-hashes", StringComparison.Ordinal))
                {
                    includeContentHashes = true;
                }
                else if (string.Equals(arg, "--incremental", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out incrementalPath) || string.IsNullOrWhiteSpace(incrementalPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--read-profile", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out readProfile) || string.IsNullOrWhiteSpace(readProfile))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseFormat(val!, allowJsonl: false, allowCsv: false, stderr, out format, allowNdjson: true))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    format = StructuredFormat.Json;
                }
                else if (string.Equals(arg, "--allow-overwrite", StringComparison.Ordinal) || string.Equals(arg, "--force", StringComparison.Ordinal))
                {
                    allowOverwrite = true;
                }
                else if (string.Equals(arg, "--manifest-out", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out manifestPath) || string.IsNullOrWhiteSpace(manifestPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--continue-on-error", StringComparison.Ordinal))
                {
                    continueOnError = true;
                }
                else if (arg.StartsWith('-'))
                {
                    return InvalidArg(stderr, $"Unknown option '{arg}' for 'snapshot create'.");
                }
                else
                {
                    inputs.Add(arg);
                }
            }

            if (inputs.Count == 0)
            {
                return InvalidArg(stderr, "Missing required --input <path> option for 'snapshot create'.");
            }

            if (string.IsNullOrWhiteSpace(outputPath))
            {
                return InvalidArg(stderr, "Missing required --output <snapshot.json> option for 'snapshot create'.");
            }

            if (!CliWritePolicy.TryValidateOutputTargets(
                new (string, string?)[] { ("--output", outputPath), ("--manifest-out", manifestPath) },
                allowOverwrite,
                stderr,
                out var writeCheckExit))
            {
                return (int)writeCheckExit;
            }

            var optionsMap = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["contentHashes"] = includeContentHashes.ToString(CultureInfo.InvariantCulture),
                ["format"] = format.ToString().ToLowerInvariant(),
                ["allowOverwrite"] = allowOverwrite.ToString(CultureInfo.InvariantCulture),
                ["continueOnError"] = continueOnError.ToString(CultureInfo.InvariantCulture)
            };
            if (!string.IsNullOrWhiteSpace(incrementalPath)) optionsMap["incremental"] = incrementalPath;
            if (!string.IsNullOrWhiteSpace(readProfile)) optionsMap["readProfile"] = readProfile;

            try
            {
                cancellationToken.ThrowIfCancellationRequested();

                PortableBuildSnapshot? previousSnapshot = null;
                if (!string.IsNullOrWhiteSpace(incrementalPath))
                {
                    if (!File.Exists(incrementalPath))
                    {
                        string msg = $"Incremental baseline snapshot does not exist: '{incrementalPath}'.";
                        stderr.WriteLine($"Error: {msg}");
                        sw.Stop();
                        WriteFailureManifest(
                            manifestPath,
                            "snapshot create",
                            startedUtc,
                            sw.ElapsedMilliseconds,
                            CliExitCode.InputNotFound,
                            optionsMap,
                            CliWritePolicy.CollectInputHashes(inputs.Concat(new[] { incrementalPath }).ToList(), CancellationToken.None),
                            new List<CliDiagnosticEntry> { new() { Severity = "Error", Code = "InputNotFound", Input = incrementalPath, Message = msg } },
                            stderr);
                        return (int)CliExitCode.InputNotFound;
                    }

                    previousSnapshot = PortableBuildSnapshotBuilder.FromJson(File.ReadAllText(incrementalPath));
                }

                var snapshotOptions = new PortableSnapshotOptions
                {
                    IncludeContentHashes = includeContentHashes,
                    ReadProfile = readProfile
                };

                PortableBuildSnapshot snapshot;
                SnapshotIncrementalStats? incrementalStats = null;
                List<CliManifestInputFile> manifestInputs;
                var diagnostics = new List<CliDiagnosticEntry>();
                bool hasPartialFailure = false;

                if (inputs.Count == 1)
                {
                    string singleInput = inputs[0];
                    bool isDir = Directory.Exists(singleInput);
                    bool isFile = !isDir && File.Exists(singleInput);

                    if (!isDir && !isFile)
                    {
                        string msg = $"Input path does not exist: '{singleInput}'.";
                        stderr.WriteLine($"Error: {msg}");
                        sw.Stop();
                        WriteFailureManifest(
                            manifestPath,
                            "snapshot create",
                            startedUtc,
                            sw.ElapsedMilliseconds,
                            CliExitCode.InputNotFound,
                            optionsMap,
                            CliWritePolicy.CollectInputHashes(inputs, CancellationToken.None),
                            new List<CliDiagnosticEntry> { new() { Severity = "Error", Code = "InputNotFound", Input = singleInput, Message = msg } },
                            stderr);
                        return (int)CliExitCode.InputNotFound;
                    }

                    manifestInputs = CliWritePolicy.CollectInputHashes(inputs, cancellationToken);
                    if (!string.IsNullOrWhiteSpace(incrementalPath))
                    {
                        manifestInputs.AddRange(CliWritePolicy.CollectInputHashes(new[] { incrementalPath }, cancellationToken));
                    }

                    if (isDir)
                    {
                        if (previousSnapshot != null)
                        {
                            (snapshot, incrementalStats) = PortableBuildSnapshotBuilder.UpdateIncremental(
                                previousSnapshot,
                                singleInput,
                                snapshotOptions,
                                cancellationToken);
                        }
                        else
                        {
                            snapshot = PortableBuildSnapshotBuilder.CreateFromDirectory(
                                singleInput,
                                snapshotOptions,
                                cancellationToken);
                        }
                    }
                    else
                    {
                        (snapshot, incrementalStats) = BuildSingleFileSnapshot(
                            singleInput,
                            snapshotOptions,
                            previousSnapshot,
                            useDecompressionCache,
                            stderr,
                            cancellationToken);
                    }
                }
                else
                {
                    if (previousSnapshot != null)
                    {
                        return InvalidArg(stderr, "--incremental is supported only with a single --input path.");
                    }

                    if (!CliBatchInputLoader.TryLoadForAnalysis(
                        inputs,
                        useDecompressionCache,
                        continueOnError,
                        stderr,
                        cancellationToken,
                        out var batch,
                        out var loadExit,
                        out var failedInputs,
                        out var failedDiagnostics))
                    {
                        sw.Stop();
                        WriteFailureManifest(manifestPath, "snapshot create", startedUtc, sw.ElapsedMilliseconds, loadExit, optionsMap, failedInputs, failedDiagnostics, stderr);
                        return (int)loadExit;
                    }

                    using (batch)
                    {
                        string rootDir = batch.BaseDirectory ?? Environment.CurrentDirectory;
                        snapshot = PortableBuildSnapshotBuilder.CreateFromLoadedManager(batch.AssetsManager, rootDir, snapshotOptions);
                        manifestInputs = batch.ManifestInputs;
                        diagnostics = batch.Diagnostics;
                        hasPartialFailure = batch.HasPartialFailure;
                    }
                }

                string snapshotJson = PortableBuildSnapshotBuilder.ToJson(snapshot);
                var snapshotOutput = CliWritePolicy.WriteTextFile(outputPath, snapshotJson, role: "snapshot", format: "json");
                var outputs = new List<CliManifestOutputFile> { snapshotOutput };

                sw.Stop();
                var exitCode = hasPartialFailure ? CliExitCode.PartialFailure : CliExitCode.Success;

                if (format == StructuredFormat.Json)
                {
                    var payload = new
                    {
                        schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                        command = "snapshot create",
                        status = hasPartialFailure ? "Partial" : "Completed",
                        snapshotId = snapshot.SnapshotId,
                        snapshotSchemaVersion = snapshot.SchemaVersion,
                        engineVersion = snapshot.EngineVersion,
                        readProfile = snapshot.ReadProfile,
                        includesContentHashes = snapshot.IncludesContentHashes,
                        includesResourceFiles = snapshot.IncludesResourceFiles,
                        fileCount = snapshot.Files.Count,
                        assetCount = snapshot.Assets.Count,
                        outputPath = snapshotOutput.Path,
                        outputSha256 = snapshotOutput.Sha256,
                        incrementalStats,
                        diagnostics
                    };
                    stdout.WriteLine(CliStructuredJson.SerializeIndented(payload));
                }
                else if (format == StructuredFormat.Ndjson)
                {
                    using var ndjson = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
                    for (int i = 0; i < snapshot.Files.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ndjson.WriteRecord("file", snapshot.Files[i]);
                    }
                    for (int i = 0; i < snapshot.Assets.Count; i++)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        ndjson.WriteRecord("asset", snapshot.Assets[i]);
                    }
                    for (int i = 0; i < diagnostics.Count; i++)
                    {
                        ndjson.WriteRecord("diagnostic", diagnostics[i]);
                    }
                    ndjson.WriteSummary(
                        new
                        {
                            snapshotId = snapshot.SnapshotId,
                            snapshotSchemaVersion = snapshot.SchemaVersion,
                            engineVersion = snapshot.EngineVersion,
                            readProfile = snapshot.ReadProfile,
                            includesContentHashes = snapshot.IncludesContentHashes,
                            includesResourceFiles = snapshot.IncludesResourceFiles,
                            fileCount = snapshot.Files.Count,
                            assetCount = snapshot.Assets.Count,
                            outputPath = snapshotOutput.Path,
                            outputSha256 = snapshotOutput.Sha256,
                            incrementalStats
                        },
                        command: "snapshot create",
                        status: hasPartialFailure ? "Partial" : "Completed",
                        exitCode: (int)exitCode);
                }
                else
                {
                    stdout.WriteLine($"Snapshot created: {snapshotOutput.Path}");
                    stdout.WriteLine($"  SnapshotId:            {snapshot.SnapshotId}");
                    stdout.WriteLine($"  EngineVersion:         {(string.IsNullOrEmpty(snapshot.EngineVersion) ? "(unknown)" : snapshot.EngineVersion)}");
                    stdout.WriteLine($"  ReadProfile:           {snapshot.ReadProfile}");
                    stdout.WriteLine($"  IncludesContentHashes: {snapshot.IncludesContentHashes}");
                    stdout.WriteLine($"  IncludesResourceFiles: {snapshot.IncludesResourceFiles}");
                    stdout.WriteLine($"  Files:                 {snapshot.Files.Count}");
                    stdout.WriteLine($"  Assets:                {snapshot.Assets.Count}");
                    if (incrementalStats != null)
                    {
                        stdout.WriteLine($"  Incremental:           reusedFiles={incrementalStats.ReusedFilesCount}, recomputedFiles={incrementalStats.RecomputedFilesCount}, removedFiles={incrementalStats.RemovedFilesCount}, reusedAssets={incrementalStats.ReusedAssetsCount}, recomputedAssets={incrementalStats.RecomputedAssetsCount}");
                    }
                }

                if (!string.IsNullOrWhiteSpace(manifestPath))
                {
                    var counts = new SortedDictionary<string, long>(StringComparer.Ordinal)
                    {
                        ["files"] = snapshot.Files.Count,
                        ["assets"] = snapshot.Assets.Count
                    };
                    if (incrementalStats != null)
                    {
                        counts["reusedFiles"] = incrementalStats.ReusedFilesCount;
                        counts["recomputedFiles"] = incrementalStats.RecomputedFilesCount;
                        counts["removedFiles"] = incrementalStats.RemovedFilesCount;
                        counts["reusedAssets"] = incrementalStats.ReusedAssetsCount;
                        counts["recomputedAssets"] = incrementalStats.RecomputedAssetsCount;
                    }

                    var manifest = new CliRunManifest
                    {
                        Command = "snapshot create",
                        StartedUtc = startedUtc,
                        CompletedUtc = DateTimeOffset.UtcNow,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        ExitCode = (int)exitCode,
                        ExitCodeName = exitCode.ToString(),
                        Options = optionsMap,
                        Inputs = manifestInputs,
                        Outputs = outputs,
                        Counts = counts,
                        Diagnostics = diagnostics
                    };
                    CliWritePolicy.TryWriteRunManifest(manifestPath, manifest, stderr);
                }

                return (int)exitCode;
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Snapshot creation cancelled.");
                return (int)CliExitCode.Cancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Write, "Error creating snapshot"));
                sw.Stop();
                WriteFailureManifest(
                    manifestPath,
                    "snapshot create",
                    startedUtc,
                    sw.ElapsedMilliseconds,
                    CliExitCode.RuntimeError,
                    optionsMap,
                    CliWritePolicy.CollectInputHashes(inputs, CancellationToken.None),
                    new List<CliDiagnosticEntry> { new() { Severity = "Error", Code = "RuntimeError", Message = ex.Message } },
                    stderr);
                return (int)CliExitCode.RuntimeError;
            }
        }

        private static int RunSnapshotVerify(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            CancellationToken cancellationToken)
        {
            var startedUtc = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();

            string? inputPath = null;
            string? outputPath = null;
            string? manifestPath = null;
            var format = StructuredFormat.Summary;
            bool allowOverwrite = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--input", StringComparison.Ordinal) || string.Equals(arg, "-i", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out inputPath) || string.IsNullOrWhiteSpace(inputPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseFormat(val!, allowJsonl: false, allowCsv: false, stderr, out format, allowNdjson: true))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    format = StructuredFormat.Json;
                }
                else if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputPath) || string.IsNullOrWhiteSpace(outputPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--allow-overwrite", StringComparison.Ordinal) || string.Equals(arg, "--force", StringComparison.Ordinal))
                {
                    allowOverwrite = true;
                }
                else if (string.Equals(arg, "--manifest-out", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out manifestPath) || string.IsNullOrWhiteSpace(manifestPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (arg.StartsWith('-'))
                {
                    return InvalidArg(stderr, $"Unknown option '{arg}' for 'snapshot verify'.");
                }
                else if (inputPath == null)
                {
                    inputPath = arg;
                }
                else
                {
                    return InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'snapshot verify'.");
                }
            }

            if (string.IsNullOrWhiteSpace(inputPath))
            {
                return InvalidArg(stderr, "Missing required --input <snapshot.json> option for 'snapshot verify'.");
            }

            if (!CliWritePolicy.TryValidateOutputTargets(
                new (string, string?)[] { ("--output", outputPath), ("--manifest-out", manifestPath) },
                allowOverwrite,
                stderr,
                out var writeCheckExit))
            {
                return (int)writeCheckExit;
            }

            var optionsMap = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["format"] = format.ToString().ToLowerInvariant(),
                ["allowOverwrite"] = allowOverwrite.ToString(CultureInfo.InvariantCulture)
            };

            if (!File.Exists(inputPath))
            {
                string msg = $"Snapshot file does not exist: '{inputPath}'.";
                stderr.WriteLine($"Error: {msg}");
                sw.Stop();
                WriteFailureManifest(
                    manifestPath,
                    "snapshot verify",
                    startedUtc,
                    sw.ElapsedMilliseconds,
                    CliExitCode.InputNotFound,
                    optionsMap,
                    CliWritePolicy.CollectInputHashes(new[] { inputPath }, CancellationToken.None),
                    new List<CliDiagnosticEntry> { new() { Severity = "Error", Code = "InputNotFound", Input = inputPath, Message = msg } },
                    stderr);
                return (int)CliExitCode.InputNotFound;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var manifestInputs = CliWritePolicy.CollectInputHashes(new[] { inputPath }, cancellationToken);
                string rawJson = File.ReadAllText(inputPath);

                PortableBuildSnapshot? parsed = null;
                IReadOnlyList<string> errors;
                if (string.IsNullOrWhiteSpace(rawJson))
                {
                    errors = new[] { "Portable build snapshot JSON must not be empty." };
                }
                else
                {
                    try
                    {
                        parsed = JsonSerializer.Deserialize<PortableBuildSnapshot>(rawJson, SnapshotParseOptions);
                        if (parsed == null)
                        {
                            errors = new[] { "Portable build snapshot JSON deserialized to null." };
                        }
                        else
                        {
                            var validation = PortableBuildSnapshotBuilder.ValidateIntegrity(parsed);
                            errors = validation.Errors;
                        }
                    }
                    catch (JsonException ex)
                    {
                        errors = new[] { $"Portable build snapshot JSON is malformed: {ex.Message}" };
                    }
                }

                bool isValid = errors.Count == 0;
                var exitCode = isValid ? CliExitCode.Success : CliExitCode.RuntimeError;

                if (!isValid)
                {
                    stderr.WriteLine($"Snapshot verification failed with {errors.Count} error(s).");
                }

                var outputs = new List<CliManifestOutputFile>();
                if (format == StructuredFormat.Ndjson)
                {
                    EmitStreamingOutput(
                        writer =>
                        {
                            for (int i = 0; i < errors.Count; i++)
                            {
                                writer.WriteRecord("error", new { index = i, message = errors[i] });
                            }
                            writer.WriteSummary(
                                new
                                {
                                    inputPath = Path.GetFullPath(inputPath).Replace('\\', '/'),
                                    isValid,
                                    snapshotId = parsed?.SnapshotId ?? string.Empty,
                                    snapshotSchemaVersion = parsed?.SchemaVersion,
                                    engineVersion = parsed?.EngineVersion ?? string.Empty,
                                    readProfile = parsed?.ReadProfile ?? string.Empty,
                                    includesContentHashes = parsed?.IncludesContentHashes ?? false,
                                    includesResourceFiles = parsed?.IncludesResourceFiles ?? false,
                                    fileCount = parsed?.Files?.Count ?? 0,
                                    assetCount = parsed?.Assets?.Count ?? 0,
                                    errorCount = errors.Count
                                },
                                command: "snapshot verify",
                                status: isValid ? "Valid" : "Invalid",
                                exitCode: (int)exitCode);
                        },
                        outputPath,
                        "ndjson",
                        "snapshot verify",
                        stdout,
                        stderr,
                        outputs);
                }
                else
                {
                    string rendered;
                    if (format == StructuredFormat.Json)
                    {
                        var payload = new
                        {
                            schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                            command = "snapshot verify",
                            inputPath = Path.GetFullPath(inputPath).Replace('\\', '/'),
                            isValid,
                            snapshotId = parsed?.SnapshotId ?? string.Empty,
                            snapshotSchemaVersion = parsed?.SchemaVersion,
                            engineVersion = parsed?.EngineVersion ?? string.Empty,
                            readProfile = parsed?.ReadProfile ?? string.Empty,
                            includesContentHashes = parsed?.IncludesContentHashes ?? false,
                            includesResourceFiles = parsed?.IncludesResourceFiles ?? false,
                            fileCount = parsed?.Files?.Count ?? 0,
                            assetCount = parsed?.Assets?.Count ?? 0,
                            errorCount = errors.Count,
                            errors
                        };
                        rendered = CliStructuredJson.SerializeIndented(payload);
                    }
                    else
                    {
                        var sb = new StringBuilder();
                        sb.AppendLine($"Snapshot verification: {(isValid ? "VALID" : "INVALID")}");
                        sb.AppendLine($"  Input:                 {inputPath}");
                        if (parsed != null)
                        {
                            sb.AppendLine($"  SnapshotId:            {parsed.SnapshotId}");
                            sb.AppendLine($"  SchemaVersion:         {parsed.SchemaVersion}");
                            sb.AppendLine($"  EngineVersion:         {(string.IsNullOrEmpty(parsed.EngineVersion) ? "(unknown)" : parsed.EngineVersion)}");
                            sb.AppendLine($"  IncludesContentHashes: {parsed.IncludesContentHashes}");
                            sb.AppendLine($"  IncludesResourceFiles: {parsed.IncludesResourceFiles}");
                            sb.AppendLine($"  Files:                 {parsed.Files?.Count ?? 0}");
                            sb.AppendLine($"  Assets:                {parsed.Assets?.Count ?? 0}");
                        }
                        if (!isValid)
                        {
                            sb.AppendLine($"  Errors ({errors.Count}):");
                            for (int i = 0; i < errors.Count; i++)
                            {
                                sb.AppendLine($"    - {errors[i]}");
                            }
                        }
                        rendered = sb.ToString().TrimEnd();
                    }

                    EmitRenderedOutput(rendered, outputPath, format.ToString().ToLowerInvariant(), "snapshot verify", stdout, stderr, outputs);
                }

                sw.Stop();
                if (!string.IsNullOrWhiteSpace(manifestPath))
                {
                    var diagnostics = errors.Select(e => new CliDiagnosticEntry
                    {
                        Severity = "Error",
                        Code = "SnapshotIntegrityError",
                        Input = inputPath,
                        Message = e
                    }).ToList();

                    var manifest = new CliRunManifest
                    {
                        Command = "snapshot verify",
                        StartedUtc = startedUtc,
                        CompletedUtc = DateTimeOffset.UtcNow,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        ExitCode = (int)exitCode,
                        ExitCodeName = exitCode.ToString(),
                        Options = optionsMap,
                        Inputs = manifestInputs,
                        Outputs = outputs,
                        Counts = new SortedDictionary<string, long>(StringComparer.Ordinal)
                        {
                            ["isValid"] = isValid ? 1 : 0,
                            ["errors"] = errors.Count,
                            ["files"] = parsed?.Files?.Count ?? 0,
                            ["assets"] = parsed?.Assets?.Count ?? 0
                        },
                        Diagnostics = diagnostics
                    };
                    CliWritePolicy.TryWriteRunManifest(manifestPath, manifest, stderr);
                }

                return (int)exitCode;
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Snapshot verification cancelled.");
                return (int)CliExitCode.Cancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Read, $"Error verifying snapshot '{inputPath}'"));
                return (int)CliExitCode.RuntimeError;
            }
        }

        public static int RunCompare(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            bool useDecompressionCache,
            CancellationToken cancellationToken)
        {
            var startedUtc = DateTimeOffset.UtcNow;
            var sw = Stopwatch.StartNew();

            string? baselinePath = null;
            string? targetPath = null;
            string? outputPath = null;
            string? manifestPath = null;
            var format = StructuredFormat.Summary;
            bool includeContentHashes = false;
            bool onlyChanges = false;
            bool allowOverwrite = false;
            var changeKinds = new HashSet<CompareChangeKindFilter>();

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--baseline", StringComparison.Ordinal) || string.Equals(arg, "-b", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out baselinePath) || string.IsNullOrWhiteSpace(baselinePath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--target", StringComparison.Ordinal) || string.Equals(arg, "-t", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out targetPath) || string.IsNullOrWhiteSpace(targetPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--content-hashes", StringComparison.Ordinal))
                {
                    includeContentHashes = true;
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseFormat(val!, allowJsonl: true, allowCsv: true, stderr, out format))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    format = StructuredFormat.Json;
                }
                else if (string.Equals(arg, "--only-changes", StringComparison.Ordinal))
                {
                    onlyChanges = true;
                }
                else if (string.Equals(arg, "--change-kind", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val) || string.IsNullOrWhiteSpace(val))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }

                    foreach (var token in val.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!TryParseCompareChangeKindFilter(token, out var parsedKind))
                        {
                            return InvalidArg(
                                stderr,
                                $"Unknown --change-kind value '{token}'. Supported: modified, relocated, repacked, compression-only, metadata-only, unchanged, added, removed, renamed, moved, repackaged, UnchangedContentVerified, UnchangedMetadataOnly.");
                        }
                        changeKinds.Add(parsedKind);
                    }
                }
                else if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputPath) || string.IsNullOrWhiteSpace(outputPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--allow-overwrite", StringComparison.Ordinal) || string.Equals(arg, "--force", StringComparison.Ordinal))
                {
                    allowOverwrite = true;
                }
                else if (string.Equals(arg, "--manifest-out", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out manifestPath) || string.IsNullOrWhiteSpace(manifestPath))
                    {
                        return (int)CliExitCode.InvalidArguments;
                    }
                }
                else if (arg.StartsWith('-'))
                {
                    return InvalidArg(stderr, $"Unknown option '{arg}' for 'compare'.");
                }
                else if (baselinePath == null)
                {
                    baselinePath = arg;
                }
                else if (targetPath == null)
                {
                    targetPath = arg;
                }
                else
                {
                    return InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'compare'.");
                }
            }

            if (string.IsNullOrWhiteSpace(baselinePath))
            {
                return InvalidArg(stderr, "Missing required --baseline <path> option for 'compare'.");
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return InvalidArg(stderr, "Missing required --target <path> option for 'compare'.");
            }

            if (!CliWritePolicy.TryValidateOutputTargets(
                new (string, string?)[] { ("--output", outputPath), ("--manifest-out", manifestPath) },
                allowOverwrite,
                stderr,
                out var writeCheckExit))
            {
                return (int)writeCheckExit;
            }

            var optionsMap = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["baseline"] = baselinePath,
                ["target"] = targetPath,
                ["contentHashes"] = includeContentHashes.ToString(CultureInfo.InvariantCulture),
                ["format"] = format.ToString().ToLowerInvariant(),
                ["onlyChanges"] = onlyChanges.ToString(CultureInfo.InvariantCulture),
                ["allowOverwrite"] = allowOverwrite.ToString(CultureInfo.InvariantCulture)
            };
            if (changeKinds.Count > 0)
            {
                optionsMap["changeKind"] = string.Join(",", changeKinds.OrderBy(static k => k).Select(static k => k.ToString()));
            }

            var manifestInputs = new List<CliManifestInputFile>();
            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!string.IsNullOrWhiteSpace(manifestPath))
                {
                    manifestInputs = CliWritePolicy.CollectInputHashes(new[] { baselinePath, targetPath }, cancellationToken);
                }

                bool baselineExists = Directory.Exists(baselinePath) || File.Exists(baselinePath);
                bool targetExists = Directory.Exists(targetPath) || File.Exists(targetPath);
                if (!baselineExists || !targetExists)
                {
                    var missingMsg = !baselineExists
                        ? $"Baseline path does not exist: '{baselinePath}'."
                        : $"Target path does not exist: '{targetPath}'.";
                    stderr.WriteLine($"Error: {missingMsg}");
                    sw.Stop();
                    WriteFailureManifest(
                        manifestPath,
                        "compare",
                        startedUtc,
                        sw.ElapsedMilliseconds,
                        CliExitCode.InputNotFound,
                        optionsMap,
                        manifestInputs,
                        new List<CliDiagnosticEntry> { new() { Severity = "Error", Code = "InputNotFound", Message = missingMsg } },
                        stderr);
                    return (int)CliExitCode.InputNotFound;
                }

                var snapshotOptions = new PortableSnapshotOptions
                {
                    IncludeContentHashes = includeContentHashes
                };

                var report = SnapshotBuildComparator.CompareInputs(
                    baselinePath,
                    targetPath,
                    snapshotOptions,
                    cancellationToken,
                    path => CliRunner.CreateHeadlessAssetsManager(useDecompressionCache, path, stderr, lazyLoading: false));

                var outputs = new List<CliManifestOutputFile>();
                int emittedFileDiffCount;
                int emittedAssetDiffCount;

                if (format == StructuredFormat.Jsonl)
                {
                    emittedFileDiffCount = 0;
                    emittedAssetDiffCount = 0;
                    EmitStreamingOutput(
                        writer => StreamCompareJsonl(
                            writer,
                            report,
                            onlyChanges,
                            changeKinds,
                            out emittedFileDiffCount,
                            out emittedAssetDiffCount,
                            cancellationToken),
                        outputPath,
                        "jsonl",
                        "compare",
                        stdout,
                        stderr,
                        outputs);
                }
                else if (format == StructuredFormat.Ndjson)
                {
                    emittedFileDiffCount = 0;
                    emittedAssetDiffCount = 0;
                    EmitStreamingOutput(
                        writer => StreamCompareNdjson(
                            writer,
                            report,
                            onlyChanges,
                            changeKinds,
                            out emittedFileDiffCount,
                            out emittedAssetDiffCount,
                            cancellationToken),
                        outputPath,
                        "ndjson",
                        "compare",
                        stdout,
                        stderr,
                        outputs);
                }
                else
                {
                    var filteredFileDiffs = EnumerateFilteredFileDiffs(report, onlyChanges).ToList();
                    var filteredAssetDiffs = EnumerateFilteredAssetDiffs(report, onlyChanges, changeKinds).ToList();
                    emittedFileDiffCount = filteredFileDiffs.Count;
                    emittedAssetDiffCount = filteredAssetDiffs.Count;

                    string rendered = format switch
                    {
                        StructuredFormat.Json => RenderCompareJson(report, filteredFileDiffs, filteredAssetDiffs, onlyChanges, changeKinds),
                        StructuredFormat.Csv => RenderCompareCsv(filteredAssetDiffs),
                        _ => RenderCompareSummary(report, filteredFileDiffs, filteredAssetDiffs, onlyChanges, changeKinds)
                    };

                    EmitRenderedOutput(rendered, outputPath, format.ToString().ToLowerInvariant(), "compare", stdout, stderr, outputs);
                }

                sw.Stop();
                if (!string.IsNullOrWhiteSpace(manifestPath))
                {
                    var manifest = new CliRunManifest
                    {
                        Command = "compare",
                        StartedUtc = startedUtc,
                        CompletedUtc = DateTimeOffset.UtcNow,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        ExitCode = (int)CliExitCode.Success,
                        ExitCodeName = CliExitCode.Success.ToString(),
                        Options = optionsMap,
                        Inputs = manifestInputs,
                        Outputs = outputs,
                        Counts = new SortedDictionary<string, long>(StringComparer.Ordinal)
                        {
                            ["addedFiles"] = report.AddedFilesCount,
                            ["removedFiles"] = report.RemovedFilesCount,
                            ["modifiedFiles"] = report.ModifiedFilesCount,
                            ["unchangedFiles"] = report.UnchangedFilesCount,
                            ["repackedFiles"] = report.RepackedFilesCount,
                            ["compressionOnlyFiles"] = report.CompressionOnlyFilesCount,
                            ["metadataOnlyFiles"] = report.MetadataOnlyFilesCount,
                            ["unchangedContentVerified"] = report.UnchangedContentVerifiedCount,
                            ["unchangedMetadataOnly"] = report.UnchangedMetadataOnlyCount,
                            ["modified"] = report.ModifiedCount,
                            ["added"] = report.AddedCount,
                            ["removed"] = report.RemovedCount,
                            ["renamed"] = report.RenamedCount,
                            ["moved"] = report.MovedCount,
                            ["repackaged"] = report.RepackagedCount,
                            ["relocated"] = report.RelocatedCount,
                            ["repacked"] = report.RepackedCount,
                            ["compressionOnly"] = report.CompressionOnlyCount,
                            ["metadataOnly"] = report.MetadataOnlyCount,
                            ["emittedFileDiffs"] = emittedFileDiffCount,
                            ["emittedAssetDiffs"] = emittedAssetDiffCount
                        }
                    };
                    CliWritePolicy.TryWriteRunManifest(manifestPath, manifest, stderr);
                }

                return (int)CliExitCode.Success;
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Build comparison cancelled.");
                return (int)CliExitCode.Cancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine(CliDiagnosticFormatting.FormatError(ex, AssetOperationStage.Read, $"Error comparing '{baselinePath}' and '{targetPath}'"));
                sw.Stop();
                WriteFailureManifest(
                    manifestPath,
                    "compare",
                    startedUtc,
                    sw.ElapsedMilliseconds,
                    CliExitCode.RuntimeError,
                    optionsMap,
                    manifestInputs,
                    new List<CliDiagnosticEntry> { new() { Severity = "Error", Code = "RuntimeError", Message = ex.Message } },
                    stderr);
                return (int)CliExitCode.RuntimeError;
            }
        }

        private static (PortableBuildSnapshot Snapshot, SnapshotIncrementalStats? Stats) BuildSingleFileSnapshot(
            string filePath,
            PortableSnapshotOptions options,
            PortableBuildSnapshot? previousSnapshot,
            bool useDecompressionCache,
            TextWriter stderr,
            CancellationToken cancellationToken)
        {
            string fullPath = Path.GetFullPath(filePath);
            string relativeName = Path.GetFileName(fullPath);

            if (previousSnapshot != null
                && previousSnapshot.IncludesContentHashes == options.IncludeContentHashes
                && previousSnapshot.IncludesResourceFiles == options.IncludeResourceFiles)
            {
                var fi = new FileInfo(fullPath);
                string currentSha = CliWritePolicy.ComputeFileSha256(fullPath, cancellationToken);
                var prevFile = previousSnapshot.Files.FirstOrDefault(f =>
                    string.Equals(f.RelativePath, relativeName, StringComparison.Ordinal));
                if (prevFile != null
                    && prevFile.FileSize == fi.Length
                    && !string.IsNullOrEmpty(prevFile.FileSha256)
                    && string.Equals(prevFile.FileSha256, currentSha, StringComparison.Ordinal))
                {
                    var prevAssets = previousSnapshot.Assets
                        .Where(a => string.Equals(a.RelativeFilePath, prevFile.RelativePath, StringComparison.Ordinal))
                        .ToList();
                    // A single-file snapshot stores only the .assets SHA. These asset types
                    // can hash bytes from a sibling .resS/.resource, so metadata alone cannot
                    // prove that reusing their previous content hashes is safe.
                    bool mayUseExternalResource = prevAssets.Any(static asset =>
                        PortableBuildSnapshotBuilder.MayHaveExternalStreamedResource(asset.Type)
                        || asset.Type == ClassIDType.UnknownType
                        || asset.ExternalResources.Count > 0);
                    if (!mayUseExternalResource)
                    {
                        var reused = PortableBuildSnapshotBuilder.Create(
                            new[] { prevFile },
                            prevAssets,
                            options.IncludeContentHashes,
                            engineVersion: null,
                            readProfile: options.ReadProfile,
                            createdUtc: options.CreatedUtcOverride,
                            cancellationToken,
                            includesResourceFiles: options.IncludeResourceFiles);
                        var stats = new SnapshotIncrementalStats
                        {
                            ReusedFilesCount = 1,
                            RecomputedFilesCount = 0,
                            RemovedFilesCount = Math.Max(0, previousSnapshot.Files.Count - 1),
                            ReusedAssetsCount = prevAssets.Count,
                            RecomputedAssetsCount = 0
                        };
                        return (reused, stats);
                    }
                }
            }

            var created = PortableBuildSnapshotBuilder.CreateFromFile(
                fullPath,
                options,
                path => CliRunner.CreateHeadlessAssetsManager(useDecompressionCache, path, stderr, lazyLoading: false),
                cancellationToken);
            SnapshotIncrementalStats? recomputeStats = previousSnapshot == null
                ? null
                : new SnapshotIncrementalStats
                {
                    ReusedFilesCount = 0,
                    RecomputedFilesCount = created.Files.Count,
                    RemovedFilesCount = previousSnapshot.Files.Count(f => !string.Equals(f.RelativePath, relativeName, StringComparison.Ordinal)),
                    ReusedAssetsCount = 0,
                    RecomputedAssetsCount = created.Assets.Count
                };
            return (created, recomputeStats);
        }

        private static IReadOnlyList<DependencyReferencePath> CollectReferencePaths(
            AssetDependencyGraph graph,
            ScopedAssetKey targetKey,
            ScopedAssetKey? explicitTo,
            IReadOnlyList<AssetGraphNode> transitiveDeps,
            IReadOnlyList<AssetGraphNode> transitiveConsumers,
            bool includeHeuristics)
        {
            if (explicitTo.HasValue)
            {
                return graph.ExplainReferencePaths(targetKey, explicitTo.Value, includeHeuristics, maxPaths: 16, maxDepth: 32);
            }

            var paths = new List<DependencyReferencePath>();
            const int maxPerDirection = 16;

            int depPaths = 0;
            for (int i = 0; i < transitiveDeps.Count && depPaths < maxPerDirection; i++)
            {
                var found = graph.ExplainReferencePaths(targetKey, transitiveDeps[i].Key, includeHeuristics, maxPaths: 1, maxDepth: 16);
                if (found.Count > 0)
                {
                    paths.Add(found[0]);
                    depPaths++;
                }
            }

            int consumerPaths = 0;
            for (int i = 0; i < transitiveConsumers.Count && consumerPaths < maxPerDirection; i++)
            {
                var found = graph.ExplainReferencePaths(transitiveConsumers[i].Key, targetKey, includeHeuristics, maxPaths: 1, maxDepth: 16);
                if (found.Count > 0)
                {
                    paths.Add(found[0]);
                    consumerPaths++;
                }
            }

            return paths;
        }

        private static List<AssetNodeGroup> CollectGroupings(AssetDependencyGraph graph, List<AssetGroupingKind>? filter)
        {
            var kinds = filter ?? Enum.GetValues<AssetGroupingKind>().ToList();
            var result = new List<AssetNodeGroup>();
            foreach (var kind in kinds)
            {
                result.AddRange(graph.GroupNodes(kind));
            }
            return result;
        }

        private static AssetReferencesSnapshot BuildTargetReferences(
            AssetsManager assetsManager,
            AssetDependencyGraph graph,
            AssetGraphNode target,
            CancellationToken cancellationToken)
        {
            var files = assetsManager.assetsFileList;
            var matchingFiles = files.Where(file => new ScopedAssetKey(graph.GetFileScopeKey(file), target.Key.PathId) == target.Key)
                .Take(2)
                .ToArray();
            if (matchingFiles.Length != 1)
            {
                throw new InvalidDataException($"Cannot resolve a single serialized file for '{target.Key.FormattedKey}'.");
            }

            var sourceFile = matchingFiles[0];
            sourceFile.TryGetObject(target.Key.PathId, out var resolvedObject);
            var selectedItem = new AssetItem(new AssetHandle
            {
                PathID = target.Key.PathId,
                Type = target.Type,
                Name = target.Name,
                Container = target.ContainerPath,
                SourceFile = sourceFile,
                SerializedFileName = sourceFile.fileName,
                UniqueID = AssetHandle.BuildUniqueID(sourceFile, target.Key.PathId)
            });
            var query = new AssetReferencesQueryContext
            {
                LoadedFiles = files,
                ProjectIndex = assetsManager.ProjectIndex
            };
            return AssetReferencesService.BuildReferences(selectedItem, resolvedObject, query, cancellationToken);
        }

        private static string RenderDepsJson(
            string statusLabel,
            DepsMode mode,
            bool includeHeuristics,
            object summaryObj,
            AssetDependencyGraph graph,
            AssetGraphNode? targetNode,
            AssetReferencesSnapshot assetReferences,
            IReadOnlyList<AssetDependencyEdge> directDeps,
            IReadOnlyList<AssetGraphNode> transitiveDeps,
            IReadOnlyList<AssetDependencyEdge> directConsumers,
            IReadOnlyList<AssetGraphNode> transitiveConsumers,
            IReadOnlyList<DependencyReferencePath> referencePaths,
            List<AssetGraphNode> allNodes,
            List<AssetDependencyEdge> allEdges,
            IReadOnlyList<AssetGraphNode> orphans,
            IReadOnlyList<SharedResourceInfo> shared,
            IReadOnlyList<AssetDependencyEdge> broken,
            List<AssetNodeGroup> groupings,
            List<CliDiagnosticEntry> diagnostics)
        {
            if (targetNode != null)
            {
                var targetPayload = new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    command = "deps",
                    status = statusLabel,
                    mode = "target",
                    includeHeuristics,
                    summary = summaryObj,
                    target = targetNode,
                    references = assetReferences.References,
                    referencedBy = assetReferences.ReferencedBy,
                    directDependencies = directDeps,
                    transitiveDependencies = transitiveDeps,
                    directConsumers,
                    transitiveConsumers,
                    referencePaths,
                    diagnostics
                };
                return CliStructuredJson.SerializeIndented(targetPayload);
            }

            var files = graph.LoadedFileScopeKeys
                .OrderBy(static k => k, StringComparer.Ordinal)
                .Select(k => new { fileScopeKey = k, nodeCount = graph.FindNodesInFile(k).Count })
                .ToList();

            object payload = mode switch
            {
                DepsMode.Orphans => new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    command = "deps",
                    status = statusLabel,
                    mode = "orphans",
                    includeHeuristics,
                    summary = summaryObj,
                    orphanCount = orphans.Count,
                    orphans,
                    diagnostics
                },
                DepsMode.Shared => new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    command = "deps",
                    status = statusLabel,
                    mode = "shared",
                    includeHeuristics,
                    summary = summaryObj,
                    sharedCount = shared.Count,
                    sharedResources = shared,
                    diagnostics
                },
                DepsMode.Broken => new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    command = "deps",
                    status = statusLabel,
                    mode = "broken",
                    includeHeuristics,
                    summary = summaryObj,
                    brokenCount = broken.Count,
                    brokenEdges = broken,
                    diagnostics
                },
                DepsMode.Groupings => new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    command = "deps",
                    status = statusLabel,
                    mode = "groupings",
                    includeHeuristics,
                    summary = summaryObj,
                    groupCount = groupings.Count,
                    groupings,
                    diagnostics
                },
                _ => new
                {
                    schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                    command = "deps",
                    status = statusLabel,
                    mode = "full",
                    includeHeuristics,
                    summary = summaryObj,
                    files,
                    nodes = allNodes,
                    edges = allEdges,
                    diagnostics
                }
            };

            return CliStructuredJson.SerializeIndented(payload);
        }

        private static void StreamDepsJsonl(
            CliNdjsonWriter writer,
            string statusLabel,
            DepsMode mode,
            bool includeHeuristics,
            object summaryObj,
            AssetDependencyGraph graph,
            AssetGraphNode? targetNode,
            AssetReferencesSnapshot assetReferences,
            IReadOnlyList<AssetDependencyEdge> directDeps,
            IReadOnlyList<AssetGraphNode> transitiveDeps,
            IReadOnlyList<AssetDependencyEdge> directConsumers,
            IReadOnlyList<AssetGraphNode> transitiveConsumers,
            IReadOnlyList<DependencyReferencePath> referencePaths,
            IReadOnlyList<AssetGraphNode> orphans,
            IReadOnlyList<SharedResourceInfo> shared,
            IReadOnlyList<AssetDependencyEdge> broken,
            List<AssetNodeGroup> groupings,
            List<CliDiagnosticEntry> diagnostics,
            CancellationToken cancellationToken)
        {
            writer.WriteRawLine(new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                recordType = "summary",
                command = "deps",
                status = statusLabel,
                mode = targetNode != null ? "target" : mode.ToString().ToLowerInvariant(),
                includeHeuristics,
                summary = summaryObj
            });

            if (targetNode != null)
            {
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "target", data = targetNode });
                foreach (var reference in assetReferences.References)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "reference", data = reference });
                }
                foreach (var reference in assetReferences.ReferencedBy)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "referencedBy", data = reference });
                }
                foreach (var edge in directDeps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "directDependency", data = edge });
                }
                foreach (var node in transitiveDeps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "transitiveDependency", data = node });
                }
                foreach (var edge in directConsumers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "directConsumer", data = edge });
                }
                foreach (var node in transitiveConsumers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "transitiveConsumer", data = node });
                }
                foreach (var path in referencePaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "referencePath", data = path });
                }
            }
            else
            {
                switch (mode)
                {
                    case DepsMode.Orphans:
                        foreach (var node in orphans)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "orphan", data = node });
                        }
                        break;
                    case DepsMode.Shared:
                        foreach (var item in shared)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "sharedResource", data = item });
                        }
                        break;
                    case DepsMode.Broken:
                        foreach (var edge in broken)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "brokenEdge", data = edge });
                        }
                        break;
                    case DepsMode.Groupings:
                        foreach (var group in groupings)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "group", data = group });
                        }
                        break;
                    default:
                        foreach (var node in graph.Nodes.OrderBy(static n => n.Key))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "node", data = node });
                        }
                        for (int i = 0; i < graph.Edges.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var edge = graph.Edges[i];
                            if (includeHeuristics || edge.EvidenceKind != DependencyEvidenceKind.HeuristicMatch)
                            {
                                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "edge", data = edge });
                            }
                        }
                        break;
                }
            }

            foreach (var diag in diagnostics)
            {
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "diagnostic", data = diag });
            }
        }

        private static void StreamDepsNdjson(
            CliNdjsonWriter writer,
            string statusLabel,
            CliExitCode exitCode,
            DepsMode mode,
            bool includeHeuristics,
            object summaryObj,
            AssetDependencyGraph graph,
            AssetGraphNode? targetNode,
            AssetReferencesSnapshot assetReferences,
            IReadOnlyList<AssetDependencyEdge> directDeps,
            IReadOnlyList<AssetGraphNode> transitiveDeps,
            IReadOnlyList<AssetDependencyEdge> directConsumers,
            IReadOnlyList<AssetGraphNode> transitiveConsumers,
            IReadOnlyList<DependencyReferencePath> referencePaths,
            IReadOnlyList<AssetGraphNode> orphans,
            IReadOnlyList<SharedResourceInfo> shared,
            IReadOnlyList<AssetDependencyEdge> broken,
            List<AssetNodeGroup> groupings,
            List<CliDiagnosticEntry> diagnostics,
            CancellationToken cancellationToken)
        {
            if (targetNode != null)
            {
                writer.WriteRecord("target", targetNode);
                foreach (var reference in assetReferences.References)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRecord("reference", reference);
                }
                foreach (var reference in assetReferences.ReferencedBy)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRecord("referencedBy", reference);
                }
                foreach (var edge in directDeps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRecord("directDependency", edge);
                }
                foreach (var node in transitiveDeps)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRecord("transitiveDependency", node);
                }
                foreach (var edge in directConsumers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRecord("directConsumer", edge);
                }
                foreach (var node in transitiveConsumers)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRecord("transitiveConsumer", node);
                }
                foreach (var path in referencePaths)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    writer.WriteRecord("referencePath", path);
                }
            }
            else
            {
                switch (mode)
                {
                    case DepsMode.Orphans:
                        foreach (var node in orphans)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRecord("orphan", node);
                        }
                        break;
                    case DepsMode.Shared:
                        foreach (var item in shared)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRecord("sharedResource", item);
                        }
                        break;
                    case DepsMode.Broken:
                        foreach (var edge in broken)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRecord("brokenEdge", edge);
                        }
                        break;
                    case DepsMode.Groupings:
                        foreach (var group in groupings)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRecord("group", group);
                        }
                        break;
                    default:
                        foreach (var node in graph.Nodes.OrderBy(static n => n.Key))
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            writer.WriteRecord("node", node);
                        }
                        for (int i = 0; i < graph.Edges.Count; i++)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            var edge = graph.Edges[i];
                            if (includeHeuristics || edge.EvidenceKind != DependencyEvidenceKind.HeuristicMatch)
                            {
                                writer.WriteRecord("edge", edge);
                            }
                        }
                        break;
                }
            }

            foreach (var diag in diagnostics)
            {
                writer.WriteRecord("diagnostic", diag);
            }

            writer.WriteSummary(
                new
                {
                    mode = targetNode != null ? "target" : mode.ToString().ToLowerInvariant(),
                    includeHeuristics,
                    summary = summaryObj
                },
                command: "deps",
                status: statusLabel,
                exitCode: (int)exitCode);
        }

        private static string RenderDepsSummary(
            string statusLabel,
            DepsMode mode,
            AssetDependencyGraph graph,
            int provenEdgeCount,
            int brokenEdgeCount,
            int heuristicEdgeCount,
            AssetGraphNode? targetNode,
            AssetReferencesSnapshot assetReferences,
            IReadOnlyList<AssetDependencyEdge> directDeps,
            IReadOnlyList<AssetGraphNode> transitiveDeps,
            IReadOnlyList<AssetDependencyEdge> directConsumers,
            IReadOnlyList<AssetGraphNode> transitiveConsumers,
            IReadOnlyList<DependencyReferencePath> referencePaths,
            IReadOnlyList<AssetGraphNode> orphans,
            IReadOnlyList<SharedResourceInfo> shared,
            IReadOnlyList<AssetDependencyEdge> broken,
            List<AssetNodeGroup> groupings,
            int failedInputs)
        {
            var sb = new StringBuilder();
            sb.AppendLine($"Dependency Graph Summary ({statusLabel})");
            sb.AppendLine($"  Files: {graph.FileCount} | Nodes: {graph.NodeCount} | Edges: {graph.EdgeCount} (proven={provenEdgeCount}, broken={brokenEdgeCount}, heuristic={heuristicEdgeCount})");
            if (failedInputs > 0)
            {
                sb.AppendLine($"  Failed inputs (skipped): {failedInputs}");
            }

            if (targetNode != null)
            {
                sb.AppendLine($"  Target: {targetNode.Key.FormattedKey} ({targetNode.Type}) '{targetNode.Name}'");
                sb.AppendLine($"  References:              {assetReferences.References.Count}");
                sb.AppendLine($"  Referenced by:           {assetReferences.ReferencedBy.Count}");
                sb.AppendLine($"  Direct dependencies:     {directDeps.Count}");
                sb.AppendLine($"  Transitive dependencies: {transitiveDeps.Count}");
                sb.AppendLine($"  Direct consumers:        {directConsumers.Count}");
                sb.AppendLine($"  Transitive consumers:    {transitiveConsumers.Count}");
                sb.AppendLine($"  Reference paths:         {referencePaths.Count}");
                for (int i = 0; i < Math.Min(referencePaths.Count, 10); i++)
                {
                    sb.AppendLine($"    - {referencePaths[i].Explanation}");
                }
            }
            else
            {
                switch (mode)
                {
                    case DepsMode.Orphans:
                        sb.AppendLine($"  Orphan nodes: {orphans.Count}");
                        for (int i = 0; i < Math.Min(orphans.Count, 20); i++)
                            sb.AppendLine($"    - {orphans[i].Key.FormattedKey} ({orphans[i].Type}) {orphans[i].Name}");
                        break;
                    case DepsMode.Shared:
                        sb.AppendLine($"  Shared resources: {shared.Count}");
                        for (int i = 0; i < Math.Min(shared.Count, 20); i++)
                            sb.AppendLine($"    - {shared[i].Node.Key.FormattedKey} ({shared[i].Node.Type}) {shared[i].Node.Name} [consumers={shared[i].ConsumerCount}]");
                        break;
                    case DepsMode.Broken:
                        sb.AppendLine($"  Broken edges: {broken.Count}");
                        for (int i = 0; i < Math.Min(broken.Count, 20); i++)
                            sb.AppendLine($"    - [{broken[i].ResolutionStatus}] {broken[i].Source.FormattedKey} --({broken[i].RelationLabel})--> {broken[i].Target?.FormattedKey ?? broken[i].ExternalFileName}: {broken[i].Reason}");
                        break;
                    case DepsMode.Groupings:
                        sb.AppendLine($"  Groups: {groupings.Count}");
                        for (int i = 0; i < Math.Min(groupings.Count, 20); i++)
                            sb.AppendLine($"    - [{groupings[i].GroupingKind}] {groupings[i].DisplayName} ({groupings[i].Nodes.Count} nodes)");
                        break;
                }
            }

            return sb.ToString().TrimEnd();
        }

        private static string RenderImpactJson(
            string statusLabel,
            bool includeHeuristics,
            AssetImpactReport report,
            List<CliDiagnosticEntry> diagnostics)
        {
            var payload = new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                command = "impact",
                status = statusLabel,
                includeHeuristics,
                operation = report.Operation,
                targets = report.Targets,
                targetNodes = report.TargetNodes,
                provenDirectConsumers = report.ProvenDirectConsumers,
                provenTransitiveConsumers = report.ProvenTransitiveConsumers,
                heuristicAssociations = report.HeuristicAssociations,
                affectedExternalFiles = report.AffectedExternalFiles,
                directReferenceFilesRequiringRewrite = report.DirectReferenceFilesRequiringRewrite,
                ambiguousOrBrokenWarnings = report.AmbiguousOrBrokenWarnings,
                selectiveExportClosure = report.SelectiveExportClosure,
                operationGuidance = report.OperationGuidance,
                counts = new
                {
                    targets = report.Targets.Count,
                    provenDirectConsumers = report.ProvenDirectConsumers.Count,
                    provenTransitiveConsumers = report.ProvenTransitiveConsumers.Count,
                    heuristicAssociations = report.HeuristicAssociations.Count,
                    affectedExternalFiles = report.AffectedExternalFiles.Count,
                    directReferenceFilesRequiringRewrite = report.DirectReferenceFilesRequiringRewrite.Count,
                    selectiveExportClosure = report.SelectiveExportClosure.Count,
                    warnings = report.AmbiguousOrBrokenWarnings.Count
                },
                diagnostics
            };
            return CliStructuredJson.SerializeIndented(payload);
        }

        private static void StreamImpactJsonl(
            CliNdjsonWriter writer,
            string statusLabel,
            bool includeHeuristics,
            AssetImpactReport report,
            List<CliDiagnosticEntry> diagnostics,
            CancellationToken cancellationToken)
        {
            writer.WriteRawLine(new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                recordType = "summary",
                command = "impact",
                status = statusLabel,
                includeHeuristics,
                operation = report.Operation,
                targetCount = report.Targets.Count,
                provenDirectConsumerCount = report.ProvenDirectConsumers.Count,
                provenTransitiveConsumerCount = report.ProvenTransitiveConsumers.Count,
                heuristicAssociationCount = report.HeuristicAssociations.Count,
                affectedExternalFiles = report.AffectedExternalFiles,
                directReferenceFilesRequiringRewrite = report.DirectReferenceFilesRequiringRewrite,
                selectiveExportClosureCount = report.SelectiveExportClosure.Count,
                warningCount = report.AmbiguousOrBrokenWarnings.Count,
                operationGuidance = report.OperationGuidance
            });

            foreach (var node in report.TargetNodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "target", data = node });
            }
            foreach (var node in report.ProvenDirectConsumers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "provenDirectConsumer", data = node });
            }
            foreach (var node in report.ProvenTransitiveConsumers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "provenTransitiveConsumer", data = node });
            }
            foreach (var edge in report.HeuristicAssociations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "heuristicAssociation", data = edge });
            }
            foreach (var node in report.SelectiveExportClosure)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "selectiveExportClosure", data = node });
            }
            foreach (var warning in report.AmbiguousOrBrokenWarnings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "warning", data = warning });
            }
            foreach (var diag in diagnostics)
            {
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "diagnostic", data = diag });
            }
        }

        private static void StreamImpactNdjson(
            CliNdjsonWriter writer,
            string statusLabel,
            CliExitCode exitCode,
            bool includeHeuristics,
            AssetImpactReport report,
            List<CliDiagnosticEntry> diagnostics,
            CancellationToken cancellationToken)
        {
            foreach (var node in report.TargetNodes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("target", node);
            }
            foreach (var node in report.ProvenDirectConsumers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("provenDirectConsumer", node);
            }
            foreach (var node in report.ProvenTransitiveConsumers)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("provenTransitiveConsumer", node);
            }
            foreach (var edge in report.HeuristicAssociations)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("heuristicAssociation", edge);
            }
            foreach (var node in report.SelectiveExportClosure)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("selectiveExportClosure", node);
            }
            foreach (var warning in report.AmbiguousOrBrokenWarnings)
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("warning", warning);
            }
            foreach (var diag in diagnostics)
            {
                writer.WriteRecord("diagnostic", diag);
            }

            writer.WriteSummary(
                new
                {
                    includeHeuristics,
                    operation = report.Operation,
                    targetCount = report.Targets.Count,
                    provenDirectConsumerCount = report.ProvenDirectConsumers.Count,
                    provenTransitiveConsumerCount = report.ProvenTransitiveConsumers.Count,
                    heuristicAssociationCount = report.HeuristicAssociations.Count,
                    affectedExternalFiles = report.AffectedExternalFiles,
                    directReferenceFilesRequiringRewrite = report.DirectReferenceFilesRequiringRewrite,
                    selectiveExportClosureCount = report.SelectiveExportClosure.Count,
                    warningCount = report.AmbiguousOrBrokenWarnings.Count,
                    operationGuidance = report.OperationGuidance
                },
                command: "impact",
                status: statusLabel,
                exitCode: (int)exitCode);
        }

        private static string RenderCompareJson(
            SnapshotBuildComparisonReport report,
            List<SnapshotFileDiffEntry> fileDiffs,
            List<SnapshotAssetDiffEntry> assetDiffs,
            bool onlyChanges,
            HashSet<CompareChangeKindFilter> changeKinds)
        {
            var payload = new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                command = "compare",
                baselineSnapshotId = report.BaselineSnapshotId,
                targetSnapshotId = report.TargetSnapshotId,
                baselineEngineVersion = report.BaselineEngineVersion,
                targetEngineVersion = report.TargetEngineVersion,
                baselineIncludesContentHashes = report.BaselineIncludesContentHashes,
                targetIncludesContentHashes = report.TargetIncludesContentHashes,
                filters = new
                {
                    onlyChanges,
                    changeKinds = changeKinds.OrderBy(static k => k).ToList()
                },
                summary = new
                {
                    addedFilesCount = report.AddedFilesCount,
                    removedFilesCount = report.RemovedFilesCount,
                    modifiedFilesCount = report.ModifiedFilesCount,
                    unchangedFilesCount = report.UnchangedFilesCount,
                    repackedFilesCount = report.RepackedFilesCount,
                    compressionOnlyFilesCount = report.CompressionOnlyFilesCount,
                    metadataOnlyFilesCount = report.MetadataOnlyFilesCount,
                    unchangedContentVerifiedCount = report.UnchangedContentVerifiedCount,
                    unchangedMetadataOnlyCount = report.UnchangedMetadataOnlyCount,
                    unchangedCount = report.UnchangedCount,
                    modifiedCount = report.ModifiedCount,
                    addedCount = report.AddedCount,
                    removedCount = report.RemovedCount,
                    renamedCount = report.RenamedCount,
                    movedCount = report.MovedCount,
                    repackagedCount = report.RepackagedCount,
                    relocatedCount = report.RelocatedCount,
                    repackedCount = report.RepackedCount,
                    compressionOnlyCount = report.CompressionOnlyCount,
                    metadataOnlyCount = report.MetadataOnlyCount,
                    totalFileDiffCount = report.FileDiffs.Count,
                    totalAssetDiffCount = report.AssetDiffs.Count,
                    emittedFileDiffCount = fileDiffs.Count,
                    emittedAssetDiffCount = assetDiffs.Count
                },
                countsByChangeKind = report.CountsByChangeKind,
                countsBySemanticChangeKind = report.CountsBySemanticChangeKind,
                fileDiffs,
                assetDiffs
            };
            return CliStructuredJson.SerializeIndented(payload);
        }

        private static IEnumerable<SnapshotFileDiffEntry> EnumerateFilteredFileDiffs(
            SnapshotBuildComparisonReport report,
            bool onlyChanges)
        {
            for (int i = 0; i < report.FileDiffs.Count; i++)
            {
                var f = report.FileDiffs[i];
                if (!onlyChanges || f.ChangeKind != SnapshotFileChangeKind.Unchanged)
                {
                    yield return f;
                }
            }
        }

        private static IEnumerable<SnapshotAssetDiffEntry> EnumerateFilteredAssetDiffs(
            SnapshotBuildComparisonReport report,
            bool onlyChanges,
            HashSet<CompareChangeKindFilter> changeKinds)
        {
            for (int i = 0; i < report.AssetDiffs.Count; i++)
            {
                var d = report.AssetDiffs[i];
                if (onlyChanges
                    && (d.ChangeKind == SnapshotAssetChangeKind.UnchangedContentVerified
                        || d.ChangeKind == SnapshotAssetChangeKind.UnchangedMetadataOnly))
                {
                    continue;
                }

                if (changeKinds.Count > 0 && !MatchesCompareChangeKindFilter(d, changeKinds))
                {
                    continue;
                }

                yield return d;
            }
        }

        private static bool TryParseCompareChangeKindFilter(string token, out CompareChangeKindFilter filter)
        {
            var normalized = token.Trim().ToLowerInvariant();
            switch (normalized)
            {
                case "unchanged":
                    filter = CompareChangeKindFilter.Unchanged;
                    return true;
                case "unchangedcontentverified":
                case "unchanged-content-verified":
                    filter = CompareChangeKindFilter.UnchangedContentVerified;
                    return true;
                case "unchangedmetadataonly":
                case "unchanged-metadata-only":
                    filter = CompareChangeKindFilter.UnchangedMetadataOnly;
                    return true;
                case "modified":
                    filter = CompareChangeKindFilter.Modified;
                    return true;
                case "added":
                    filter = CompareChangeKindFilter.Added;
                    return true;
                case "removed":
                    filter = CompareChangeKindFilter.Removed;
                    return true;
                case "renamed":
                    filter = CompareChangeKindFilter.Renamed;
                    return true;
                case "moved":
                    filter = CompareChangeKindFilter.Moved;
                    return true;
                case "repackaged":
                    filter = CompareChangeKindFilter.Repackaged;
                    return true;
                case "repacked":
                    filter = CompareChangeKindFilter.Repacked;
                    return true;
                case "relocated":
                    filter = CompareChangeKindFilter.Relocated;
                    return true;
                case "compression-only":
                case "compressiononly":
                    filter = CompareChangeKindFilter.CompressionOnly;
                    return true;
                case "metadata-only":
                case "metadataonly":
                    filter = CompareChangeKindFilter.MetadataOnly;
                    return true;
                default:
                    filter = CompareChangeKindFilter.Modified;
                    return false;
            }
        }

        private static bool MatchesCompareChangeKindFilter(
            SnapshotAssetDiffEntry diff,
            HashSet<CompareChangeKindFilter> filters)
        {
            foreach (var filter in filters)
            {
                bool matched = filter switch
                {
                    CompareChangeKindFilter.Unchanged =>
                        diff.ChangeKind is SnapshotAssetChangeKind.UnchangedContentVerified or SnapshotAssetChangeKind.UnchangedMetadataOnly,
                    CompareChangeKindFilter.UnchangedContentVerified =>
                        diff.ChangeKind == SnapshotAssetChangeKind.UnchangedContentVerified,
                    CompareChangeKindFilter.UnchangedMetadataOnly =>
                        diff.ChangeKind == SnapshotAssetChangeKind.UnchangedMetadataOnly,
                    CompareChangeKindFilter.Modified =>
                        diff.ChangeKind == SnapshotAssetChangeKind.Modified,
                    CompareChangeKindFilter.Added =>
                        diff.ChangeKind == SnapshotAssetChangeKind.Added,
                    CompareChangeKindFilter.Removed =>
                        diff.ChangeKind == SnapshotAssetChangeKind.Removed,
                    CompareChangeKindFilter.Renamed =>
                        diff.ChangeKind == SnapshotAssetChangeKind.Renamed,
                    CompareChangeKindFilter.Moved =>
                        diff.ChangeKind == SnapshotAssetChangeKind.Moved,
                    CompareChangeKindFilter.Repackaged =>
                        diff.ChangeKind == SnapshotAssetChangeKind.Repackaged,
                    CompareChangeKindFilter.Repacked =>
                        diff.SemanticChangeKind == SnapshotSemanticChangeKind.Repacked,
                    CompareChangeKindFilter.Relocated =>
                        diff.ChangeKind == SnapshotAssetChangeKind.Relocated
                        || diff.SemanticChangeKind == SnapshotSemanticChangeKind.Relocated,
                    CompareChangeKindFilter.CompressionOnly =>
                        diff.ChangeKind == SnapshotAssetChangeKind.CompressionOnly
                        || diff.SemanticChangeKind == SnapshotSemanticChangeKind.CompressionOnly,
                    CompareChangeKindFilter.MetadataOnly =>
                        diff.ChangeKind == SnapshotAssetChangeKind.MetadataOnly
                        || diff.SemanticChangeKind == SnapshotSemanticChangeKind.MetadataOnly,
                    _ => false
                };
                if (matched)
                {
                    return true;
                }
            }

            return false;
        }

        private static void StreamCompareJsonl(
            CliNdjsonWriter writer,
            SnapshotBuildComparisonReport report,
            bool onlyChanges,
            HashSet<CompareChangeKindFilter> changeKinds,
            out int emittedFileDiffCount,
            out int emittedAssetDiffCount,
            CancellationToken cancellationToken)
        {
            int fileCount = 0;
            foreach (var _ in EnumerateFilteredFileDiffs(report, onlyChanges))
            {
                fileCount++;
            }

            int assetCount = 0;
            foreach (var _ in EnumerateFilteredAssetDiffs(report, onlyChanges, changeKinds))
            {
                assetCount++;
            }

            emittedFileDiffCount = fileCount;
            emittedAssetDiffCount = assetCount;

            writer.WriteRawLine(new
            {
                schemaVersion = CliStructuredJson.CurrentSchemaVersion,
                recordType = "summary",
                command = "compare",
                baselineSnapshotId = report.BaselineSnapshotId,
                targetSnapshotId = report.TargetSnapshotId,
                baselineEngineVersion = report.BaselineEngineVersion,
                targetEngineVersion = report.TargetEngineVersion,
                baselineIncludesContentHashes = report.BaselineIncludesContentHashes,
                targetIncludesContentHashes = report.TargetIncludesContentHashes,
                addedFilesCount = report.AddedFilesCount,
                removedFilesCount = report.RemovedFilesCount,
                modifiedFilesCount = report.ModifiedFilesCount,
                unchangedFilesCount = report.UnchangedFilesCount,
                repackedFilesCount = report.RepackedFilesCount,
                compressionOnlyFilesCount = report.CompressionOnlyFilesCount,
                metadataOnlyFilesCount = report.MetadataOnlyFilesCount,
                unchangedContentVerifiedCount = report.UnchangedContentVerifiedCount,
                unchangedMetadataOnlyCount = report.UnchangedMetadataOnlyCount,
                unchangedCount = report.UnchangedCount,
                modifiedCount = report.ModifiedCount,
                addedCount = report.AddedCount,
                removedCount = report.RemovedCount,
                renamedCount = report.RenamedCount,
                movedCount = report.MovedCount,
                repackagedCount = report.RepackagedCount,
                relocatedCount = report.RelocatedCount,
                repackedCount = report.RepackedCount,
                compressionOnlyCount = report.CompressionOnlyCount,
                metadataOnlyCount = report.MetadataOnlyCount,
                emittedFileDiffCount = fileCount,
                emittedAssetDiffCount = assetCount
            });

            foreach (var fileDiff in EnumerateFilteredFileDiffs(report, onlyChanges))
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "fileDiff", data = fileDiff });
            }

            foreach (var assetDiff in EnumerateFilteredAssetDiffs(report, onlyChanges, changeKinds))
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRawLine(new { schemaVersion = CliStructuredJson.CurrentSchemaVersion, recordType = "assetDiff", data = assetDiff });
            }
        }

        private static void StreamCompareNdjson(
            CliNdjsonWriter writer,
            SnapshotBuildComparisonReport report,
            bool onlyChanges,
            HashSet<CompareChangeKindFilter> changeKinds,
            out int emittedFileDiffCount,
            out int emittedAssetDiffCount,
            CancellationToken cancellationToken)
        {
            int fileCount = 0;
            foreach (var fileDiff in EnumerateFilteredFileDiffs(report, onlyChanges))
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("fileDiff", fileDiff);
                fileCount++;
            }

            int assetCount = 0;
            foreach (var assetDiff in EnumerateFilteredAssetDiffs(report, onlyChanges, changeKinds))
            {
                cancellationToken.ThrowIfCancellationRequested();
                writer.WriteRecord("assetDiff", assetDiff);
                assetCount++;
            }

            emittedFileDiffCount = fileCount;
            emittedAssetDiffCount = assetCount;

            writer.WriteSummary(
                new
                {
                    baselineSnapshotId = report.BaselineSnapshotId,
                    targetSnapshotId = report.TargetSnapshotId,
                    baselineEngineVersion = report.BaselineEngineVersion,
                    targetEngineVersion = report.TargetEngineVersion,
                    baselineIncludesContentHashes = report.BaselineIncludesContentHashes,
                    targetIncludesContentHashes = report.TargetIncludesContentHashes,
                    addedFilesCount = report.AddedFilesCount,
                    removedFilesCount = report.RemovedFilesCount,
                    modifiedFilesCount = report.ModifiedFilesCount,
                    unchangedFilesCount = report.UnchangedFilesCount,
                    repackedFilesCount = report.RepackedFilesCount,
                    compressionOnlyFilesCount = report.CompressionOnlyFilesCount,
                    metadataOnlyFilesCount = report.MetadataOnlyFilesCount,
                    unchangedContentVerifiedCount = report.UnchangedContentVerifiedCount,
                    unchangedMetadataOnlyCount = report.UnchangedMetadataOnlyCount,
                    unchangedCount = report.UnchangedCount,
                    modifiedCount = report.ModifiedCount,
                    addedCount = report.AddedCount,
                    removedCount = report.RemovedCount,
                    renamedCount = report.RenamedCount,
                    movedCount = report.MovedCount,
                    repackagedCount = report.RepackagedCount,
                    relocatedCount = report.RelocatedCount,
                    repackedCount = report.RepackedCount,
                    compressionOnlyCount = report.CompressionOnlyCount,
                    metadataOnlyCount = report.MetadataOnlyCount,
                    emittedFileDiffCount = fileCount,
                    emittedAssetDiffCount = assetCount
                },
                command: "compare",
                status: "Completed",
                exitCode: (int)CliExitCode.Success);
        }

        private static string RenderCompareCsv(List<SnapshotAssetDiffEntry> assetDiffs)
        {
            var sb = new StringBuilder();
            sb.AppendLine("changeKind,confidence,type,baselineFile,baselineSerializedFile,baselinePathId,baselineName,baselineByteSize,targetFile,targetSerializedFile,targetPathId,targetName,targetByteSize,changedFields,reason,semanticChangeKind");

            for (int i = 0; i < assetDiffs.Count; i++)
            {
                var d = assetDiffs[i];
                var b = d.BaselineAsset;
                var t = d.TargetAsset;
                string assetType = (t?.Type ?? b?.Type ?? ClassIDType.UnknownType).ToString();

                sb.AppendLine(string.Join(",",
                    CliRunner.EscapeCsv(d.ChangeKind.ToString()),
                    CliRunner.EscapeCsv(d.Confidence.ToString()),
                    CliRunner.EscapeCsv(assetType),
                    CliRunner.EscapeCsv(b?.RelativeFilePath ?? string.Empty),
                    CliRunner.EscapeCsv(b?.SerializedFileName ?? string.Empty),
                    b != null ? b.PathId.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    CliRunner.EscapeCsv(b?.Name ?? string.Empty),
                    b != null ? b.ByteSize.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    CliRunner.EscapeCsv(t?.RelativeFilePath ?? string.Empty),
                    CliRunner.EscapeCsv(t?.SerializedFileName ?? string.Empty),
                    t != null ? t.PathId.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    CliRunner.EscapeCsv(t?.Name ?? string.Empty),
                    t != null ? t.ByteSize.ToString(CultureInfo.InvariantCulture) : string.Empty,
                    CliRunner.EscapeCsv(string.Join(";", d.ChangedFields)),
                    CliRunner.EscapeCsv(d.Reason),
                    CliRunner.EscapeCsv(d.SemanticChangeKind.ToString())));
            }

            return sb.ToString().TrimEnd();
        }

        private static string RenderCompareSummary(
            SnapshotBuildComparisonReport report,
            List<SnapshotFileDiffEntry> fileDiffs,
            List<SnapshotAssetDiffEntry> assetDiffs,
            bool onlyChanges,
            HashSet<CompareChangeKindFilter> changeKinds)
        {
            var sb = new StringBuilder(report.ToSummaryString().TrimEnd());
            if (onlyChanges || changeKinds.Count > 0)
            {
                sb.AppendLine();
                sb.AppendLine($"Filtered view: {fileDiffs.Count} file diff(s), {assetDiffs.Count} asset diff(s)");
            }
            return sb.ToString().TrimEnd();
        }

        private static void EmitStreamingOutput(
            Action<CliNdjsonWriter> streamAction,
            string? outputPath,
            string formatName,
            string commandName,
            TextWriter stdout,
            TextWriter stderr,
            List<CliManifestOutputFile> outputs)
        {
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                var written = CliWritePolicy.WriteStreamingFile(
                    outputPath,
                    stream =>
                    {
                        using var writer = new CliNdjsonWriter(stream, CliStructuredJson.Compact, leaveOpen: true);
                        streamAction(writer);
                    },
                    role: "primary",
                    format: formatName);
                outputs.Add(written);
                stderr.WriteLine($"Wrote '{commandName}' ({formatName}) output to: {written.Path}");
            }
            else
            {
                using var writer = new CliNdjsonWriter(stdout, CliStructuredJson.Compact, leaveOpen: true);
                streamAction(writer);
            }
        }

        private static void EmitRenderedOutput(
            string content,
            string? outputPath,
            string formatName,
            string commandName,
            TextWriter stdout,
            TextWriter stderr,
            List<CliManifestOutputFile> outputs)
        {
            if (!string.IsNullOrWhiteSpace(outputPath))
            {
                var written = CliWritePolicy.WriteTextFile(outputPath, content + Environment.NewLine, role: "primary", format: formatName);
                outputs.Add(written);
                stderr.WriteLine($"Wrote '{commandName}' ({formatName}) output to: {written.Path}");
            }
            else
            {
                stdout.WriteLine(content);
            }
        }

        private static void WriteFailureManifest(
            string? manifestPath,
            string command,
            DateTimeOffset startedUtc,
            long elapsedMs,
            CliExitCode exitCode,
            SortedDictionary<string, string> options,
            List<CliManifestInputFile> inputs,
            List<CliDiagnosticEntry> diagnostics,
            TextWriter stderr)
        {
            if (string.IsNullOrWhiteSpace(manifestPath))
            {
                return;
            }

            var manifest = new CliRunManifest
            {
                Command = command,
                StartedUtc = startedUtc,
                CompletedUtc = DateTimeOffset.UtcNow,
                ElapsedMs = elapsedMs,
                ExitCode = (int)exitCode,
                ExitCodeName = exitCode.ToString(),
                Options = options,
                Inputs = inputs,
                Diagnostics = diagnostics
            };
            CliWritePolicy.TryWriteRunManifest(manifestPath, manifest, stderr);
        }

        private static int InvalidArg(TextWriter stderr, string message)
        {
            stderr.WriteLine($"Error: {message}");
            return (int)CliExitCode.InvalidArguments;
        }

        private static bool TryParseFormat(
            string raw,
            bool allowJsonl,
            bool allowCsv,
            TextWriter stderr,
            out StructuredFormat format,
            bool allowNdjson = false)
        {
            bool ndjsonAllowed = allowNdjson || allowJsonl;
            switch (raw.ToLowerInvariant())
            {
                case "summary":
                case "text":
                    format = StructuredFormat.Summary;
                    return true;
                case "json":
                    format = StructuredFormat.Json;
                    return true;
                case "jsonl" when allowJsonl:
                    format = StructuredFormat.Jsonl;
                    return true;
                case "ndjson" when ndjsonAllowed:
                    format = StructuredFormat.Ndjson;
                    return true;
                case "csv" when allowCsv:
                    format = StructuredFormat.Csv;
                    return true;
                default:
                    format = StructuredFormat.Summary;
                    var supported = new List<string> { "summary", "json" };
                    if (allowJsonl) supported.Add("jsonl");
                    if (ndjsonAllowed) supported.Add("ndjson");
                    if (allowCsv) supported.Add("csv");
                    stderr.WriteLine($"Error: unsupported --format '{raw}'. Supported: {string.Join(", ", supported)}.");
                    return false;
            }
        }

        private static bool TryParseDepsMode(string raw, TextWriter stderr, out DepsMode mode)
        {
            switch (raw.ToLowerInvariant())
            {
                case "full":
                    mode = DepsMode.Full;
                    return true;
                case "orphans":
                    mode = DepsMode.Orphans;
                    return true;
                case "shared":
                    mode = DepsMode.Shared;
                    return true;
                case "broken":
                    mode = DepsMode.Broken;
                    return true;
                case "groupings":
                    mode = DepsMode.Groupings;
                    return true;
                default:
                    mode = DepsMode.Full;
                    stderr.WriteLine($"Error: unsupported --mode '{raw}'. Supported: full, orphans, shared, broken, groupings.");
                    return false;
            }
        }

        private static bool TryParseGroupingKinds(string raw, TextWriter stderr, out List<AssetGroupingKind>? kinds)
        {
            kinds = new List<AssetGroupingKind>();
            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(token, "all", StringComparison.OrdinalIgnoreCase))
                {
                    kinds = Enum.GetValues<AssetGroupingKind>().ToList();
                    return true;
                }

                if (!Enum.TryParse<AssetGroupingKind>(token, ignoreCase: true, out var parsed))
                {
                    stderr.WriteLine($"Error: unsupported --grouping '{token}'. Supported: hierarchy, material, skeleton, scene, prefab, container, all.");
                    kinds = null;
                    return false;
                }
                if (!kinds.Contains(parsed))
                {
                    kinds.Add(parsed);
                }
            }

            if (kinds.Count == 0)
            {
                stderr.WriteLine("Error: empty --grouping filter.");
                kinds = null;
                return false;
            }
            return true;
        }

        private static bool TryParseImpactOperation(string raw, TextWriter stderr, out ImpactOperationKind operation)
        {
            switch (raw.ToLowerInvariant())
            {
                case "modify":
                    operation = ImpactOperationKind.Modify;
                    return true;
                case "replace":
                    operation = ImpactOperationKind.Replace;
                    return true;
                case "remove":
                    operation = ImpactOperationKind.Remove;
                    return true;
                case "change-identity":
                case "changeidentity":
                    operation = ImpactOperationKind.ChangeIdentity;
                    return true;
                default:
                    operation = ImpactOperationKind.Modify;
                    stderr.WriteLine($"Error: unsupported --operation '{raw}'. Supported: modify, replace, remove, change-identity.");
                    return false;
            }
        }

        private static void WriteExitCodesTable(TextWriter writer)
        {
            writer.WriteLine();
            writer.WriteLine("Standardized exit codes (structured commands: deps, impact, snapshot, compare/diff):");
            writer.WriteLine("    0  Success                  Operation completed without errors");
            writer.WriteLine("    1  RuntimeError             Unexpected failure, corrupt input, or failed verification");
            writer.WriteLine("    2  InvalidArguments         Invalid command, option, or missing required argument");
            writer.WriteLine("    3  InputNotFound            Specified input path or requested target was not found");
            writer.WriteLine("    4  PartialFailure           Completed with partial results under --continue-on-error");
            writer.WriteLine("    5  OverwriteOrPolicyBlocked Refused to overwrite existing output without --allow-overwrite/--force");
            writer.WriteLine("  130  Cancelled                Interrupted by SIGINT (Ctrl+C) or SIGTERM");
        }

        private static void PrintDepsHelp(TextWriter writer)
        {
            writer.WriteLine("AssetStudio.CLI deps - Inspect asset dependency graphs headlessly");
            writer.WriteLine();
            writer.WriteLine("Usage:");
            writer.WriteLine("  AssetStudio.CLI deps --input <path> [options]");
            writer.WriteLine();
            writer.WriteLine("Options:");
            writer.WriteLine("  --input, -i <path>            Input file or directory (repeatable)");
            writer.WriteLine("  --mode <mode>                 full | orphans | shared | broken | groupings (default: full)");
            writer.WriteLine("  --target <FileScopeKey#PathId> Query asset references, dependency edges, consumers, and reference paths");
            writer.WriteLine("  --to <FileScopeKey#PathId>    Explain reference paths from --target to --to");
            writer.WriteLine("  --grouping <kinds>            Grouping filter for --mode groupings (hierarchy|material|skeleton|scene|prefab|container|all)");
            writer.WriteLine("  --min-consumers <n>           Minimum consumer count for --mode shared (default: 2)");
            writer.WriteLine("  --include-heuristics          Include heuristic associations in addition to proven edges");
            writer.WriteLine("  --format <fmt>                summary | json | jsonl | ndjson (default: summary)");
            writer.WriteLine("  --output, -o <file>           Write formatted output to file (fails with code 5 if file exists)");
            writer.WriteLine("  --allow-overwrite, --force    Allow replacing existing --output / --manifest-out files");
            writer.WriteLine("  --manifest-out <file>         Write reproducible run manifest JSON (hashes, options, counts)");
            writer.WriteLine("  --continue-on-error           Continue on failed/missing inputs and exit with code 4 on partial results");
            writer.WriteLine();
            writer.WriteLine("Examples:");
            writer.WriteLine("  AssetStudio.CLI deps --input ./build --format json");
            writer.WriteLine("  AssetStudio.CLI deps --input ./build --mode broken --format jsonl");
            writer.WriteLine("  AssetStudio.CLI deps --input ./build --target \"fixture::CAB-abc#12345\" --format json");
            WriteExitCodesTable(writer);
        }

        private static void PrintImpactHelp(TextWriter writer)
        {
            writer.WriteLine("AssetStudio.CLI impact - Analyze pre-edit and selective-export impact headlessly");
            writer.WriteLine();
            writer.WriteLine("Usage:");
            writer.WriteLine("  AssetStudio.CLI impact --input <path> (--target <FileScopeKey#PathId> | --name <name> | --type <ClassID>) [options]");
            writer.WriteLine();
            writer.WriteLine("Options:");
            writer.WriteLine("  --input, -i <path>            Input file or directory (repeatable)");
            writer.WriteLine("  --target <FileScopeKey#PathId> Explicit target asset key (repeatable)");
            writer.WriteLine("  --name <name>                 Select target assets matching exact name (case-insensitive)");
            writer.WriteLine("  --type <ClassID>              Select target assets matching Unity ClassID (e.g. Material, Texture2D)");
            writer.WriteLine("  --operation <op>              modify | replace | remove | change-identity (default: modify)");
            writer.WriteLine("  --include-heuristics          Compute heuristic associations (kept strictly separate from proven consumers)");
            writer.WriteLine("  --format <fmt>                summary | json | jsonl | ndjson (default: summary)");
            writer.WriteLine("  --output, -o <file>           Write formatted output to file");
            writer.WriteLine("  --allow-overwrite, --force    Allow replacing existing --output / --manifest-out files");
            writer.WriteLine("  --manifest-out <file>         Write reproducible run manifest JSON");
            writer.WriteLine("  --continue-on-error           Continue on failed/missing inputs and exit with code 4 on partial results");
            writer.WriteLine();
            writer.WriteLine("Examples:");
            writer.WriteLine("  AssetStudio.CLI impact --input ./build --type Texture2D --operation remove --format json");
            writer.WriteLine("  AssetStudio.CLI impact --input ./build --target \"pack/shared.assets#100\" --operation change-identity --include-heuristics --format jsonl");
            WriteExitCodesTable(writer);
        }

        private static void PrintSnapshotHelp(TextWriter writer)
        {
            writer.WriteLine("AssetStudio.CLI snapshot - Create and verify portable build snapshots");
            writer.WriteLine();
            writer.WriteLine("Subcommands:");
            writer.WriteLine("  snapshot create   Generate a portable JSON build snapshot from a build folder or asset file");
            writer.WriteLine("  snapshot verify   Validate schema, portable relative paths, and SHA-256 SnapshotId integrity");
            writer.WriteLine();
            writer.WriteLine("Use 'AssetStudio.CLI snapshot create --help' or 'AssetStudio.CLI snapshot verify --help' for details.");
            WriteExitCodesTable(writer);
        }

        private static void PrintSnapshotCreateHelp(TextWriter writer)
        {
            writer.WriteLine("AssetStudio.CLI snapshot create - Create a portable build snapshot JSON");
            writer.WriteLine();
            writer.WriteLine("Usage:");
            writer.WriteLine("  AssetStudio.CLI snapshot create --input <path> --output <snapshot.json> [options]");
            writer.WriteLine();
            writer.WriteLine("Options:");
            writer.WriteLine("  --input, -i <path>            Build directory or asset/bundle file (repeatable)");
            writer.WriteLine("  --output, -o <snapshot.json>  Destination portable snapshot JSON file (required)");
            writer.WriteLine("  --content-hashes              Compute SHA-256 content hashes for all assets (default: metadata-only)");
            writer.WriteLine("  --incremental <prev.json>     Reuse unchanged file entries from an existing snapshot");
            writer.WriteLine("  --read-profile <name>         Optional read profile tag stored in the snapshot");
            writer.WriteLine("  --format <fmt>                summary | json | ndjson (controls stdout report; default: summary)");
            writer.WriteLine("  --allow-overwrite, --force    Allow replacing existing --output / --manifest-out files");
            writer.WriteLine("  --manifest-out <file>         Write reproducible run manifest JSON");
            writer.WriteLine("  --continue-on-error           Continue on failed/missing inputs when multiple inputs are supplied");
            writer.WriteLine();
            writer.WriteLine("Examples:");
            writer.WriteLine("  AssetStudio.CLI snapshot create --input ./build-v1 --output v1.snapshot.json --content-hashes");
            writer.WriteLine("  AssetStudio.CLI snapshot create --input ./build-v2 --output v2.snapshot.json --content-hashes --incremental v1.snapshot.json --allow-overwrite");
            WriteExitCodesTable(writer);
        }

        private static void PrintSnapshotVerifyHelp(TextWriter writer)
        {
            writer.WriteLine("AssetStudio.CLI snapshot verify - Validate portable snapshot integrity and paths");
            writer.WriteLine();
            writer.WriteLine("Usage:");
            writer.WriteLine("  AssetStudio.CLI snapshot verify --input <snapshot.json> [options]");
            writer.WriteLine();
            writer.WriteLine("Options:");
            writer.WriteLine("  --input, -i <snapshot.json>   Portable snapshot JSON file to validate");
            writer.WriteLine("  --format <fmt>                summary | json | ndjson (default: summary)");
            writer.WriteLine("  --output, -o <file>           Write verification output to file");
            writer.WriteLine("  --allow-overwrite, --force    Allow replacing existing --output / --manifest-out files");
            writer.WriteLine("  --manifest-out <file>         Write reproducible run manifest JSON");
            writer.WriteLine();
            writer.WriteLine("Examples:");
            writer.WriteLine("  AssetStudio.CLI snapshot verify --input v1.snapshot.json --format json");
            WriteExitCodesTable(writer);
        }

        private static void PrintCompareHelp(TextWriter writer)
        {
            writer.WriteLine("AssetStudio.CLI compare (alias: diff) - Compare two builds or portable snapshots");
            writer.WriteLine();
            writer.WriteLine("Usage:");
            writer.WriteLine("  AssetStudio.CLI compare --baseline <path> --target <path> [options]");
            writer.WriteLine();
            writer.WriteLine("Options:");
            writer.WriteLine("  --baseline, -b <path>         Baseline snapshot JSON, build directory, or asset/bundle file");
            writer.WriteLine("  --target, -t <path>           Target snapshot JSON, build directory, or asset/bundle file");
            writer.WriteLine("  --content-hashes              Include asset content SHA-256 hashes when snapshotting builds on the fly");
            writer.WriteLine("  --only-changes                Exclude unchanged files and assets from emitted diffs");
            writer.WriteLine("  --change-kind <kinds>         Filter asset diffs by change kind (comma-separated or repeatable)");
            writer.WriteLine("                                Values: modified, relocated, repacked, compression-only, metadata-only, unchanged,");
            writer.WriteLine("                                        added, removed, renamed, moved, repackaged, UnchangedContentVerified, UnchangedMetadataOnly");
            writer.WriteLine("  --format <fmt>                summary | json | jsonl | ndjson | csv (default: summary)");
            writer.WriteLine("  --output, -o <file>           Write comparison output to file");
            writer.WriteLine("  --allow-overwrite, --force    Allow replacing existing --output / --manifest-out files");
            writer.WriteLine("  --manifest-out <file>         Write reproducible run manifest JSON");
            writer.WriteLine();
            writer.WriteLine("Examples:");
            writer.WriteLine("  AssetStudio.CLI compare --baseline v1.snapshot.json --target v2.snapshot.json --only-changes --format json");
            writer.WriteLine("  AssetStudio.CLI diff --baseline ./build-lz4 --target ./build-lzma --content-hashes --format csv --output diff.csv");
            WriteExitCodesTable(writer);
        }
    }
}
