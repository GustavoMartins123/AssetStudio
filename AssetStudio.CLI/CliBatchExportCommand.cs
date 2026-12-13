using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using AssetStudio.Analysis;
using AssetStudio.BatchExport;

namespace AssetStudio.CLI
{
    /// <summary>
    /// Adapts AssetDependencyGraph into IBatchDependencyResolver for batch export dependency selection.
    /// </summary>
    public sealed class AssetDependencyGraphBatchResolver : IBatchDependencyResolver
    {
        private readonly AssetDependencyGraph _graph;

        public AssetDependencyGraphBatchResolver(AssetDependencyGraph graph)
        {
            _graph = graph ?? throw new ArgumentNullException(nameof(graph));
        }

        public AssetDependencyGraph Graph => _graph;

        public BatchAssetKey GetAssetKey(AssetHandle handle)
        {
            ArgumentNullException.ThrowIfNull(handle);
            if (handle.SourceFile != null)
            {
                string scope = _graph.GetFileScopeKey(handle.SourceFile);
                return new BatchAssetKey(scope, handle.PathID);
            }

            return BatchAssetKey.FromHandle(handle);
        }

        public IReadOnlyCollection<BatchAssetKey> GetDependencies(
            BatchAssetKey seed,
            bool transitive,
            int maxDepth,
            bool includeHeuristics)
        {
            var scopedSeed = new ScopedAssetKey(seed.FileScopeKey, seed.PathId);
            if (!transitive)
            {
                var direct = _graph.GetDirectDependencies(scopedSeed, includeHeuristics);
                var result = new List<BatchAssetKey>(direct.Count);
                for (int i = 0; i < direct.Count; i++)
                {
                    var edge = direct[i];
                    if (edge.Target.HasValue
                        && (edge.ResolutionStatus == DependencyResolutionStatus.Resolved
                            || edge.ResolutionStatus == DependencyResolutionStatus.Circular))
                    {
                        var t = edge.Target.Value;
                        result.Add(new BatchAssetKey(t.FileScopeKey, t.PathId));
                    }
                }
                return result;
            }

            var nodes = _graph.GetTransitiveDependencies(scopedSeed, includeHeuristics, maxDepth);
            var list = new List<BatchAssetKey>(nodes.Count);
            for (int i = 0; i < nodes.Count; i++)
            {
                var k = nodes[i].Key;
                list.Add(new BatchAssetKey(k.FileScopeKey, k.PathId));
            }
            return list;
        }

        public IReadOnlyCollection<BatchAssetKey> GetConsumers(
            BatchAssetKey seed,
            bool transitive,
            int maxDepth,
            bool includeHeuristics)
        {
            var scopedSeed = new ScopedAssetKey(seed.FileScopeKey, seed.PathId);
            if (!transitive)
            {
                var direct = _graph.GetDirectConsumers(scopedSeed, includeHeuristics);
                var result = new List<BatchAssetKey>(direct.Count);
                for (int i = 0; i < direct.Count; i++)
                {
                    var s = direct[i].Source;
                    result.Add(new BatchAssetKey(s.FileScopeKey, s.PathId));
                }
                return result;
            }

            var nodes = _graph.GetTransitiveConsumers(scopedSeed, includeHeuristics, maxDepth);
            var list = new List<BatchAssetKey>(nodes.Count);
            for (int i = 0; i < nodes.Count; i++)
            {
                var k = nodes[i].Key;
                list.Add(new BatchAssetKey(k.FileScopeKey, k.PathId));
            }
            return list;
        }
    }

    internal static class CliBatchExportCommand
    {
        public const string Usage =
            "batch-export <path> --output <dir> [--preset <json>] [--save-preset <json>] [--layout flat|by-type|by-container|by-source-file|template] [--template <pattern>] [--collision suffix|path-id-suffix|skip|overwrite|fail] [--type <types>|all] [--exclude-type <types>] [--name <substr>] [--name-glob <glob>] [--name-regex <regex>] [--container <substr>] [--container-glob <glob>] [--prop <path><op><value>] [--deps forward|reverse|both] [--deps-direct] [--deps-depth <n>] [--image-format png|webp|tga|jpeg|bmp] [--model-format glb|gltf|fbx] [--audio-mode decode|preserve|wav] [--assemblies <dir>] [--resume|--no-resume] [--overwrite skip-valid|overwrite-all|skip-existing|fail-on-existing] [--manifest <json>] [--report <json>] [--dry-run] [--format text|json] [--json]";

