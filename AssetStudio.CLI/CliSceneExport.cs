#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace AssetStudio.CLI
{
    internal static partial class CliSceneExport
    {
        public const string CommandName = "export-scene";

        public const string Usage =
            "export-scene <input> --output <dir or file> [--mode glb|gltf|fbx|unity-project|prefab|unitypackage] [--scene-name <name>] [--file <name or source path>] [--path-id <id>] [--filter <substring>] [--root <file> <id>] [--clip <file> <id>] [--material <file> <id>] [--texture <file> <id>] [--dependency <serialized file>] [--additive-scene <file>] [--assemblies <Managed folder>] [--also-package [path.unitypackage]] [--include-inactive|--active-only] [--lod lod0|all] [--render-pipeline builtin|auto|urp|hdrp] [--terrain-mode mesh|native] [--native-terrain] [--include-physics] [--script-recovery-mode none|recovered|stubs-for-missing|stubs-only] [--generate-stubs] [--il2cpp-dummy-dir <dir>] [--validate-ui-resolutions] [--verify-unity-editor] [--unity-editor-exe <path>] [--roundtrip-report <json>] [--no-ui] [--no-particles] [--no-timelines] [--no-prefab-variants] [--no-cameras-lights] [--no-manifest] [--ascii] [--combine-meshes] [--scale <float>] [--image-format png|webp|tga|jpeg|bmp] [--report <json>] [--format text|json] [--json]";

        public const string UnityRoundtripCommandName = "unity-roundtrip";

        public const string UnityRoundtripUsage =
            "unity-roundtrip <unity-project-dir> [--unity-editor-exe <path>] [--report <file.json>] [--require-editor] [--no-stub-compile-check] [--no-ui-validation] [--skip-auto-discovery] [--format text|json] [--json]";

        internal enum SceneTargetMode
        {
            Glb,
            Gltf,
            Fbx,
            UnityProject,
            Prefab,
            UnityPackage
        }

        private const int MaxFullSceneTextureExportWorkers = 12;

        internal static bool ShouldUseFullSceneUnityProjectTextureStreaming(SceneTargetMode mode, bool hasExplicitSelection)
        {
            return !hasExplicitSelection && (mode == SceneTargetMode.UnityProject || mode == SceneTargetMode.UnityPackage);
        }

        internal static int ComputeFullSceneTextureExportParallelism(int processorCount)
        {
            return Math.Clamp(Math.Max(1, processorCount), 1, MaxFullSceneTextureExportWorkers);
        }

        public static void PrintHelp(TextWriter stdout)
        {
            stdout.WriteLine("AssetStudio.CLI export-scene - Unified headless scene, prefab, UI/Particle, FBX, GLB, and UnityPackage exporter");
            stdout.WriteLine("Usage:");
            stdout.WriteLine($"  AssetStudio.CLI {Usage}");
            stdout.WriteLine();
            stdout.WriteLine("Modes (--mode / --target):");
            stdout.WriteLine("  glb               Export scene hierarchy via SceneGlbExporter (.glb + manifest) [default]");
            stdout.WriteLine("  gltf              Export scene hierarchy via SceneGlbExporter (.gltf + .bin + manifest)");
            stdout.WriteLine("  fbx               Export scene hierarchy via FbxSharpieExporter (.fbx)");
            stdout.WriteLine("  unity-project     Export openable Unity project (YAML .unity, meshes, materials, textures, UI Canvas, ParticleSystems)");
            stdout.WriteLine("  prefab            Export selected GameObject as Unity .prefab project (including UI Canvas & ParticleSystems)");
            stdout.WriteLine("  unitypackage      Export scene/prefab directly to .unitypackage (or pack an existing Unity project directory)");
            stdout.WriteLine();
            stdout.WriteLine("Selection & Options:");
            stdout.WriteLine("  --output, -o <path>            Destination directory or target file path (required)");
            stdout.WriteLine("  --scene-name <name>            Override exported scene/prefab name");
            stdout.WriteLine("  --file <name or path>          Restrict scene/selection to a matching serialized file");
            stdout.WriteLine("  --path-id <id>                 Select specific GameObject (or component owner) by PathID (repeatable)");
            stdout.WriteLine("  --filter, --name <substring>   Select GameObjects matching name substring (repeatable)");
            stdout.WriteLine("  --root <file> <id>             Explicit root GameObject reference (repeatable)");
            stdout.WriteLine("  --clip <file> <id>             AnimationClip to attach for GLB/glTF/FBX (repeatable)");
            stdout.WriteLine("  --material <file> <id>         Additional Material to embed/export (repeatable)");
            stdout.WriteLine("  --texture <file> <id>          Additional Texture2D to embed/export (repeatable)");
            stdout.WriteLine("  --dependency <file>            Additional serialized file dependency (repeatable)");
            stdout.WriteLine("  --additive-scene <file>        Additional chunk/additive scene file to export in the same Unity project (repeatable)");
            stdout.WriteLine("  --assemblies <Managed dir>     Managed assemblies directory for MonoBehaviour decoding");
            stdout.WriteLine("  --also-package [path]          Also build a .unitypackage alongside unity-project/prefab export");
            stdout.WriteLine("  --include-inactive             Include inactive GameObjects (default for unity-project/prefab)");
            stdout.WriteLine("  --active-only                  Exclude inactive GameObjects (default for glb/gltf when active roots exist)");
            stdout.WriteLine("  --lod lod0|all                 LOD filtering mode (default: lod0)");
            stdout.WriteLine("  --render-pipeline <mode>       Target Unity project material pipeline: builtin | auto | urp | hdrp (default: builtin)");
            stdout.WriteLine("  --terrain-mode mesh|native     Unity project terrain export mode: mesh (default) or native (.asset + .terrainlayer)");
            stdout.WriteLine("  --native-terrain               Shorthand for --terrain-mode native");
            stdout.WriteLine("  --include-physics              Export Rigidbody and Joint physics components in unity-project/prefab");
            stdout.WriteLine("  --script-recovery-mode <mode>  Script recovery mode: none | recovered | stubs-for-missing | stubs-only");
            stdout.WriteLine("  --generate-stubs               Generate compilable structural MonoBehaviour stubs for missing scripts");
            stdout.WriteLine("  --il2cpp-dummy-dir <dir>       IL2CPP DummyDll directory for structural MonoBehaviour field extraction");
            stdout.WriteLine("  --validate-ui-resolutions      Validate exported Canvas/TextMeshPro layouts across multi-resolution matrix");
            stdout.WriteLine("  --verify-unity-editor          Verify exported Unity project via Unity Editor batchmode or honest offline audit");
            stdout.WriteLine("  --unity-editor-exe <path>      Explicit Unity Editor binary path for --verify-unity-editor");
            stdout.WriteLine("  --roundtrip-report <file.json> Write UnityReconstructionIntegrityReport JSON after verification");
            stdout.WriteLine("  --no-ui                        Disable UI Canvas component export in unity-project/prefab");
            stdout.WriteLine("  --no-particles                 Disable ParticleSystem component export in unity-project/prefab");
            stdout.WriteLine("  --no-timelines                 Disable PlayableDirector and TimelineAsset export in unity-project/prefab");
            stdout.WriteLine("  --no-prefab-variants           Disable PrefabInstance and Prefab Variant reconstruction in unity-project/prefab");
            stdout.WriteLine("  --no-cameras-lights            Exclude Camera and Light components in glb/gltf");
            stdout.WriteLine("  --no-manifest                  Skip writing scene/project manifest JSON");
            stdout.WriteLine("  --ascii                        Write ASCII FBX instead of binary FBX (fbx mode)");
            stdout.WriteLine("  --combine-meshes               Combine meshes during FBX export");
            stdout.WriteLine("  --scale <float>                Scale factor for GLB/glTF/FBX (default: 1.0)");
            stdout.WriteLine("  --image-format <fmt>           png | webp | tga | jpeg | bmp (default: png)");
            stdout.WriteLine("  --report <file.json>           Write standardized ExportReport JSON file");
            stdout.WriteLine("  --format text|json | --json    Write pure ExportReport JSON to stdout (logs routed to stderr)");
            stdout.WriteLine("Exit codes: 0=completed, 1=error/failed, 2=invalid arguments, 3=partial failure, 130=cancelled.");
        }

        public static int Run(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            bool useDecompressionCache,
            CancellationToken cancellationToken)
        {
            var request = new SceneArguments();
            int parseResult = request.Parse(args, stderr);
            if (parseResult != CliRunner.ExitSuccess)
                return parseResult;

            return new SceneCommand(request, stdout, stderr, useDecompressionCache, cancellationToken).Execute();
        }

        private static int ExportExistingUnityProjectToPackage(
            string sourceDir,
            string outputPath,
            string? sceneNameOverride,
            string? reportPath,
            bool jsonStdout,
            Dictionary<string, string> reportOptions,
            Stopwatch sw,
            TextWriter stdout,
            TextWriter stderr,
            CancellationToken cancellationToken)
        {
            const string operation = "CliSceneExport:unitypackage";
            try
            {
                string defaultName = !string.IsNullOrWhiteSpace(sceneNameOverride)
                    ? UnityProjectExporterService.SanitizeFileName(sceneNameOverride, "Package")
                    : UnityProjectExporterService.SanitizeFileName(
                        Path.GetFileName(Path.GetFullPath(sourceDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)),
                        "Package");
                string resolvedPackage = ResolveTargetFilePath(outputPath, defaultName + ".unitypackage", ".unitypackage");

                var service = new UnityPackageExporterService();
                var pkgResult = service.ExportFromUnityProjectDirectory(new UnityPackageExportOptions
                {
                    SourceProjectOrAssetsDirectory = sourceDir,
                    OutputPackagePath = resolvedPackage,
                    IncludeScripts = true,
                    OverwriteExisting = true,
                    ThrowOnCancellation = true
                }, progress: null, ct: cancellationToken);

                sw.Stop();
                var report = pkgResult.Report ?? (pkgResult.Success
                    ? BuildSuccessReport(operation, sourceDir, resolvedPackage, sw.ElapsedMilliseconds, reportOptions, Math.Max(1, pkgResult.TotalEntriesPacked), new List<string>())
                    : CliExportAutomation.BuildFailureReport(
                        operation,
                        sourceDir,
                        resolvedPackage,
                        "UnityPackageExportFailed",
                        pkgResult.ErrorMessage ?? "Unity package export failed.",
                        sw.ElapsedMilliseconds,
                        reportOptions,
                        existingDiagnostics: pkgResult.Diagnostics));

                return CliExportAutomation.EmitExportReportAndExit(
                    CliExportAutomation.NormalizeReport(report, operation, Path.GetFullPath(sourceDir), resolvedPackage, reportOptions),
                    reportPath,
                    jsonStdout,
                    stdout,
                    stderr,
                    textSuccessLine: $"Exported Unity package to {resolvedPackage}",
                    emitDiagnosticSummaryToStderr: true);
            }
            catch (OperationCanceledException)
            {
                sw.Stop();
                var cancelled = CliExportAutomation.BuildCancelledReport(operation, sourceDir, outputPath, "Unity package export cancelled.", sw.ElapsedMilliseconds, options: reportOptions);
                return CliExportAutomation.EmitExportReportAndExit(cancelled, reportPath, jsonStdout, stdout, stderr);
            }
            catch (Exception ex)
            {
                sw.Stop();
                var failed = CliExportAutomation.BuildFailureReport(operation, sourceDir, outputPath, "UnityPackageExportError", ex.Message, sw.ElapsedMilliseconds, reportOptions);
                return CliExportAutomation.EmitExportReportAndExit(failed, reportPath, jsonStdout, stdout, stderr);
            }
        }

        private static bool IsExistingUnityProjectDirectory(string path)
        {
            try
            {
                string full = Path.GetFullPath(path);
                if (Directory.Exists(Path.Combine(full, "Assets")))
                {
                    return true;
                }

                string leaf = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                if (string.Equals(leaf, "Assets", StringComparison.OrdinalIgnoreCase)
                    && Directory.EnumerateFiles(full, "*.meta", SearchOption.AllDirectories).Any())
                {
                    return true;
                }
            }
            catch
            {
            }

            return false;
        }

        private static List<GameObject> ResolveTargetGameObjects(
            IReadOnlyList<SerializedFile> seedFiles,
            IReadOnlyList<(string File, long Id)> explicitRoots,
            IReadOnlyList<long> pathIds,
            IReadOnlyList<string> nameFilters,
            Func<string, long?, SerializedFile> findFile,
            HeadlessSceneResolverContext resolver,
            CancellationToken cancellationToken)
        {
            var results = new List<GameObject>();
            var seen = new HashSet<GameObject>();

            void AddGo(GameObject? go)
            {
                if (go != null && seen.Add(go))
                {
                    results.Add(go);
                }
            }

            if (explicitRoots.Count > 0)
            {
                foreach (var (file, id) in explicitRoots)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var sf = findFile(file, id);
                    var go = ResolveOwnerGameObject(sf, id, resolver)
                        ?? throw new InvalidDataException($"'{sf.fileName}' PathID {id} is not a GameObject or Component with a GameObject owner.");
                    AddGo(go);
                }
            }

            if (pathIds.Count > 0)
            {
                foreach (var id in pathIds)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var matchedFiles = seedFiles.Where(f => f.ObjectInfoDic.ContainsKey(id)).ToList();
                    if (matchedFiles.Count == 0)
                    {
                        throw new InvalidDataException($"PathID {id} was not found in the selected serialized file(s).");
                    }
                    if (matchedFiles.Count > 1)
                    {
                        throw new InvalidDataException($"PathID {id} matches multiple serialized files. Disambiguate using --file or --root <file> <id>.");
                    }

                    var go = ResolveOwnerGameObject(matchedFiles[0], id, resolver)
                        ?? throw new InvalidDataException($"'{matchedFiles[0].fileName}' PathID {id} is not a GameObject or Component with a GameObject owner.");
                    AddGo(go);
                }
            }

            if (explicitRoots.Count == 0 && pathIds.Count == 0)
            {
                foreach (var sf in seedFiles)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var obj in sf.SnapshotObjects())
                    {
                        if (obj is GameObject go)
                        {
                            if (nameFilters.Count == 0
                                || nameFilters.Any(f => !string.IsNullOrEmpty(go.m_Name) && go.m_Name.Contains(f, StringComparison.OrdinalIgnoreCase)))
                            {
                                AddGo(go);
                            }
                        }
                    }
                }
            }
            else if (nameFilters.Count > 0)
            {
                results = results
                    .Where(go => nameFilters.Any(f => !string.IsNullOrEmpty(go.m_Name) && go.m_Name.Contains(f, StringComparison.OrdinalIgnoreCase)))
                    .ToList();
            }

            return results;
        }

        private static GameObject? ResolveOwnerGameObject(SerializedFile sf, long pathId, HeadlessSceneResolverContext resolver)
        {
            var obj = resolver.MaterializeFromFile(sf, pathId);
            if (obj is GameObject go)
            {
                return go;
            }

            if (obj is Component comp && comp.m_GameObject != null && !comp.m_GameObject.IsNull)
            {
                if (comp.m_GameObject.TryGet(out var owner) && owner != null)
                {
                    return owner;
                }

                return resolver.ResolveObject(sf, comp.m_GameObject.m_FileID, comp.m_GameObject.m_PathID) as GameObject;
            }

            // Fallback for native components materialized as base AssetStudio.Object (e.g., Canvas, ParticleSystem).
            foreach (var candidate in sf.SnapshotObjects())
            {
                if (candidate is GameObject ownerGo && ownerGo.m_Components != null)
                {
                    for (int i = 0; i < ownerGo.m_Components.Length; i++)
                    {
                        var ptr = ownerGo.m_Components[i];
                        if (ptr != null && ptr.m_FileID == 0 && ptr.m_PathID == pathId)
                        {
                            return ownerGo;
                        }
                    }
                }
            }

            return null;
        }

        private static HashSet<ClassIDType> BuildRequiredObjectTypes(
            bool includeAnimations,
            bool includeCamerasAndLights,
            bool includeUnityProjectExtras,
            bool includeUi,
            bool includeParticles)
        {
            return SceneExportPlan.RequiredTypes(includeAnimations, includeCamerasAndLights,
                resolveStaticScriptSpawns: includeUnityProjectExtras, includeUnityProjectExtras,
                includeUi, includeParticles, preloadTextures: false);
        }

        private static int EmitEnrichedUnityProjectReportAndExit(
            ExportReport report,
            UnityProjectExportResult unityResult,
            string? reportPath,
            bool jsonStdout,
            TextWriter stdout,
            TextWriter stderr,
            string textSuccessLine)
        {
            var manifest = unityResult.Manifest;
            var stats = manifest?.Statistics;
            var additiveScenes = manifest?.AdditiveScenes ?? new List<UnityAdditiveSceneManifestEntry>();
            var prefabLineageNotes = manifest?.PrefabLineageNotes ?? new List<string>();
            var timelineExports = manifest?.TimelineExports ?? new List<UnityProjectTimelineExportEntry>();

            int terrains = stats?.Terrains ?? 0;
            int nativeTerrains = stats?.NativeTerrains ?? 0;
            int terrainLayers = stats?.TerrainLayers ?? 0;
            int prefabInstances = stats?.PrefabInstances ?? 0;
            int prefabVariants = stats?.PrefabVariants ?? 0;
            int playableDirectors = stats?.PlayableDirectors ?? 0;
            int timelineAssets = stats?.TimelineAssets ?? 0;
            int timelineTracks = stats?.TimelineTracks ?? 0;
            int timelineClips = stats?.TimelineClips ?? 0;

            var payload = new SceneExportReportPayload(report)
            {
                AdditiveScenes = additiveScenes,
                NativeTerrains = nativeTerrains,
                TerrainLayers = terrainLayers,
                Terrains = terrains,
                PrefabInstances = prefabInstances,
                PrefabVariants = prefabVariants,
                PrefabLineageNotes = prefabLineageNotes,
                PlayableDirectors = playableDirectors,
                TimelineAssets = timelineAssets,
                TimelineTracks = timelineTracks,
                TimelineClips = timelineClips,
                TimelineExports = timelineExports
            };

            string json = System.Text.Json.JsonSerializer.Serialize(payload, ExportReport.JsonOptions);

            if (!string.IsNullOrWhiteSpace(reportPath))
            {
                try
                {
                    var fullReportPath = Path.GetFullPath(reportPath);
                    var dir = Path.GetDirectoryName(fullReportPath);
                    if (!string.IsNullOrEmpty(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }
                    var tmpPath = fullReportPath + ".tmp." + Guid.NewGuid().ToString("N");
                    try
                    {
                        File.WriteAllText(tmpPath, json, new System.Text.UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
                        File.Move(tmpPath, fullReportPath, overwrite: true);
                    }
                    catch
                    {
                        try
                        {
                            if (File.Exists(tmpPath)) File.Delete(tmpPath);
                        }
                        catch
                        {
                        }
                        throw;
                    }
                }
                catch (Exception ex)
                {
                    stderr.WriteLine($"Error: failed to write export report '{reportPath}': {ex.Message}");
                }
            }

            CliExportAutomation.EmitDiagnosticMessagesToStderr(report, stderr);

            if (jsonStdout)
            {
                stdout.WriteLine(json);
            }
            else
            {
                switch (report.Status)
                {
                    case ExportOutcomeStatus.Completed:
                        stdout.WriteLine(textSuccessLine);
                        WriteReconstructionMetricsSummary(
                            stdout,
                            additiveScenes,
                            terrains,
                            nativeTerrains,
                            terrainLayers,
                            prefabInstances,
                            prefabVariants,
                            prefabLineageNotes,
                            playableDirectors,
                            timelineAssets,
                            timelineTracks,
                            timelineClips);
                        break;
                    case ExportOutcomeStatus.Partial:
                        stdout.WriteLine(report.FormatSummaryLine());
                        WriteReconstructionMetricsSummary(
                            stdout,
                            additiveScenes,
                            terrains,
                            nativeTerrains,
                            terrainLayers,
                            prefabInstances,
                            prefabVariants,
                            prefabLineageNotes,
                            playableDirectors,
                            timelineAssets,
                            timelineTracks,
                            timelineClips);
                        break;
                    case ExportOutcomeStatus.Cancelled:
                        stderr.WriteLine(report.FormatSummaryLine());
                        break;
                    default:
                        break;
                }
            }

            return CliExportAutomation.MapExportOutcomeToExitCode(report.Status);
        }

        private static void WriteReconstructionMetricsSummary(
            TextWriter stdout,
            IReadOnlyList<UnityAdditiveSceneManifestEntry> additiveScenes,
            int terrains,
            int nativeTerrains,
            int terrainLayers,
            int prefabInstances,
            int prefabVariants,
            IReadOnlyList<string> prefabLineageNotes,
            int playableDirectors,
            int timelineAssets,
            int timelineTracks,
            int timelineClips)
        {
            if (additiveScenes.Count > 0)
            {
                stdout.WriteLine($"  AdditiveScenes: {additiveScenes.Count} ({string.Join(", ", additiveScenes.Select(static s => s.AssetPath))})");
            }
            if (terrains > 0 || nativeTerrains > 0 || terrainLayers > 0)
            {
                stdout.WriteLine($"  Terrains: {terrains} (native={nativeTerrains}, layers={terrainLayers})");
            }
            if (prefabInstances > 0 || prefabVariants > 0)
            {
                stdout.WriteLine($"  Prefabs: instances={prefabInstances}, variants={prefabVariants}");
            }
            for (int i = 0; i < prefabLineageNotes.Count; i++)
            {
                if (!string.IsNullOrWhiteSpace(prefabLineageNotes[i]))
                {
                    stdout.WriteLine($"  PrefabLineage: {prefabLineageNotes[i]}");
                }
            }
            if (playableDirectors > 0 || timelineAssets > 0 || timelineTracks > 0 || timelineClips > 0)
            {
                stdout.WriteLine($"  Timelines: directors={playableDirectors}, assets={timelineAssets}, tracks={timelineTracks}, clips={timelineClips}");
            }
        }

        private sealed class SceneExportReportPayload : IExportReportSummary
        {
            private readonly IExportReportSummary _report;

            public SceneExportReportPayload(IExportReportSummary report)
            {
                _report = report ?? throw new ArgumentNullException(nameof(report));
            }

            public int SchemaVersion => _report.SchemaVersion;
            public string Operation => _report.Operation;
            public ExportOutcomeStatus Status => _report.Status;
            public string ExporterVersion => _report.ExporterVersion;
            public string CommitHash => _report.CommitHash;
            public string BuildChannel => _report.BuildChannel;
            public string TimestampUtc => _report.TimestampUtc;
            public long ElapsedMs => _report.ElapsedMs;
            public string InputPath => _report.InputPath;
            public string OutputDirectory => _report.OutputDirectory;
            public bool DryRun => _report.DryRun;
            public SortedDictionary<string, string> Options => _report.Options;
            public int ExportedCount => _report.ExportedCount;
            public int SkippedCount => _report.SkippedCount;
            public int PartialCount => _report.PartialCount;
            public int FailedCount => _report.FailedCount;
            public int CancelledCount => _report.CancelledCount;
            public List<string> MissingDependencies => _report.MissingDependencies;
            public List<ExportDiagnostic> Diagnostics => _report.Diagnostics;
            public List<UnityAdditiveSceneManifestEntry> AdditiveScenes { get; init; } = new();
            public int NativeTerrains { get; init; }
            public int TerrainLayers { get; init; }
            public int Terrains { get; init; }
            public int PrefabInstances { get; init; }
            public int PrefabVariants { get; init; }
            public List<string> PrefabLineageNotes { get; init; } = new();
            public int PlayableDirectors { get; init; }
            public int TimelineAssets { get; init; }
            public int TimelineTracks { get; init; }
            public int TimelineClips { get; init; }
            public List<UnityProjectTimelineExportEntry> TimelineExports { get; init; } = new();
        }

        private static List<ExportDiagnostic> BuildMissingDependencyDiagnostics(IReadOnlyList<string> missingDeps, string sceneName)
        {
            var list = new List<ExportDiagnostic>(missingDeps.Count);
            for (int i = 0; i < missingDeps.Count; i++)
            {
                var dep = missingDeps[i];
                list.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "MissingSceneDependency",
                    AssetType = "SerializedFile",
                    AssetName = dep,
                    SourceFile = dep,
                    Message = $"External dependency '{dep}' referenced by scene '{sceneName}' could not be loaded."
                });
            }
            return list;
        }

        private static ExportReport BuildSuccessReport(
            string operation,
            string inputPath,
            string outputDirectory,
            long elapsedMs,
            IReadOnlyDictionary<string, string> options,
            int exportedCount,
            IReadOnlyList<string> missingDependencies)
        {
            var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
            var diagnostics = BuildMissingDependencyDiagnostics(missingDependencies, Path.GetFileName(inputPath));
            var status = ExportReport.ComputeOutcomeStatus(
                exportedCount: Math.Max(1, exportedCount),
                skippedCount: 0,
                partialCount: diagnostics.Count,
                failedCount: 0);

            var sortedOptions = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var kvp in options)
            {
                sortedOptions[kvp.Key] = kvp.Value;
            }

            return new ExportReport
            {
                SchemaVersion = CliExportAutomation.CurrentExportReportSchemaVersion,
                Operation = operation,
                Status = status,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                ElapsedMs = elapsedMs,
                InputPath = Path.GetFullPath(inputPath),
                OutputDirectory = outputDirectory,
                Options = sortedOptions,
                ExportedCount = Math.Max(1, exportedCount),
                SkippedCount = 0,
                PartialCount = diagnostics.Count,
                FailedCount = 0,
                CancelledCount = 0,
                MissingDependencies = new List<string>(missingDependencies),
                Diagnostics = diagnostics
            };
        }

        private static string ResolveTargetFilePath(string outputOption, string defaultFileName, string requiredExtension)
        {
            string full = Path.GetFullPath(outputOption);
            if (full.EndsWith(requiredExtension, StringComparison.OrdinalIgnoreCase) && !Directory.Exists(full))
            {
                return full;
            }

            return Path.Combine(full, defaultFileName);
        }

        private static bool MatchesFileFilter(string serializedFileName, string? originalPath, string fileFilter) =>
            string.Equals(serializedFileName, fileFilter, StringComparison.OrdinalIgnoreCase)
            || string.Equals(originalPath, fileFilter, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

        private static bool TryParseMode(string raw, out SceneTargetMode mode)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "glb":
                case "scene-glb":
                    mode = SceneTargetMode.Glb;
                    return true;
                case "gltf":
                case "scene-gltf":
                    mode = SceneTargetMode.Gltf;
                    return true;
                case "fbx":
                case "scene-fbx":
                    mode = SceneTargetMode.Fbx;
                    return true;
                case "unity-project":
                case "unityproject":
                case "unity":
                    mode = SceneTargetMode.UnityProject;
                    return true;
                case "prefab":
                    mode = SceneTargetMode.Prefab;
                    return true;
                case "unitypackage":
                case "unity-package":
                case "package":
                    mode = SceneTargetMode.UnityPackage;
                    return true;
                default:
                    mode = SceneTargetMode.Glb;
                    return false;
            }
        }

        private static string FormatModeLabel(SceneTargetMode mode) => mode switch
        {
            SceneTargetMode.Glb => "glb",
            SceneTargetMode.Gltf => "gltf",
            SceneTargetMode.Fbx => "fbx",
            SceneTargetMode.UnityProject => "unity-project",
            SceneTargetMode.Prefab => "prefab",
            SceneTargetMode.UnityPackage => "unitypackage",
            _ => "glb"
        };

        private static bool TryParseImageFormat(string raw, out ImageFormat format)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "png": format = ImageFormat.Png; return true;
                case "webp": format = ImageFormat.Webp; return true;
                case "tga": format = ImageFormat.Tga; return true;
                case "jpeg":
                case "jpg": format = ImageFormat.Jpeg; return true;
                case "bmp": format = ImageFormat.Bmp; return true;
                default: format = ImageFormat.Png; return false;
            }
        }

        private static bool TryParseTerrainExportMode(string raw, out UnityTerrainExportMode mode)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "mesh":
                case "fbx":
                case "converted":
                case "converted-mesh":
                    mode = UnityTerrainExportMode.ConvertedMesh;
                    return true;
                case "native":
                case "terraindata":
                case "terrain-data":
                    mode = UnityTerrainExportMode.NativeTerrainData;
                    return true;
                default:
                    mode = UnityTerrainExportMode.ConvertedMesh;
                    return false;
            }
        }

        public static void PrintUnityRoundtripHelp(TextWriter stdout)
        {
            stdout.WriteLine("AssetStudio.CLI unity-roundtrip - Verify reconstructed Unity projects (Built-in, URP, HDRP) via Unity Editor batchmode or honest offline audit");
            stdout.WriteLine("Usage:");
            stdout.WriteLine($"  AssetStudio.CLI {UnityRoundtripUsage}");
            stdout.WriteLine();
            stdout.WriteLine("Options:");
            stdout.WriteLine("  --unity-editor-exe <path>      Explicit Unity Editor binary path");
            stdout.WriteLine("  --report <file.json>           Write UnityReconstructionIntegrityReport JSON to file");
            stdout.WriteLine("  --require-editor               Fail instead of running offline validation if Unity Editor is not installed");
            stdout.WriteLine("  --no-stub-compile-check        Skip dotnet compilation check for exported C# scripts/stubs");
            stdout.WriteLine("  --no-ui-validation             Skip multi-resolution Canvas/TextMeshPro layout validation");
            stdout.WriteLine("  --skip-auto-discovery          Do not auto-discover Unity Editor installations");
            stdout.WriteLine("  --format text|json | --json    Write pure UnityReconstructionIntegrityReport JSON to stdout");
            stdout.WriteLine("Exit codes: 0=passed, 1=failed/error, 2=invalid arguments, 130=cancelled.");
        }

        public static int RunUnityRoundtrip(
            string[] args,
            TextWriter stdout,
            TextWriter stderr,
            CancellationToken cancellationToken)
        {
            string? projectDir = null;
            string? unityEditorExe = null;
            string? reportPath = null;
            bool requireEditor = false;
            bool validateStubCompile = true;
            bool validateUi = true;
            bool skipAutoDiscovery = false;
            bool jsonStdout = false;

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (string.Equals(arg, "--unity-editor-exe", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out unityEditorExe) || string.IsNullOrWhiteSpace(unityEditorExe))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--report", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out reportPath) || string.IsNullOrWhiteSpace(reportPath))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                }
                else if (string.Equals(arg, "--require-editor", StringComparison.Ordinal))
                {
                    requireEditor = true;
                }
                else if (string.Equals(arg, "--no-stub-compile-check", StringComparison.Ordinal))
                {
                    validateStubCompile = false;
                }
                else if (string.Equals(arg, "--no-ui-validation", StringComparison.Ordinal))
                {
                    validateUi = false;
                }
                else if (string.Equals(arg, "--skip-auto-discovery", StringComparison.Ordinal))
                {
                    skipAutoDiscovery = true;
                }
                else if (string.Equals(arg, "--json", StringComparison.Ordinal))
                {
                    jsonStdout = true;
                }
                else if (string.Equals(arg, "--format", StringComparison.Ordinal))
                {
                    if (!CliRunner.TryReadOptionValue(args, ref i, arg, stderr, out string? rawFmt))
                    {
                        return CliRunner.ExitInvalidArguments;
                    }
                    if (string.Equals(rawFmt, "json", StringComparison.OrdinalIgnoreCase))
                    {
                        jsonStdout = true;
                    }
                    else if (string.Equals(rawFmt, "text", StringComparison.OrdinalIgnoreCase))
                    {
                        jsonStdout = false;
                    }
                    else
                    {
                        return CliRunner.InvalidArg(stderr, $"Unsupported --format '{rawFmt}'. Supported: text, json.");
                    }
                }
                else if (arg.StartsWith('-'))
                {
                    return CliRunner.InvalidArg(stderr, $"Unknown option '{arg}' for '{UnityRoundtripCommandName}'.");
                }
                else if (projectDir == null)
                {
                    projectDir = arg;
                }
                else
                {
                    return CliRunner.InvalidArg(stderr, $"Unexpected positional argument '{arg}' for '{UnityRoundtripCommandName}'.");
                }
            }

            if (string.IsNullOrWhiteSpace(projectDir))
            {
                return CliRunner.InvalidArg(stderr, $"Missing required <unity-project-dir> argument for '{UnityRoundtripCommandName}'.");
            }

            if (!Directory.Exists(projectDir))
            {
                stderr.WriteLine($"Error: Unity project directory does not exist: '{projectDir}'.");
                return CliRunner.ExitRuntimeError;
            }

            try
            {
                cancellationToken.ThrowIfCancellationRequested();
                var service = new UnityEditorRoundtripAutomationService();
                var integrityReport = service.RunRoundtripVerification(
                    new UnityEditorRoundtripOptions
                    {
                        ProjectDirectory = projectDir,
                        ExplicitUnityEditorPath = unityEditorExe,
                        ReportOutputPath = reportPath,
                        AllowOfflineValidationWhenEditorUnavailable = !requireEditor,
                        ValidateCSharpStubCompilation = validateStubCompile,
                        ValidateMultiResolutionUi = validateUi,
                        SkipAutoDiscovery = skipAutoDiscovery
                    },
                    cancellationToken);

                if (jsonStdout)
                {
                    stdout.WriteLine(integrityReport.ToJson());
                }
                else
                {
                    stdout.WriteLine(integrityReport.SummaryMessage);
                    if (integrityReport.LossRegister.Count > 0)
                    {
                        foreach (var loss in integrityReport.LossRegister)
                        {
                            stdout.WriteLine($"  [{loss.LossCategory}/{loss.Severity}] {loss.Code}: {loss.Message} ({loss.AssetPath})");
                        }
                    }
                }

                return integrityReport.Passed ? CliRunner.ExitSuccess : CliRunner.ExitRuntimeError;
            }
            catch (OperationCanceledException)
            {
                stderr.WriteLine("Unity roundtrip verification cancelled.");
                return CliRunner.ExitCancelled;
            }
            catch (Exception ex)
            {
                stderr.WriteLine($"Error verifying Unity project '{projectDir}': {ex.Message}");
                return CliRunner.ExitRuntimeError;
            }
        }

        private static bool TryParseScriptRecoveryMode(string raw, out UnityProjectScriptRecoveryMode mode)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "none":
                case "off":
                    mode = UnityProjectScriptRecoveryMode.None;
                    return true;
                case "recovered":
                case "recovered-only":
                case "recoveredonly":
                    mode = UnityProjectScriptRecoveryMode.RecoveredOnly;
                    return true;
                case "stubs-for-missing":
                case "stubsformissing":
                case "missing-stubs":
                    mode = UnityProjectScriptRecoveryMode.StubsForMissing;
                    return true;
                case "stubs-only":
                case "stubsonly":
                case "stubs":
                    mode = UnityProjectScriptRecoveryMode.StubsOnly;
                    return true;
                default:
                    mode = UnityProjectScriptRecoveryMode.None;
                    return false;
            }
        }

        private static bool TryParseRenderPipelineMode(string raw, out UnityProjectRenderPipelineMode mode)
        {
            switch (raw.Trim().ToLowerInvariant())
            {
                case "builtin":
                case "built-in":
                case "standard":
                    mode = UnityProjectRenderPipelineMode.BuiltIn;
                    return true;
                case "auto":
                    mode = UnityProjectRenderPipelineMode.Auto;
                    return true;
                case "urp":
                case "universal":
                    mode = UnityProjectRenderPipelineMode.Urp;
                    return true;
                case "hdrp":
                case "hd":
                case "high-definition":
                    mode = UnityProjectRenderPipelineMode.Hdrp;
                    return true;
                default:
                    mode = UnityProjectRenderPipelineMode.BuiltIn;
                    return false;
            }
        }

        private static string? ResolveSourcePathFromProjectIndex(AssetsManager manager, string serializedFileName) =>
            ResolveSourcePathFromProjectIndex(manager, serializedFileName, sourcePath: null, externalPath: null);

        private static string? ResolveSourcePathFromProjectIndex(
            AssetsManager manager,
            string serializedFileName,
            string? sourcePath,
            string? externalPath)
        {
            if (string.IsNullOrWhiteSpace(serializedFileName))
            {
                return null;
            }

            var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            string? match = null;
            foreach (var candidate in BuildExternalLookupCandidates(serializedFileName))
            {
                foreach (var handle in manager.ProjectIndex.GetHandlesForFile(candidate))
                {
                    var path = handle?.OriginalPath;
                    if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
                        continue;
                    if (sourcePath != null && !UnityPlayerScope.MatchesReference(sourcePath, externalPath, path))
                        continue;
                    if (match != null && !string.Equals(match, path, pathComparison))
                        return null;
                    match = path;
                }
            }

            return match;
        }

        private static List<string> BuildExternalLookupCandidates(string rawName)
        {
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var list = new List<string>(4);

            void Add(string? value)
            {
                if (!string.IsNullOrWhiteSpace(value) && seen.Add(value))
                {
                    list.Add(value);
                }
            }

            var trimmed = rawName.Trim();
            Add(trimmed);

            var leaf = SceneGlbExporter.NormalizeExternalLeafName(trimmed);
            Add(leaf);

            if (leaf.StartsWith("cab-", StringComparison.OrdinalIgnoreCase)
                && !leaf.StartsWith("CAB-", StringComparison.Ordinal))
            {
                Add("CAB-" + leaf[4..]);
            }

            return list;
        }

        private static bool IsUnityBuiltInVirtualResource(string? rawName)
        {
            if (string.IsNullOrWhiteSpace(rawName))
            {
                return false;
            }

            var leaf = SceneGlbExporter.NormalizeExternalLeafName(rawName.Trim());
            return SceneDependencyDiskPathCache.IsBuiltInUnityVirtualResourceName(leaf);
        }

        /// <summary>
        /// Headless on-demand object/mesh/material/texture resolver matching GUI export behavior
        /// for SceneGlbExporter, UnityProjectExporterService (including UI Canvas &amp; ParticleSystems),
        /// and ModelConverter. Reuses one pooled cloned <see cref="FileReader"/> per touched
        /// <see cref="SerializedFile"/> during resolution and disposes all pooled readers in
        /// <see cref="ReleasePooledReaders"/> / <see cref="Clear"/> / <see cref="Dispose"/>.
        /// </summary>
        internal sealed class HeadlessSceneResolverContext : IDisposable
        {
            private sealed class PooledReaderEntry : IDisposable
            {
                public readonly object SyncRoot = new();
                public FileReader? Reader;

                public void Dispose()
                {
                    lock (SyncRoot)
                    {
                        Reader?.Dispose();
                        Reader = null;
                    }
                }
            }

            private readonly AssetsManager _manager;
            private readonly object _cacheLock = new();
            private readonly object _readerPoolLock = new();
            private readonly Dictionary<string, Mesh?> _meshCache = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Material?> _materialCache = new(StringComparer.Ordinal);
            private readonly Dictionary<string, Texture2D?> _textureCache = new(StringComparer.Ordinal);
            private readonly Dictionary<(SerializedFile SourceFile, int FileId, long PathId), Object?> _objectCache = new();
            private readonly Dictionary<SerializedFile, PooledReaderEntry> _sharedFileReaders = new(ReferenceEqualityComparer.Instance);

            public HeadlessSceneResolverContext(AssetsManager manager)
            {
                _manager = manager;
            }

            internal int ActivePooledReaderCount
            {
                get
                {
                    lock (_readerPoolLock)
                    {
                        return _sharedFileReaders.Count;
                    }
                }
            }

            public void ReleasePooledReaders()
            {
                List<PooledReaderEntry>? toDispose = null;
                lock (_readerPoolLock)
                {
                    if (_sharedFileReaders.Count > 0)
                    {
                        toDispose = new List<PooledReaderEntry>(_sharedFileReaders.Values);
                        _sharedFileReaders.Clear();
                    }
                }

                if (toDispose != null)
                {
                    for (int i = 0; i < toDispose.Count; i++)
                    {
                        toDispose[i].Dispose();
                    }
                }
            }

            public void Clear()
            {
                lock (_cacheLock)
                {
                    _meshCache.Clear();
                    _materialCache.Clear();
                    _textureCache.Clear();
                    _objectCache.Clear();
                }

                ReleasePooledReaders();
            }

            public void Dispose()
            {
                Clear();
            }

            public Object? ResolveObject(SerializedFile sourceFile, int fileId, long pathId)
            {
                if (sourceFile == null || pathId == 0 || fileId < 0)
                {
                    return null;
                }

                var cacheKey = (sourceFile, fileId, pathId);
                lock (_cacheLock)
                {
                    if (_objectCache.TryGetValue(cacheKey, out var cached))
                    {
                        return cached;
                    }
                }

                Object? resolved = null;
                if (fileId == 0)
                {
                    resolved = MaterializeFromFile(sourceFile, pathId);
                }
                else
                {
                    bool skipBuiltIn = false;
                    if (sourceFile.m_Externals != null && fileId - 1 < sourceFile.m_Externals.Count)
                    {
                        var ext = sourceFile.m_Externals[fileId - 1];
                        if (ext != null)
                        {
                            if (IsUnityBuiltInVirtualResource(ext.fileName) || IsUnityBuiltInVirtualResource(ext.pathName))
                            {
                                skipBuiltIn = true;
                            }
                            else if (TryFindScopedSerializedFile(sourceFile, ext, out var foundSf) && foundSf != null)
                            {
                                resolved = MaterializeFromFile(foundSf, pathId);
                            }
                        }
                    }

                    if (resolved == null && !skipBuiltIn)
                    {
                        resolved = TryResolveExternalObject<Object>(sourceFile, fileId, pathId, expectedType: null, directFile: null);
                    }
                }

                lock (_cacheLock)
                {
                    _objectCache[cacheKey] = resolved;
                }
                return resolved;
            }

            public Mesh? ResolveMesh(Renderer renderer)
            {
                if (renderer == null)
                {
                    return null;
                }

                PPtr<Mesh>? meshPtr = null;
                Object? meshOwner = null;
                if (renderer is SkinnedMeshRenderer smr)
                {
                    meshPtr = smr.m_Mesh;
                    meshOwner = smr;
                }
                else if (renderer.m_GameObject != null
                    && !renderer.m_GameObject.IsNull
                    && renderer.m_GameObject.TryGet(out var go)
                    && go != null)
                {
                    if (go.m_MeshFilter == null)
                    {
                        SceneGlbExporter.EnsureGameObjectComponentsLinked(go);
                    }

                    if (go.m_MeshFilter != null)
                    {
                        meshPtr = go.m_MeshFilter.m_Mesh;
                        meshOwner = go.m_MeshFilter;
                    }
                }

                if (meshPtr == null || meshPtr.IsNull || meshOwner == null)
                {
                    return null;
                }

                var cacheKey = $"{meshOwner.assetsFile?.fileName ?? string.Empty}|{meshPtr.m_FileID}|{meshPtr.m_PathID}";
                lock (_cacheLock)
                {
                    if (_meshCache.TryGetValue(cacheKey, out var cached))
                    {
                        return cached;
                    }
                }

                Mesh? resolved = null;
                if (!meshPtr.TryGet(out resolved))
                {
                    meshPtr.TryGetAssetsFile(out var directFile);
                    resolved = TryResolveExternalObject<Mesh>(meshOwner.assetsFile, meshPtr.m_FileID, meshPtr.m_PathID, ClassIDType.Mesh, directFile);
                }

                lock (_cacheLock)
                {
                    _meshCache[cacheKey] = resolved;
                }
                return resolved;
            }

            public Material? ResolveMaterial(Renderer renderer, Mesh mesh, int slotIndex)
            {
                if (renderer?.m_Materials == null || renderer.m_Materials.Length == 0 || slotIndex < 0)
                {
                    return null;
                }

                Material? TryResolveSlot(int idx)
                {
                    if (idx < 0 || idx >= renderer.m_Materials.Length)
                    {
                        return null;
                    }

                    var matPtr = renderer.m_Materials[idx];
                    if (matPtr == null || matPtr.IsNull)
                    {
                        return null;
                    }

                    var cacheKey = $"{renderer.assetsFile?.fileName ?? string.Empty}|{matPtr.m_FileID}|{matPtr.m_PathID}";
                    lock (_cacheLock)
                    {
                        if (_materialCache.TryGetValue(cacheKey, out var cached))
                        {
                            return cached;
                        }
                    }

                    Material? resolved = null;
                    if (!matPtr.TryGet(out resolved))
                    {
                        matPtr.TryGetAssetsFile(out var directFile);
                        resolved = TryResolveExternalObject<Material>(renderer.assetsFile, matPtr.m_FileID, matPtr.m_PathID, ClassIDType.Material, directFile);
                    }

                    lock (_cacheLock)
                    {
                        _materialCache[cacheKey] = resolved;
                    }
                    return resolved;
                }

                var material = TryResolveSlot(slotIndex);
                if (material == null && renderer.m_StaticBatchInfo?.subMeshCount > 0)
                {
                    material = TryResolveSlot(slotIndex + renderer.m_StaticBatchInfo.firstSubMesh);
                }
                if (material == null && slotIndex >= renderer.m_Materials.Length)
                {
                    material = TryResolveSlot(renderer.m_Materials.Length - 1);
                }

                return material;
            }

            public Texture2D? ResolveTexture(Material material, string propertyName, PPtr<Texture>? texPtr)
            {
                if (material == null || texPtr == null || texPtr.IsNull)
                {
                    return null;
                }

                var cacheKey = $"{material.assetsFile?.fileName ?? string.Empty}|{texPtr.m_FileID}|{texPtr.m_PathID}";
                lock (_cacheLock)
                {
                    if (_textureCache.TryGetValue(cacheKey, out var cached))
                    {
                        return cached;
                    }
                }

                Texture2D? resolved = null;
                if (texPtr.TryGetAssetsFile(out var directFile) && directFile != null)
                {
                    if (directFile.TryGetObject(texPtr.m_PathID, out var existingObj))
                    {
                        resolved = existingObj as Texture2D;
                    }
                    else
                    {
                        resolved = MaterializeFromFile(directFile, texPtr.m_PathID) as Texture2D;
                    }
                }

                if (resolved == null)
                {
                    if (texPtr.TryGet(out var directTex))
                    {
                        resolved = directTex as Texture2D;
                    }
                    else
                    {
                        resolved = TryResolveExternalObject<Texture2D>(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, ClassIDType.Texture2D, directFile);
                    }
                }

                lock (_cacheLock)
                {
                    _textureCache[cacheKey] = resolved;
                }
                return resolved;
            }

            private PooledReaderEntry? GetOrCreatePooledReader(SerializedFile file)
            {
                if (file.reader == null)
                {
                    return null;
                }

                lock (_readerPoolLock)
                {
                    if (_sharedFileReaders.TryGetValue(file, out var existing))
                    {
                        return existing;
                    }

                    var entry = new PooledReaderEntry
                    {
                        Reader = file.reader.Clone()
                    };
                    _sharedFileReaders[file] = entry;
                    return entry;
                }
            }

            public Object? MaterializeFromFile(SerializedFile file, long pathId)
            {
                if (file == null || pathId == 0)
                {
                    return null;
                }

                if (file.TryGetObject(pathId, out var loaded) && loaded != null)
                {
                    return loaded;
                }

                var handle = _manager.ProjectIndex.GetHandle(file, pathId);
                if (handle?.RealObject != null)
                {
                    return handle.RealObject;
                }

                ObjectInfo? info = null;
                bool hasObjectInfo = file.ObjectInfoDic != null
                    && file.ObjectInfoDic.TryGetValue(pathId, out info)
                    && info != null;
                if (handle == null && !hasObjectInfo)
                {
                    return null;
                }

                if (file.reader == null)
                {
                    return null;
                }

                PooledReaderEntry? readerEntry;
                try
                {
                    readerEntry = GetOrCreatePooledReader(file);
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Headless scene resolver failed to open reader for '{file.fileName}': {ex.Message}");
                    return null;
                }

                if (readerEntry == null)
                {
                    return null;
                }

                lock (readerEntry.SyncRoot)
                {
                    if (file.TryGetObject(pathId, out loaded) && loaded != null)
                    {
                        return loaded;
                    }

                    if (readerEntry.Reader == null)
                    {
                        if (file.reader == null)
                        {
                            return null;
                        }
                        readerEntry.Reader = file.reader.Clone();
                    }

                    if (handle != null)
                    {
                        var resolved = _manager.ResolveHandle(handle, readerEntry.Reader);
                        if (resolved != null)
                        {
                            return resolved;
                        }
                    }

                    if (hasObjectInfo)
                    {
                        try
                        {
                            var objReader = new ObjectReader(readerEntry.Reader, file, info!);
                            var created = AssetsManager.CreateObjectFromReader(objReader);
                            created.DetachTemporaryReader();
                            file.AddObject(created);
                            if (handle != null)
                            {
                                handle.RealObject = created;
                                if (_manager.LazyLoading)
                                {
                                    _manager.LruCache.RecordAccess(handle);
                                }
                            }
                            return created;
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Headless scene resolver failed to materialize PathID={pathId} from '{file.fileName}': {ex.Message}");
                        }
                    }
                }

                return null;
            }

            private bool TryFindScopedSerializedFile(SerializedFile ownerFile, FileIdentifier ext, out SerializedFile? result)
            {
                result = null;
                var standalone = ownerFile.GetStandaloneExternalPath(ext);
                if (standalone != null)
                {
                    return _manager.TryFindSerializedFile(ext.fileName, standalone, out result) && result != null;
                }

                if (!string.IsNullOrWhiteSpace(ext.pathName)
                    && Path.IsPathFullyQualified(ext.pathName)
                    && _manager.TryFindSerializedFile(ext.fileName, ext.pathName, out result)
                    && result != null)
                {
                    return true;
                }

                var extLeaf = SceneGlbExporter.NormalizeExternalLeafName(
                    !string.IsNullOrWhiteSpace(ext.fileName) ? ext.fileName : ext.pathName);
                var altLeaf = SceneGlbExporter.NormalizeExternalLeafName(ext.pathName);
                return TryFindUniqueLoadedFileForReference(ownerFile.originalPath, ext.pathName, extLeaf, altLeaf, out result);
            }

            private bool TryFindUniqueLoadedFileForReference(
                string? sourcePath,
                string? externalPath,
                string leaf,
                string? altLeaf,
                out SerializedFile? result)
            {
                result = null;
                var snapshot = _manager.SnapshotAssetsFiles();
                for (int i = 0; i < snapshot.Length; i++)
                {
                    var candidate = snapshot[i];
                    if (candidate == null)
                        continue;

                    bool nameMatch = (!string.IsNullOrEmpty(leaf)
                            && string.Equals(SceneGlbExporter.NormalizeExternalLeafName(candidate.fileName), leaf, StringComparison.OrdinalIgnoreCase))
                        || (!string.IsNullOrEmpty(altLeaf)
                            && string.Equals(SceneGlbExporter.NormalizeExternalLeafName(candidate.fileName), altLeaf, StringComparison.OrdinalIgnoreCase));
                    if (!nameMatch || !UnityPlayerScope.MatchesReference(sourcePath, externalPath, candidate.originalPath))
                        continue;

                    if (result != null && !ReferenceEquals(result, candidate))
                    {
                        result = null;
                        return false;
                    }
                    result = candidate;
                }

                return result != null;
            }

            private T? TryResolveExternalObject<T>(
                SerializedFile? ownerFile,
                int fileId,
                long pathId,
                ClassIDType? expectedType,
                SerializedFile? directFile) where T : Object
            {
                if (pathId == 0)
                {
                    return null;
                }

                if (directFile != null && MaterializeFromFile(directFile, pathId) is T fromDirect)
                {
                    return fromDirect;
                }

                if (ownerFile == null)
                {
                    return null;
                }

                var candidateNames = new List<string>();
                var seenNames = new HashSet<string>(StringComparer.Ordinal);
                string? extPathName = null;
                void AddCandidates(string? raw)
                {
                    if (string.IsNullOrWhiteSpace(raw) || IsUnityBuiltInVirtualResource(raw))
                    {
                        return;
                    }

                    foreach (var c in BuildExternalLookupCandidates(raw))
                    {
                        if (seenNames.Add(c))
                        {
                            candidateNames.Add(c);
                        }
                    }
                }

                if (fileId == 0)
                {
                    return MaterializeFromFile(ownerFile, pathId) as T;
                }
                else if (fileId > 0 && ownerFile.m_Externals != null && fileId - 1 < ownerFile.m_Externals.Count)
                {
                    var ext = ownerFile.m_Externals[fileId - 1];
                    if (ext != null)
                    {
                        extPathName = ext.pathName;
                        if (IsUnityBuiltInVirtualResource(ext.fileName) || IsUnityBuiltInVirtualResource(ext.pathName))
                        {
                            return null;
                        }

                        if (TryFindScopedSerializedFile(ownerFile, ext, out var foundSf) && foundSf != null)
                        {
                            if (MaterializeFromFile(foundSf, pathId) is T fromFound)
                            {
                                return fromFound;
                            }
                            // foundSf was already checked via O(1) ObjectsDic/ProjectIndex/ObjectInfoDic.
                            return null;
                        }

                        AddCandidates(ext.fileName);
                        AddCandidates(ext.pathName);
                    }
                }

                for (int i = 0; i < candidateNames.Count; i++)
                {
                    var candidate = candidateNames[i];
                    if (TryFindUniqueLoadedFileForReference(ownerFile.originalPath, extPathName, candidate, null, out var loadedSf) && loadedSf != null)
                    {
                        if (MaterializeFromFile(loadedSf, pathId) is T fromLoaded)
                        {
                            return fromLoaded;
                        }
                        continue;
                    }

                    foreach (var handle in _manager.ProjectIndex.GetHandlesForFile(candidate))
                    {
                        if (handle == null || handle.PathID != pathId)
                        {
                            continue;
                        }
                        if (!UnityPlayerScope.MatchesReference(ownerFile.originalPath, extPathName, handle.OriginalPath))
                        {
                            continue;
                        }
                        if (expectedType.HasValue && handle.Type != expectedType.Value)
                        {
                            continue;
                        }

                        if (handle.RealObject is T existing)
                        {
                            return existing;
                        }

                        if (handle.SourceFile != null
                            && UnityPlayerScope.MatchesReference(ownerFile.originalPath, extPathName, handle.SourceFile.originalPath)
                            && MaterializeFromFile(handle.SourceFile, handle.PathID) is T resolved)
                        {
                            return resolved;
                        }
                    }
                }

                return null;
            }
        }
    }
}