        public static void PrintHelp(TextWriter stdout)
        {
            stdout.WriteLine("AssetStudio.CLI batch-export - Deterministic, resumable batch asset export with versioned presets");
            stdout.WriteLine("Usage:");
            stdout.WriteLine($"  AssetStudio.CLI {Usage}");
            stdout.WriteLine();
            stdout.WriteLine("Options:");
            stdout.WriteLine("  --output, -o <dir>            Output directory (required)");
            stdout.WriteLine("  --preset <file.json>          Load a versioned ExportPreset JSON file");
            stdout.WriteLine("  --save-preset <file.json>     Save the effective resolved preset to a JSON file");
            stdout.WriteLine("  --layout <mode>               flat | by-type | by-container | by-source-file | template");
            stdout.WriteLine("  --template <pattern>          Path template when --layout template (tokens: {type},{name},{container},{containerDir},{sourceFile},{pathId},{unityVersion})");
            stdout.WriteLine("  --collision <policy>          suffix | path-id-suffix | skip | overwrite | fail");
            stdout.WriteLine("  --type <type>[,<type>...]|all Include asset types");
            stdout.WriteLine("  --exclude-type <types>        Exclude asset types");
            stdout.WriteLine("  --name <substring>            Match asset name by substring (repeatable)");
            stdout.WriteLine("  --name-glob <glob>            Match asset name by glob pattern (repeatable)");
            stdout.WriteLine("  --name-regex <regex>          Match asset name by regex (repeatable)");
            stdout.WriteLine("  --container <substring>       Match container path by substring (repeatable)");
            stdout.WriteLine("  --container-glob <glob>       Match container path by glob pattern (repeatable)");
            stdout.WriteLine("  --prop <expr>                 Serialized property predicate (e.g. m_Width>=64, m_Name~=hero, m_MipCount==1)");
            stdout.WriteLine("  --deps <dir>                  Expand selection via dependency graph: forward | reverse | both");
            stdout.WriteLine("  --deps-direct                 Only direct dependencies/consumers (non-transitive)");
            stdout.WriteLine("  --deps-depth <n>              Maximum dependency traversal depth (default: 64)");
            stdout.WriteLine("  --image-format <fmt>          png | webp | tga | jpeg | bmp");
            stdout.WriteLine("  --model-format <fmt>          glb | gltf | fbx");
            stdout.WriteLine("  --audio-mode <mode>           decode | preserve | wav");
            stdout.WriteLine("  --assemblies <dir>            Managed assemblies directory for MonoBehaviour recovery");
            stdout.WriteLine("  --resume / --no-resume        Enable or disable manifest-backed checksum resume (default: enabled)");
            stdout.WriteLine("  --overwrite <policy>          skip-valid | overwrite-all | skip-existing | fail-on-existing");
            stdout.WriteLine("  --manifest <file.json>        Custom manifest file path (default: <output>/batch-export-manifest.json)");
            stdout.WriteLine("  --report <file.json>          Write standardized ExportReport JSON file");
            stdout.WriteLine("  --dry-run                     Plan deterministic outputs without writing files");
            stdout.WriteLine("  --format text|json | --json   Output pure structured JSON to stdout (logs routed to stderr)");
            stdout.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 3=partial failure, 130=cancelled.");
        }

        public static int Run(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            bool useDecompressionCache,
            CancellationToken cancellationToken)
        {
            string? targetPath = null;
            string? outputDir = null;
            string? presetPath = null;
            string? savePresetPath = null;
            string? manifestPath = null;
            string? reportPath = null;
            bool outputJson = false;

            // First pass: check if --preset was provided so CLI flags override preset values cleanly.
            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--preset", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, "--preset", stderr, out presetPath))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
            }

            ExportPreset preset;
            if (!string.IsNullOrWhiteSpace(presetPath))
            {
                try
                {
                    preset = ExportPreset.LoadFromFile(presetPath);
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"Error loading preset '{presetPath}': {ex.Message}");
                    return CliRunner.ExitInvalidArguments;
                }
            }
            else
            {
                preset = ExportPreset.CreateDefault();
            }

            bool explicitTypesProvided = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--preset", StringComparison.Ordinal))
                {
                    i++;
                    continue;
                }
                else if (string.Equals(arg, "--output", StringComparison.Ordinal) || string.Equals(arg, "-o", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out outputDir))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--save-preset", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out savePresetPath))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--manifest", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out manifestPath))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--layout", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseLayout(val!, out var layout))
                    {
                        return CliRunner.InvalidArg(stderr, $"Invalid --layout value '{val}'. Supported: flat, by-type, by-container, by-source-file, template.");
                    }
                    preset.PathLayout.Layout = layout;
                }
                else if (string.Equals(arg, "--template", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val) || string.IsNullOrWhiteSpace(val))
                    {
                        return CliRunner.InvalidArg(stderr, "Empty --template value.");
                    }
                    preset.PathLayout.Template = val;
                    preset.PathLayout.Layout = ExportDirectoryLayout.Template;
                }
                else if (string.Equals(arg, "--collision", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseCollisionPolicy(val!, out var collision))
                    {
                        return CliRunner.InvalidArg(stderr, $"Invalid --collision value '{val}'. Supported: suffix, path-id-suffix, skip, overwrite, fail.");
                    }
                    preset.PathLayout.CollisionPolicy = collision;
                }
                else if (string.Equals(arg, "--type", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? typeVal))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                    if (!explicitTypesProvided)
                    {
                        preset.Filter.IncludeTypes.Clear();
                        explicitTypesProvided = true;
                    }
                    foreach (var token in typeVal!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (string.Equals(token, "all", StringComparison.OrdinalIgnoreCase))
                        {
                            preset.Filter.IncludeTypes.AddRange(BatchExportEngine.AllSupportedTypes);
                            continue;
                        }
                        if (!CliRunner.TryParseClassId(token, stderr, out var classId))
                        {
                            return CliRunner.ExitInvalidArguments;
                        }
                        if (!preset.Filter.IncludeTypes.Contains(classId))
                        {
                            preset.Filter.IncludeTypes.Add(classId);
                        }
                    }
                }
                else if (string.Equals(arg, "--exclude-type", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? typeVal))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                    foreach (var token in typeVal!.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        if (!CliRunner.TryParseClassId(token, stderr, out var classId))
                        {
                            return CliRunner.ExitInvalidArguments;
                        }
                        if (!preset.Filter.ExcludeTypes.Contains(classId))
                        {
                            preset.Filter.ExcludeTypes.Add(classId);
                        }
                    }
                }
                else if (string.Equals(arg, "--name", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val))
                        return CliRunner.ExitInvalidArguments;
                    preset.Filter.NamePatterns.Add(new ExportStringMatcher { Pattern = val!, MatchKind = ExportMatchKind.Substring });
                }
                else if (string.Equals(arg, "--name-glob", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val))
                        return CliRunner.ExitInvalidArguments;
                    preset.Filter.NamePatterns.Add(new ExportStringMatcher { Pattern = val!, MatchKind = ExportMatchKind.Glob });
                }
                else if (string.Equals(arg, "--name-regex", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val))
                        return CliRunner.ExitInvalidArguments;
                    preset.Filter.NamePatterns.Add(new ExportStringMatcher { Pattern = val!, MatchKind = ExportMatchKind.Regex });
                }
                else if (string.Equals(arg, "--container", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val))
                        return CliRunner.ExitInvalidArguments;
                    preset.Filter.ContainerPatterns.Add(new ExportStringMatcher { Pattern = val!, MatchKind = ExportMatchKind.Substring });
                }
                else if (string.Equals(arg, "--container-glob", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val))
                        return CliRunner.ExitInvalidArguments;
                    preset.Filter.ContainerPatterns.Add(new ExportStringMatcher { Pattern = val!, MatchKind = ExportMatchKind.Glob });
                }
                else if (string.Equals(arg, "--prop", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? expr)
                        || !TryParsePropertyPredicate(expr!, out var predicate))
                    {
                        return CliRunner.InvalidArg(stderr, $"Invalid --prop expression '{expr}'. Expected e.g. m_Width>=64, m_Name~=hero, m_MipCount==1.");
                    }
                    preset.Filter.PropertyPredicates.Add(predicate);
                }
                else if (string.Equals(arg, "--deps", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseDependencyDirection(val!, out var dir))
                    {
                        return CliRunner.InvalidArg(stderr, $"Invalid --deps value '{val}'. Supported: forward, reverse, both, none.");
                    }
                    preset.Filter.Dependencies ??= new ExportDependencyFilterSpec();
                    preset.Filter.Dependencies.Direction = dir;
                }
                else if (string.Equals(arg, "--deps-direct", StringComparison.Ordinal))
                {
                    preset.Filter.Dependencies ??= new ExportDependencyFilterSpec();
                    preset.Filter.Dependencies.Transitive = false;
                }
                else if (string.Equals(arg, "--deps-depth", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !int.TryParse(val, NumberStyles.Integer, CultureInfo.InvariantCulture, out int depth)
                        || depth <= 0)
                    {
                        return CliRunner.InvalidArg(stderr, $"Invalid --deps-depth value '{val}'. Must be a positive integer.");
                    }
                    preset.Filter.Dependencies ??= new ExportDependencyFilterSpec();
                    preset.Filter.Dependencies.MaxDepth = depth;
                }
                else if (string.Equals(arg, "--image-format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !Enum.TryParse<ImageFormat>(val, ignoreCase: true, out var imgFmt))
                    {
                        if (string.Equals(val, "jpg", StringComparison.OrdinalIgnoreCase))
                        {
                            imgFmt = ImageFormat.Jpeg;
                        }
                        else
                        {
                            return CliRunner.InvalidArg(stderr, $"Unsupported --image-format '{val}'. Supported: png, webp, tga, jpeg, bmp.");
                        }
                    }
                    preset.Format.ImageFormat = imgFmt;
                }
                else if (string.Equals(arg, "--model-format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !CliAssetExporter.TryParseModelFormat(val!, out var modelFmt))
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --model-format '{val}'. Supported: glb, gltf, fbx.");
                    }
                    preset.Format.ModelFormat = modelFmt;
                }
                else if (string.Equals(arg, "--audio-mode", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseAudioMode(val!, out var audioMode))
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --audio-mode '{val}'. Supported: decode, preserve, wav.");
                    }
                    preset.Format.AudioExportMode = audioMode;
                }
                else if (string.Equals(arg, "--assemblies", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val))
                        return CliRunner.ExitInvalidArguments;
                    preset.Format.AssembliesDirectory = val;
                }
                else if (string.Equals(arg, "--resume", StringComparison.Ordinal))
                {
                    preset.Execution.ResumeEnabled = true;
                    if (preset.Execution.OverwritePolicy == ExportOverwritePolicy.OverwriteAll)
                    {
                        preset.Execution.OverwritePolicy = ExportOverwritePolicy.SkipValidResume;
                    }
                }
                else if (string.Equals(arg, "--no-resume", StringComparison.Ordinal))
                {
                    preset.Execution.ResumeEnabled = false;
                }
                else if (string.Equals(arg, "--overwrite", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val)
                        || !TryParseOverwritePolicy(val!, out var policy))
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --overwrite '{val}'. Supported: skip-valid, overwrite-all, skip-existing, fail-on-existing.");
                    }
                    preset.Execution.OverwritePolicy = policy;
                }
                else if (string.Equals(arg, "--report", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out reportPath) || string.IsNullOrWhiteSpace(reportPath))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--dry-run", StringComparison.Ordinal))
                {
                    preset.Execution.DryRun = true;
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    outputJson = true;
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? val))
                        return CliRunner.ExitInvalidArguments;
                    if (string.Equals(val, "json", StringComparison.OrdinalIgnoreCase))
                    {
                        outputJson = true;
                    }
                    else if (string.Equals(val, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        outputJson = false;
                    }
                    else
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --format '{val}'. Supported: text, json.");
                    }
                }
                else if (arg.StartsWith('-'))
                {
                    return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for 'batch-export'.");
                }
                else if (targetPath == null)
                {
                    targetPath = arg;
                }
                else
                {
                    return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for 'batch-export'.");
                }
            }

            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return CliRunner.InvalidArg(stderr, "Missing required <path> argument for 'batch-export'.");
            }

            if (string.IsNullOrWhiteSpace(outputDir))
            {
                return CliRunner.InvalidArg(stderr, "Missing required --output <dir> option for 'batch-export'.");
            }

            var validationErrors = preset.Validate();
            if (validationErrors.Count > 0)
            {
                stderr.WriteLine("Error: invalid batch-export configuration: " + string.Join("; ", validationErrors));
                return CliRunner.ExitInvalidArguments;
            }

            if (!string.IsNullOrWhiteSpace(savePresetPath))
            {
                try
                {
                    preset.SaveToFile(savePresetPath);
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"Error saving preset '{savePresetPath}': {ex.Message}");
                    return CliRunner.ExitRuntimeError;
                }
            }

            var sw = System.Diagnostics.Stopwatch.StartNew();

            if (!Directory.Exists(targetPath) && !File.Exists(targetPath))
            {
                sw.Stop();
                string msg = $"path does not exist: {targetPath}";
                var missingReport = CliExportAutomation.BuildFailureReport(
                    "CliBatchExport",
                    targetPath,
                    outputDir,
                    "InputNotFound",
                    msg,
                    sw.ElapsedMilliseconds,
                    dryRun: preset.Execution.DryRun);
                WriteOptionalReport(reportPath, missingReport, stderr);
                stderr.WriteLine($"Error: {msg}");
                if (outputJson)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(BuildErrorJsonPayload(preset, missingReport, sw.ElapsedMilliseconds), BatchExportManifest.JsonOptions));
                }
                return CliRunner.ExitRuntimeError;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                bool needDeps = preset.Filter.Dependencies != null
                    && preset.Filter.Dependencies.Direction != DependencySelectionDirection.None;

                using var assetsManager = CliRunner.CreateHeadlessAssetsManager(
                    useDecompressionCache,
                    targetPath,
                    stderr,
                    lazyLoading: !needDeps);

                CliRunner.LoadPath(assetsManager, targetPath, cancellationToken);

                cancellationToken.ThrowIfCancellationRequested();

                IBatchDependencyResolver? depResolver = null;
                if (needDeps)
                {
                    string? baseDir = Directory.Exists(targetPath)
                        ? Path.GetFullPath(targetPath)
                        : Path.GetDirectoryName(Path.GetFullPath(targetPath));

                    var graph = AssetDependencyGraph.Build(
                        assetsManager.assetsFileList,
                        new DependencyGraphBuildOptions
                        {
                            BaseDirectory = baseDir,
                            IncludeTypeTreeReferences = true,
                            IncludeHeuristicMatches = preset.Filter.Dependencies!.IncludeHeuristics
                        });
                    depResolver = new AssetDependencyGraphBatchResolver(graph);
                }

                var engine = new BatchExportEngine(assetsManager, preset);
                var result = engine.Execute(new BatchExportRequest
                {
                    InputPath = targetPath,
                    OutputDirectory = outputDir,
                    ManifestPath = manifestPath,
                    DependencyResolver = depResolver,
                    ProgressWriter = outputJson ? null : stdout,
                    ErrorWriter = stderr,
                    CancellationToken = cancellationToken
                });

                var exportReport = BuildStandardExportReport(result, targetPath, outputDir);
                WriteOptionalReport(reportPath, exportReport, stderr);

                if (outputJson)
                {
                    var payload = new
                    {
                        schemaVersion = result.Manifest.SchemaVersion,
                        operation = exportReport.Operation,
                        status = exportReport.Status.ToString(),
                        outcomeStatus = exportReport.Status.ToString(),
                        presetName = result.Manifest.PresetName,
                        optionsFingerprint = result.Manifest.OptionsFingerprint,
                        elapsedMs = result.ElapsedMs,
                        dryRun = result.Manifest.DryRun,
                        manifestFilePath = result.ManifestFilePath,
                        exportedCount = exportReport.ExportedCount,
                        skippedCount = exportReport.SkippedCount,
                        partialCount = exportReport.PartialCount,
                        failedCount = exportReport.FailedCount,
                        cancelledCount = exportReport.CancelledCount,
                        missingDependencies = exportReport.MissingDependencies,
                        diagnostics = exportReport.Diagnostics,
                        summary = result.Manifest.Summary,
                        entries = result.Manifest.Entries
                    };
                    stdout.WriteLine(JsonSerializer.Serialize(payload, BatchExportManifest.JsonOptions));
                }
                else
                {
                    var s = result.Manifest.Summary;
                    stdout.WriteLine(
                        result.Manifest.DryRun
                            ? $"Batch dry-run {exportReport.Status.ToString().ToLowerInvariant()}: {s.PlannedCount} planned, {s.ResumedSkippedCount} resumed-skipped, {s.SkippedCount} skipped, {s.FailedCount} failed."
                            : $"Batch export {exportReport.Status.ToString().ToLowerInvariant()}: {s.ExportedCount} exported, {s.ResumedSkippedCount} resumed-skipped, {s.SkippedCount} skipped, {s.FailedCount} failed.");
                    if (!string.IsNullOrEmpty(result.ManifestFilePath))
                    {
                        stdout.WriteLine($"Manifest: {result.ManifestFilePath}");
                    }
                }

                return CliExportAutomation.MapExportOutcomeToExitCode(exportReport.Status);
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                var cancelledReport = CliExportAutomation.BuildCancelledReport(
                    "CliBatchExport",
                    targetPath,
                    outputDir,
                    "Batch export cancelled.",
                    sw.ElapsedMilliseconds,
                    dryRun: preset.Execution.DryRun);
                WriteOptionalReport(reportPath, cancelledReport, stderr);
                stderr.WriteLine("Batch export cancelled.");
                if (outputJson)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(BuildErrorJsonPayload(preset, cancelledReport, sw.ElapsedMilliseconds), BatchExportManifest.JsonOptions));
                }
                return CliRunner.ExitCancelled;
            }
            catch (Exception ex)
            {
                sw.Stop();
                var failReport = CliExportAutomation.BuildFailureReport(
                    "CliBatchExport",
                    targetPath,
                    outputDir,
                    "BatchExportError",
                    ex.Message,
                    sw.ElapsedMilliseconds,
                    dryRun: preset.Execution.DryRun);
                WriteOptionalReport(reportPath, failReport, stderr);
                stderr.WriteLine($"Error running batch-export on '{targetPath}': {ex.Message}");
                if (outputJson)
                {
                    stdout.WriteLine(JsonSerializer.Serialize(BuildErrorJsonPayload(preset, failReport, sw.ElapsedMilliseconds), BatchExportManifest.JsonOptions));
                }
                return CliRunner.ExitRuntimeError;
            }
        }

        private static void WriteOptionalReport(string? reportPath, ExportReport report, TextWriter stderr)
        {
            if (string.IsNullOrWhiteSpace(reportPath))
            {
                return;
            }

            try
            {
                report.WriteJson(reportPath);
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error: failed to write export report '{reportPath}': {ex.Message}");
            }
        }

        private static ExportReport BuildStandardExportReport(BatchExportResult result, string targetPath, string outputDir)
        {
            var s = result.Manifest.Summary;
            var diagnostics = new List<ExportDiagnostic>();
            var missingDependencies = new HashSet<string>(StringComparer.Ordinal);

            foreach (var entry in result.Manifest.Entries)
            {
                if (entry.Status == BatchEntryStatus.Failed)
                {
                    diagnostics.Add(new ExportDiagnostic
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = string.IsNullOrWhiteSpace(entry.FailureCode) ? "ExportError" : entry.FailureCode!,
                        AssetName = entry.AssetName,
                        AssetType = entry.AssetType,
                        SourceFile = entry.SerializedFileName,
                        PathId = entry.PathId,
                        Message = entry.FailureMessage ?? "Batch export failed."
                    });
                }
                else if (entry.Status == BatchEntryStatus.Skipped && !string.IsNullOrWhiteSpace(entry.FailureCode))
                {
                    if (string.Equals(entry.FailureCode, "MissingStreamedResource", StringComparison.OrdinalIgnoreCase)
                        || string.Equals(entry.FailureCode, "MissingAssembly", StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrWhiteSpace(entry.FailureMessage))
                        {
                            missingDependencies.Add(entry.FailureMessage);
                        }
                    }

                    diagnostics.Add(new ExportDiagnostic
                    {
                        Severity = ExportDiagnosticSeverity.Warning,
                        Outcome = ExportItemOutcome.Skipped,
                        Code = entry.FailureCode!,
                        AssetName = entry.AssetName,
                        AssetType = entry.AssetType,
                        SourceFile = entry.SerializedFileName,
                        PathId = entry.PathId,
                        Message = entry.FailureMessage ?? "Skipped."
                    });
                }

                if (entry.FormatLosses != null)
                {
                    foreach (var loss in entry.FormatLosses)
                    {
                        diagnostics.Add(new ExportDiagnostic
                        {
                            Severity = loss.Severity,
                            Outcome = ExportItemOutcome.Exported,
                            Code = loss.Code,
                            AssetName = entry.AssetName,
                            AssetType = entry.AssetType,
                            SourceFile = entry.SerializedFileName,
                            PathId = entry.PathId,
                            Message = loss.Message
                        });
                    }
                }
            }

            int effectiveExported = s.ExportedCount + s.ResumedSkippedCount + s.PlannedCount;
            int cancelledCount = result.WasCancelled ? Math.Max(1, s.TotalMatched - result.Manifest.Entries.Count) : 0;
            var status = ExportReport.ComputeOutcomeStatus(
                exportedCount: effectiveExported,
                skippedCount: s.SkippedCount,
                partialCount: 0,
                failedCount: s.FailedCount,
                cancelledCount: cancelledCount,
                wasCancelled: result.WasCancelled);

            var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
            return CliExportAutomation.NormalizeReport(new ExportReport
            {
                SchemaVersion = CliExportAutomation.CurrentExportReportSchemaVersion,
                Operation = "CliBatchExport",
                Status = status,
                ExporterVersion = string.IsNullOrWhiteSpace(result.Manifest.ExporterVersion) ? identity.DisplayVersion : result.Manifest.ExporterVersion,
                CommitHash = string.IsNullOrWhiteSpace(result.Manifest.CommitHash) ? identity.CommitHash : result.Manifest.CommitHash,
                BuildChannel = string.IsNullOrWhiteSpace(result.Manifest.BuildChannel) ? identity.BuildChannel : result.Manifest.BuildChannel,
                ElapsedMs = result.ElapsedMs,
                InputPath = CliExportAutomation.SafeFullPath(targetPath),
                OutputDirectory = CliExportAutomation.SafeFullPath(outputDir),
                DryRun = result.Manifest.DryRun,
                Options = new SortedDictionary<string, string>(StringComparer.Ordinal)
                {
                    ["presetName"] = result.Manifest.PresetName ?? string.Empty,
                    ["optionsFingerprint"] = result.Manifest.OptionsFingerprint ?? string.Empty,
                    ["dryRun"] = result.Manifest.DryRun.ToString(CultureInfo.InvariantCulture)
                },
                ExportedCount = effectiveExported,
                SkippedCount = s.SkippedCount,
                PartialCount = 0,
                FailedCount = s.FailedCount,
                CancelledCount = cancelledCount,
                MissingDependencies = missingDependencies.OrderBy(static d => d, StringComparer.Ordinal).ToList(),
                Diagnostics = diagnostics
            });
        }

        private static object BuildErrorJsonPayload(ExportPreset preset, ExportReport report, long elapsedMs) => new
        {
            schemaVersion = report.SchemaVersion,
            operation = report.Operation,
            status = report.Status.ToString(),
            outcomeStatus = report.Status.ToString(),
            presetName = preset.Name,
            optionsFingerprint = preset.ComputeOptionsFingerprint(),
            elapsedMs,
            dryRun = preset.Execution.DryRun,
            manifestFilePath = (string?)null,
            exportedCount = report.ExportedCount,
            skippedCount = report.SkippedCount,
            partialCount = report.PartialCount,
            failedCount = report.FailedCount,
            cancelledCount = report.CancelledCount,
            missingDependencies = report.MissingDependencies,
            diagnostics = report.Diagnostics,
            summary = new BatchExportManifestSummary
            {
                TotalMatched = 0,
                ExportedCount = report.ExportedCount,
                SkippedCount = report.SkippedCount,
                FailedCount = report.FailedCount
            },
            entries = Array.Empty<BatchExportManifestEntry>()
        };

        private static bool TryParseLayout(string raw, out ExportDirectoryLayout layout)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "flat":
                    layout = ExportDirectoryLayout.Flat;
                    return true;
                case "by-type":
                case "bytype":
                    layout = ExportDirectoryLayout.ByType;
                    return true;
                case "by-container":
                case "bycontainer":
                    layout = ExportDirectoryLayout.ByContainer;
                    return true;
                case "by-source-file":
                case "bysourcefile":
                    layout = ExportDirectoryLayout.BySourceFile;
                    return true;
                case "template":
                    layout = ExportDirectoryLayout.Template;
                    return true;
                default:
                    layout = ExportDirectoryLayout.ByType;
                    return false;
            }
        }

        private static bool TryParseCollisionPolicy(string raw, out ExportCollisionPolicy policy)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "suffix":
                    policy = ExportCollisionPolicy.Suffix;
                    return true;
                case "path-id-suffix":
                case "pathidsuffix":
                    policy = ExportCollisionPolicy.PathIdSuffix;
                    return true;
                case "skip":
                    policy = ExportCollisionPolicy.Skip;
                    return true;
                case "overwrite":
                    policy = ExportCollisionPolicy.Overwrite;
                    return true;
                case "fail":
                    policy = ExportCollisionPolicy.Fail;
                    return true;
                default:
                    policy = ExportCollisionPolicy.Suffix;
                    return false;
            }
        }

        private static bool TryParseDependencyDirection(string raw, out DependencySelectionDirection dir)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "none":
                    dir = DependencySelectionDirection.None;
                    return true;
                case "forward":
                    dir = DependencySelectionDirection.Forward;
                    return true;
                case "reverse":
                    dir = DependencySelectionDirection.Reverse;
                    return true;
                case "both":
                    dir = DependencySelectionDirection.Both;
                    return true;
                default:
                    dir = DependencySelectionDirection.None;
                    return false;
            }
        }

        private static bool TryParseAudioMode(string raw, out Fsb5ExportMode mode)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "decode":
                    mode = Fsb5ExportMode.Decode;
                    return true;
                case "preserve":
                case "preserve-encoding":
                    mode = Fsb5ExportMode.PreserveEncoding;
                    return true;
                case "wav":
                    mode = Fsb5ExportMode.Wav;
                    return true;
                default:
                    mode = Fsb5ExportMode.Decode;
                    return false;
            }
        }

        private static bool TryParseOverwritePolicy(string raw, out ExportOverwritePolicy policy)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "skip-valid":
                case "skip-valid-resume":
                case "skipvalidresume":
                    policy = ExportOverwritePolicy.SkipValidResume;
                    return true;
                case "overwrite-all":
                case "overwriteall":
                    policy = ExportOverwritePolicy.OverwriteAll;
                    return true;
                case "skip-existing":
                case "skipexisting":
                    policy = ExportOverwritePolicy.SkipExisting;
                    return true;
                case "fail-on-existing":
                case "failonexisting":
                    policy = ExportOverwritePolicy.FailOnExisting;
                    return true;
                default:
                    policy = ExportOverwritePolicy.SkipValidResume;
                    return false;
            }
        }

        internal static bool TryParsePropertyPredicate(string expr, out ExportPropertyPredicate predicate)
        {
            predicate = new ExportPropertyPredicate();
            if (string.IsNullOrWhiteSpace(expr))
            {
                return false;
            }

            // Order matters: check two-character operators before single-character ones.
            (string Token, PropertyPredicateOperator Op)[] operators =
            {
                (">=", PropertyPredicateOperator.GreaterThanOrEqual),
                ("<=", PropertyPredicateOperator.LessThanOrEqual),
                ("==", PropertyPredicateOperator.Equals),
                ("!=", PropertyPredicateOperator.NotEquals),
                ("~=", PropertyPredicateOperator.Contains),
                ("=~", PropertyPredicateOperator.Regex),
                (">", PropertyPredicateOperator.GreaterThan),
                ("<", PropertyPredicateOperator.LessThan),
                ("=", PropertyPredicateOperator.Equals)
            };

            foreach (var (token, op) in operators)
            {
                int idx = expr.IndexOf(token, StringComparison.Ordinal);
                if (idx > 0)
                {
                    string path = expr.Substring(0, idx).Trim();
                    string value = expr.Substring(idx + token.Length).Trim();
                    if (string.IsNullOrEmpty(path))
                    {
                        return false;
                    }

                    predicate = new ExportPropertyPredicate
                    {
                        PropertyPath = path,
                        Operator = op,
                        Value = value
                    };
                    return true;
                }
            }

            // Support existence check: "!prop" -> NotExists, "prop" -> Exists
            string trimmed = expr.Trim();
            if (trimmed.StartsWith('!') && trimmed.Length > 1)
            {
                predicate = new ExportPropertyPredicate
                {
                    PropertyPath = trimmed.Substring(1).Trim(),
                    Operator = PropertyPredicateOperator.NotExists
                };
                return true;
            }

            predicate = new ExportPropertyPredicate
            {
                PropertyPath = trimmed,
                Operator = PropertyPredicateOperator.Exists
            };
            return true;
        }
    }
}
