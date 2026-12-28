#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Analysis;
using AssetStudio.BatchExport;
using AssetStudio.Storage;

namespace AssetStudio.CLI
{
    internal static partial class CliSceneExport
    {
        private sealed record SceneOutput(ExportReport Report, string Message, UnityProjectExportResult? Project = null);

        private sealed class SceneCommand(SceneArguments request, TextWriter stdout, TextWriter stderr,
            bool useDecompressionCache, CancellationToken cancellationToken)
        {
            private readonly string operation = $"CliSceneExport:{FormatModeLabel(request.Mode)}";
            private readonly Dictionary<string, string> reportOptions = request.BuildReportOptions();
            private readonly Stopwatch sw = new();

            internal int Execute()
            {
                sw.Start();
                if (!File.Exists(request.InputPath) && !Directory.Exists(request.InputPath))
                {
                    var missingReport = CliExportAutomation.BuildFailureReport(
                        operation,
                        request.InputPath,
                        request.OutputPath,
                        "InputNotFound",
                        $"Input path does not exist: '{request.InputPath}'.",
                        sw.ElapsedMilliseconds,
                        reportOptions);
                    return CliExportAutomation.EmitExportReportAndExit(missingReport, request.ReportPath, request.JsonStdout, stdout, stderr);
                }

                // Direct Unity project directory -> .unitypackage request.Mode via shared UnityPackageExporterService.
                if (request.Mode == SceneTargetMode.UnityPackage
                    && Directory.Exists(request.InputPath)
                    && IsExistingUnityProjectDirectory(request.InputPath)
                    && request.PathIds.Count == 0
                    && request.ExplicitRoots.Count == 0
                    && request.NameFilters.Count == 0
                    && string.IsNullOrWhiteSpace(request.FileFilter))
                {
                    return ExportExistingUnityProjectToPackage(
                        request.InputPath,
                        request.OutputPath,
                        request.SceneNameOverride,
                        request.ReportPath,
                        request.JsonStdout,
                        reportOptions,
                        sw,
                        stdout,
                        stderr,
                        cancellationToken);
                }
                try
                {
                    return ExportInput();
                }
                catch (OperationCanceledException)
                {
                    sw.Stop();
                    var cancelledReport = CliExportAutomation.BuildCancelledReport(
                        operation,
                        request.InputPath,
                        request.OutputPath,
                        "Scene export cancelled.",
                        sw.ElapsedMilliseconds,
                        options: reportOptions);
                    return CliExportAutomation.EmitExportReportAndExit(cancelledReport, request.ReportPath, request.JsonStdout, stdout, stderr);
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    var failReport = CliExportAutomation.BuildFailureReport(
                        operation,
                        request.InputPath,
                        request.OutputPath,
                        "SceneExportError",
                        ex.Message,
                        sw.ElapsedMilliseconds,
                        reportOptions);
                    return CliExportAutomation.EmitExportReportAndExit(failReport, request.ReportPath, request.JsonStdout, stdout, stderr);
                }
            }

            private int ExportInput()
            {
                cancellationToken.ThrowIfCancellationRequested();

                using var manager = CliRunner.CreateHeadlessAssetsManager(useDecompressionCache, request.InputPath, stderr, lazyLoading: true);
                var inputs = new SceneInputPreparation(manager, request, cancellationToken);
                inputs.Load();

                int loadedFileCount;
                lock (manager.loadLock)
                {
                    loadedFileCount = manager.assetsFileList.Count;
                }
                if (loadedFileCount == 0)
                {
                    var emptyReport = CliExportAutomation.BuildFailureReport(
                        operation,
                        request.InputPath,
                        request.OutputPath,
                        "NoSerializedFiles",
                        $"No readable Unity serialized files were found in '{request.InputPath}'.",
                        sw.ElapsedMilliseconds,
                        reportOptions);
                    return CliExportAutomation.EmitExportReportAndExit(emptyReport, request.ReportPath, request.JsonStdout, stdout, stderr);
                }

                using var lruSuspension = manager.LruCache.SuspendEviction();
                using var resolverContext = new HeadlessSceneResolverContext(manager);
                var scene = inputs.Prepare(resolverContext);

                AssemblyLoader? assemblyLoader = null;
                try
                {
                    if (!string.IsNullOrWhiteSpace(request.AssembliesDir))
                    {
                        if (!Directory.Exists(request.AssembliesDir))
                        {
                            throw new DirectoryNotFoundException($"Assemblies directory does not exist: '{request.AssembliesDir}'.");
                        }
                        assemblyLoader = new AssemblyLoader();
                        assemblyLoader.Load(request.AssembliesDir);
                    }

                    using var textureResolverScope = ModelConverter.PushTextureResolver(resolverContext.ResolveTexture);
                    var plan = scene.CreatePlan(request);
                    var output = request.Mode switch
                    {
                        SceneTargetMode.Glb or SceneTargetMode.Gltf => WriteGltf(scene, plan, resolverContext),
                        SceneTargetMode.Fbx => WriteFbx(scene, plan, resolverContext),
                        SceneTargetMode.UnityProject or SceneTargetMode.Prefab or SceneTargetMode.UnityPackage =>
                            WriteUnity(scene, plan, resolverContext, assemblyLoader),
                        _ => throw new InvalidDataException($"Unsupported mode '{request.Mode}'.")
                    };
                    return Emit(output);
                }
                finally
                {
                    assemblyLoader?.Clear();
                    resolverContext.Clear();
                    SkiaGraphicsLifecycle.PurgeAllCachesIfUsed();
                }
            }

            private int Emit(SceneOutput output)
            {
                var (report, successTextLine, unityExportResult) = output;
                sw.Stop();
                var normalized = CliExportAutomation.NormalizeReport(
                    report,
                    fallbackOperation: operation,
                    fallbackInputPath: Path.GetFullPath(request.InputPath),
                    fallbackOutputDir: CliExportAutomation.SafeFullPath(request.OutputPath),
                    extraOptions: reportOptions);

                if (unityExportResult != null)
                {
                    return EmitEnrichedUnityProjectReportAndExit(
                        normalized,
                        unityExportResult,
                        request.ReportPath,
                        request.JsonStdout,
                        stdout,
                        stderr,
                        successTextLine);
                }

                return CliExportAutomation.EmitExportReportAndExit(
                    normalized,
                    request.ReportPath,
                    request.JsonStdout,
                    stdout,
                    stderr,
                    textSuccessLine: successTextLine,
                    emitDiagnosticSummaryToStderr: true);
            }

            private string PrepareModelPath(PreparedScene scene, string extension)
            {
                string path = ResolveTargetFilePath(request.OutputPath, scene.SafeName + extension, extension);
                string? parent = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(parent))
                    Directory.CreateDirectory(parent);
                return path;
            }

            private SceneOutput WriteGltf(PreparedScene scene, SceneExportPlan plan, HeadlessSceneResolverContext resolverContext)
            {
                bool isBinary = request.Mode == SceneTargetMode.Glb;
                string resolvedFile = PrepareModelPath(scene, isBinary ? ".glb" : ".gltf");
                var glbOptions = new SceneGlbExportOptions(plan, isBinary)
                {
                    OutputPath = resolvedFile,
                    IncludeAnimations = scene.Clips.Length > 0,
                    SelectedClips = scene.Clips,
                    ScaleFactor = request.ScaleFactor,
                    ImageFormat = request.ImageFormat,
                    SceneSerializedFiles = scene.Closure.AllLoadedFiles,
                    OnConversionCompleted = resolverContext.Clear
                };

                var glbResult = new SceneGlbExporter().ExportScene(
                    scene.Roots,
                    glbOptions,
                    textureResolver: resolverContext.ResolveTexture,
                    progressCallback: null,
                    cancellationToken: cancellationToken,
                    meshResolver: resolverContext.ResolveMesh,
                    materialResolver: resolverContext.ResolveMaterial);

                var report = ReportForTarget(glbResult.Report, glbResult.Success, resolvedFile, scene.MissingDependencies,
                    "SceneGlbExportFailed", glbResult.ErrorMessage ?? "Scene GLB export failed.",
                    glbResult.Success ? glbResult.Stats.TotalNodes : 0);
                return new SceneOutput(report, $"Exported scene to {resolvedFile}");
            }

            private ExportReport ReportForTarget(ExportReport? report, bool success, string destination,
                List<string> missing, string code, string message, int exported)
            {
                if (report != null)
                    return report;
                return success
                    ? BuildSuccessReport(operation, request.InputPath, destination, sw.ElapsedMilliseconds,
                        reportOptions, Math.Max(1, exported), missing)
                    : CliExportAutomation.BuildFailureReport(operation, request.InputPath, destination, code, message,
                        sw.ElapsedMilliseconds, reportOptions, missingDependencies: missing);
            }

            private SceneOutput WriteFbx(PreparedScene scene, SceneExportPlan plan, HeadlessSceneResolverContext resolverContext)
            {
                string resolvedFile = PrepareModelPath(scene, ".fbx");
                using var model = scene.Clips.Length > 0
                    ? new ModelConverter(
                        scene.DefaultName,
                        scene.Roots,
                        request.ImageFormat,
                        scene.Clips,
                        textureResolver: resolverContext.ResolveTexture,
                        meshResolver: resolverContext.ResolveMesh,
                        materialResolver: resolverContext.ResolveMaterial)
                    : ModelConverter.CreateForScene(
                        sceneName: scene.DefaultName,
                        rootGameObjects: scene.Roots,
                        imageFormat: request.ImageFormat,
                        includeInactive: plan.IncludeInactive,
                        includeAnimations: false,
                        textureResolver: resolverContext.ResolveTexture,
                        progressCallback: null,
                        cancellationToken: cancellationToken,
                        meshResolver: resolverContext.ResolveMesh,
                        materialResolver: resolverContext.ResolveMaterial,
                        skipDisabledRenderers: true,
                        sceneOptions: new SceneConversionOptions
                        {
                            LodExportMode = request.LodMode,
                            IncludeCamerasAndLights = request.ExportCamerasAndLights,
                            SkipDisabledCamerasAndLights = true,
                            HideAuxiliaryAndShadowOnlyRenderers = true,
                            EnableTempSpillStorage = true
                        });

                SceneExportPlan.ReleaseConvertedSources(scene.Roots, scene.Closure.AllLoadedFiles, resolverContext.Clear, spillStorage: true);
                var fbxSource = ModelExporter.PrepareMeshView(model, request.CombineMeshes);

                var fbxExporter = new FbxSharpieExporter(
                    Path.GetFileName(resolvedFile),
                    scaleFactor: request.ScaleFactor,
                    versionIndex: 4,
                    isAscii: request.AsciiFbx,
                    is60Fps: false,
                    exportSkins: true,
                    exportAnimations: scene.Clips.Length > 0,
                    exportBlendShape: true,
                    castToBone: false,
                    boneSize: 10f,
                    exportMeshes: true,
                    writeExportReport: request.WriteManifest)
                {
                    ReleaseImportedBuffersAfterEncode = true
                };
                fbxExporter.Export(fbxSource, resolvedFile);
                return new SceneOutput(BuildFbxReport(scene, resolvedFile), $"Exported FBX scene to {resolvedFile}");
            }

            private ExportReport BuildFbxReport(PreparedScene scene, string resolvedFile)
            {
                    var fbxDiags = BuildMissingDependencyDiagnostics(scene.MissingDependencies, scene.DefaultName);
                    int partialCount = fbxDiags.Count;
                    var status = ExportReport.ComputeOutcomeStatus(
                        exportedCount: Math.Max(1, scene.Roots.Count),
                        skippedCount: 0,
                        partialCount: partialCount,
                        failedCount: 0);

                    sw.Stop();
                    var identity = ExportBuildIdentity.Resolve(typeof(CliRunner).Assembly);
                    return new ExportReport
                    {
                        SchemaVersion = CliExportAutomation.CurrentExportReportSchemaVersion,
                        Operation = operation,
                        Status = status,
                        ExporterVersion = identity.DisplayVersion,
                    CommitHash = identity.CommitHash,
                    BuildChannel = identity.BuildChannel,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    InputPath = Path.GetFullPath(request.InputPath),
                    OutputDirectory = resolvedFile,
                    Options = new SortedDictionary<string, string>(reportOptions, StringComparer.Ordinal)
                    {
                        ["ascii"] = request.AsciiFbx.ToString(CultureInfo.InvariantCulture),
                        ["combineMeshes"] = request.CombineMeshes.ToString(CultureInfo.InvariantCulture)
                    },
                    ExportedCount = Math.Max(1, scene.Roots.Count),
                    SkippedCount = 0,
                    PartialCount = partialCount,
                    FailedCount = 0,
                    CancelledCount = 0,
                    MissingDependencies = scene.MissingDependencies,
                    Diagnostics = fbxDiags
                };
            }

            private SceneOutput WriteUnity(PreparedScene scene, SceneExportPlan plan,
                HeadlessSceneResolverContext resolverContext, AssemblyLoader? assemblyLoader)
            {
                bool isPackageOnly = request.Mode == SceneTargetMode.UnityPackage;
                bool isPrefab = request.Mode == SceneTargetMode.Prefab;

                if (isPrefab && scene.Roots.Count > 1)
                {
                    throw new InvalidDataException($"Prefab export expects a single root GameObject, but {scene.Roots.Count} matched. Narrow selection with --path-id, --root, or --filter.");
                }

                string? stagingDir = null;
                string? stagingTempRoot = null;
                string? preferredStagingRoot = null;
                string projectDir;
                string? packageOutPath = null;
                bool buildPackage = isPackageOnly || request.AlsoPackage;

                if (isPackageOnly)
                {
                    packageOutPath = ResolveTargetFilePath(request.OutputPath, scene.SafeName + ".unitypackage", ".unitypackage");
                    string pkgParent = Path.GetDirectoryName(packageOutPath) ?? Path.GetTempPath();
                    Directory.CreateDirectory(pkgParent);
                    long estimatedBytes = EstimateUnityPackageStagingBytes(scene);
                    preferredStagingRoot = Path.Combine(pkgParent, ".assetstudio-staging");
                    stagingTempRoot = TempStorageRouter.Default.ResolveTempDirectory(
                        requiredBytes: estimatedBytes,
                        preferredRoot: preferredStagingRoot,
                        subFolder: "UnityPkg");
                    stagingDir = Path.Combine(stagingTempRoot, $"AssetStudio_CliUnityPkg_{Environment.ProcessId}_{Guid.NewGuid():N}");
                    Directory.CreateDirectory(stagingDir);
                    projectDir = stagingDir;
                }
                else
                {
                    projectDir = Path.GetFullPath(request.OutputPath);
                    if (request.AlsoPackage)
                    {
                        packageOutPath = !string.IsNullOrWhiteSpace(request.AlsoPackagePath)
                            ? Path.GetFullPath(request.AlsoPackagePath)
                            : Path.Combine(projectDir, scene.SafeName + ".unitypackage");
                    }
                }
                try
                {
                    using var pipeline = !isPrefab && !request.HasExplicitSelection
                        && (!request.ExplicitRenderPipeline || request.RenderPipelineMode is UnityProjectRenderPipelineMode.Auto or UnityProjectRenderPipelineMode.Urp)
                        ? UnitySceneExportPipelineReader.Open(scene.Roots[0].assetsFile)
                        : null;
                    var unityOptions = BuildUnityOptions(scene, plan, resolverContext, assemblyLoader,
                        projectDir, buildPackage, packageOutPath, isPackageOnly, pipeline);
                    var result = ExportUnityHierarchy(scene, unityOptions, isPrefab, isPackageOnly);
                    resolverContext.ReleasePooledReaders();
                    return CompleteUnityExport(scene, result, projectDir, isPackageOnly ? packageOutPath : null);
                }
                finally
                {
                    if (!string.IsNullOrWhiteSpace(stagingDir)
                        && !string.IsNullOrWhiteSpace(stagingTempRoot)
                        && Directory.Exists(stagingDir)
                        && StoragePathProtection.IsStrictlyInsideRoot(stagingTempRoot, stagingDir)
                        && !StoragePathProtection.IsProtectedPath(stagingDir))
                    {
                        try
                        {
                            Directory.Delete(stagingDir, recursive: true);
                        }
                        catch
                        {
                        }
                    }

                    TryCleanupEmptyOwnedStagingRoot(stagingTempRoot, preferredStagingRoot);
                }
            }

            private static void TryCleanupEmptyOwnedStagingRoot(string? tempSubRoot, string? preferredStagingRoot)
            {
                if (string.IsNullOrWhiteSpace(tempSubRoot) || string.IsNullOrWhiteSpace(preferredStagingRoot))
                {
                    return;
                }

                try
                {
                    string normalizedPreferred = StoragePathProtection.NormalizeFullPath(preferredStagingRoot);
                    string normalizedSub = StoragePathProtection.NormalizeFullPath(tempSubRoot);
                    if (!StoragePathProtection.IsStrictlyInsideRoot(normalizedPreferred, normalizedSub)
                        || StoragePathProtection.IsProtectedPath(normalizedPreferred))
                    {
                        return;
                    }

                    if (Directory.Exists(normalizedSub) && !Directory.EnumerateFileSystemEntries(normalizedSub).Any())
                    {
                        Directory.Delete(normalizedSub, recursive: false);
                    }

                    if (Directory.Exists(normalizedPreferred))
                    {
                        var remaining = Directory.EnumerateFileSystemEntries(normalizedPreferred).ToList();
                        string markerPath = Path.Combine(normalizedPreferred, StoragePathProtection.OwnerMarkerFileName);
                        StringComparison cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                        if (remaining.Count == 1 && string.Equals(remaining[0], markerPath, cmp))
                        {
                            File.Delete(markerPath);
                            Directory.Delete(normalizedPreferred, recursive: false);
                        }
                        else if (remaining.Count == 0)
                        {
                            Directory.Delete(normalizedPreferred, recursive: false);
                        }
                    }
                }
                catch
                {
                }
            }

            private static long EstimateUnityPackageStagingBytes(PreparedScene scene)
            {
                long total = 0;
                foreach (var tex in scene.Textures)
                {
                    if (tex == null)
                    {
                        continue;
                    }

                    long bytes = Math.Max(0L, tex.byteSize) + Math.Max(0L, (long)(tex.m_StreamData?.size ?? 0));
                    total = total > long.MaxValue - bytes ? long.MaxValue : total + bytes;
                }

                foreach (var mat in scene.Materials)
                {
                    if (mat == null)
                    {
                        continue;
                    }

                    long bytes = Math.Max(0L, mat.byteSize);
                    total = total > long.MaxValue - bytes ? long.MaxValue : total + bytes;
                }

                foreach (var clip in scene.Clips)
                {
                    if (clip == null)
                    {
                        continue;
                    }

                    long bytes = Math.Max(0L, clip.byteSize);
                    total = total > long.MaxValue - bytes ? long.MaxValue : total + bytes;
                }

                return total;
            }

            private UnityProjectExportOptions BuildUnityOptions(PreparedScene scene, SceneExportPlan plan,
                HeadlessSceneResolverContext resolverContext, AssemblyLoader? assemblyLoader, string projectDir,
                bool buildPackage, string? packageOutPath, bool isPackageOnly, UnitySceneExportPipelineReader? pipeline)
            {
                string unityVersion = scene.Roots[0].assetsFile?.unityVersion ?? string.Empty;
                bool useFullSceneTextureStreaming = ShouldUseFullSceneUnityProjectTextureStreaming(request.Mode, request.HasExplicitSelection);
                return new UnityProjectExportOptions(plan, buildPackage, packageOutPath, isPackageOnly)
                {
                    OutputDirectory = projectDir,
                    UnityVersion = unityVersion,
                    SourceUrpPipeline = pipeline?.Pipeline,
                    SourcePipelineReadError = pipeline?.Error,
                    TargetRenderPipeline = pipeline?.Pipeline != null ? UnityProjectRenderPipelineMode.Urp : request.RenderPipelineMode,
                    PipelineObjectResolver = pipeline == null ? null : pipeline.Resolve,
                    PipelineShaderNameProvider = pipeline == null ? null : pipeline.ReadShaderName,
                    PipelineFieldProvider = pipeline == null ? null : pipeline.ReadFields,
                    TerrainExportMode = request.TerrainExportMode,
                    ExportUiComponents = request.ExportUi,
                    ExportParticleSystems = request.ExportParticles,
                    ExportPlayableDirectors = request.ExportTimelines,
                    ExportPrefabInstances = request.ExportPrefabVariants,
                    ExportPhysicsComponents = request.ExportPhysics,
                    ScriptRecoveryMode = request.ScriptRecoveryMode,
                    GenerateMonoBehaviourStubs = request.GenerateStubs,
                    Il2CppDummyDllDirectory = request.Il2CppDummyDir,
                    ManagedAssembliesDirectory = request.AssembliesDir,
                    ValidateMultiResolutionUi = request.ValidateUiResolutions,
                    AssemblyLoader = assemblyLoader,
                    MeshResolver = resolverContext.ResolveMesh,
                    MaterialResolver = resolverContext.ResolveMaterial,
                    TextureResolver = resolverContext.ResolveTexture,
                    ObjectResolver = resolverContext.ResolveObject,
                    MaxTextureExportParallelism = useFullSceneTextureStreaming
                        ? ComputeAdaptiveTextureExportParallelism(
                            request.InputPath,
                            projectDir,
                            scene.Roots[0].assetsFile?.assetsManager?.MemoryBudget)
                        : null,
                };
            }

            private static int ComputeAdaptiveTextureExportParallelism(
                string inputPath,
                string outputDirectory,
                MemoryBudgetTracker? memoryBudget)
            {
                int cpuCap = ComputeFullSceneTextureExportParallelism(Environment.ProcessorCount);
                PipelineStageConcurrency plan = AdaptivePipelineConcurrency.Calculate(
                    inputPath,
                    outputDirectory,
                    estimatedBytesPerItem: 4L * 1024 * 1024,
                    maxDegreeOfParallelism: cpuCap,
                    memoryBudget: memoryBudget);
                return plan.OutputStorageKind == StorageMediaKind.Hdd ? plan.Write : plan.DecodeAndConvert;
            }

            private UnityProjectExportResult ExportUnityHierarchy(PreparedScene scene,
                UnityProjectExportOptions unityOptions, bool isPrefab, bool isPackageOnly)
            {
                var exporterService = new UnityProjectExporterService();
                if (!isPrefab && scene.AdditiveScenes.Count > 0)
                {
                    var additiveDescriptors = new List<UnityAdditiveSceneDescriptor>(1 + scene.AdditiveScenes.Count)
                    {
                        new UnityAdditiveSceneDescriptor
                        {
                            SceneName = scene.DefaultName,
                            ScenePath = Path.GetFullPath(request.InputPath),
                            RootGameObjects = scene.Roots,
                            IsPrimary = true
                        }
                    };
                    for (int g = 0; g < scene.AdditiveScenes.Count; g++)
                    {
                        var (addPath, addFiles) = scene.AdditiveScenes[g];
                        var addGos = new List<GameObject>();
                        foreach (var asf in addFiles)
                        {
                            foreach (var obj in asf.SnapshotObjects())
                            {
                                if (obj is GameObject ago)
                                {
                                    SceneGlbExporter.EnsureGameObjectComponentsLinked(ago);
                                    addGos.Add(ago);
                                }
                            }
                        }
                        var addRoots = SceneGlbExporter.GetTopLevelGameObjects(addGos);
                        if (addRoots.Count == 0) addRoots = addGos;
                        if (addRoots.Count > 0)
                        {
                            string addName = Path.GetFileNameWithoutExtension(Path.GetFullPath(addPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
                            additiveDescriptors.Add(new UnityAdditiveSceneDescriptor
                            {
                                SceneName = string.IsNullOrWhiteSpace(addName) ? $"Chunk_{g + 1}" : addName,
                                ScenePath = Path.GetFullPath(addPath),
                                RootGameObjects = addRoots,
                                IsPrimary = false,
                                ChunkId = $"chunk_{g + 1}"
                            });
                        }
                    }

                    return exporterService.ExportAdditiveScenesToUnityProject(
                        additiveDescriptors,
                        unityOptions,
                        progressCallback: null,
                        cancellationToken: cancellationToken);
                }
                else
                {
                    return (isPrefab || (isPackageOnly && request.HasExplicitSelection && scene.Roots.Count == 1))
                        ? exporterService.ExportPrefabToUnityProject(scene.Roots[0], unityOptions, progressCallback: null, cancellationToken: cancellationToken)
                        : exporterService.ExportSceneToUnityProject(scene.Roots, unityOptions, progressCallback: null, cancellationToken: cancellationToken);
                }
            }

            private SceneOutput CompleteUnityExport(PreparedScene scene, UnityProjectExportResult unityResult,
                string projectDir, string? packageOutPath)
            {
                bool isPackageOnly = !string.IsNullOrWhiteSpace(packageOutPath);
                var report = ReportForTarget(unityResult.Report, unityResult.Success, packageOutPath ?? projectDir,
                    scene.MissingDependencies, "UnityProjectExportFailed",
                    unityResult.ErrorMessage ?? "Unity project export failed.",
                    unityResult.Manifest?.Statistics.GameObjects ?? scene.Roots.Count);

                if (unityResult.Success && !string.IsNullOrWhiteSpace(packageOutPath))
                {
                    report = PackageReport(report, packageOutPath);
                }

                string successTextLine = isPackageOnly && !string.IsNullOrWhiteSpace(packageOutPath)
                    ? $"Exported Unity package to {packageOutPath}"
                    : $"Exported Unity project to {projectDir}";

                if (unityResult.Success
                    && !isPackageOnly
                    && (request.VerifyUnityEditor || !string.IsNullOrWhiteSpace(request.RoundtripReportPath)))
                {
                    (report, successTextLine) = VerifyProject(report, projectDir, successTextLine);
                }
                return new SceneOutput(report, successTextLine, unityResult);
            }

            private ExportReport PackageReport(ExportReport report, string packageOutPath)
            {
                report = CliExportAutomation.NormalizeReport(
                    report,
                    fallbackOperation: operation,
                    fallbackInputPath: Path.GetFullPath(request.InputPath),
                    fallbackOutputDir: packageOutPath);
                return new ExportReport
                {
                    SchemaVersion = report.SchemaVersion,
                    Operation = operation,
                    Status = report.Status,
                    ExporterVersion = report.ExporterVersion,
                    CommitHash = report.CommitHash,
                    BuildChannel = report.BuildChannel,
                    TimestampUtc = report.TimestampUtc,
                    ElapsedMs = sw.ElapsedMilliseconds,
                    InputPath = Path.GetFullPath(request.InputPath),
                    OutputDirectory = packageOutPath,
                    DryRun = report.DryRun,
                    Options = report.Options,
                    ExportedCount = report.ExportedCount,
                    SkippedCount = report.SkippedCount,
                    PartialCount = report.PartialCount,
                    FailedCount = report.FailedCount,
                    CancelledCount = report.CancelledCount,
                    MissingDependencies = report.MissingDependencies,
                    Diagnostics = report.Diagnostics
                };
            }

            private (ExportReport Report, string Message) VerifyProject(ExportReport report, string projectDir, string successTextLine)
            {
                var roundtripService = new UnityEditorRoundtripAutomationService();
                var integrityReport = roundtripService.RunRoundtripVerification(
                    new UnityEditorRoundtripOptions
                    {
                        ProjectDirectory = projectDir,
                        ExplicitUnityEditorPath = request.UnityEditorExe,
                        ReportOutputPath = request.RoundtripReportPath,
                        AllowOfflineValidationWhenEditorUnavailable = true,
                        ValidateCSharpStubCompilation = true,
                        ValidateMultiResolutionUi = true
                    },
                    cancellationToken);

                reportOptions["roundtripStatus"] = integrityReport.EditorExecutionStatus.ToString();
                reportOptions["roundtripPassed"] = integrityReport.Passed ? "true" : "false";
                if (!string.IsNullOrWhiteSpace(request.RoundtripReportPath))
                {
                    reportOptions["roundtripReport"] = Path.GetFullPath(request.RoundtripReportPath);
                }
                successTextLine = $"{successTextLine} ({integrityReport.SummaryMessage})";

                if (!integrityReport.Passed)
                {
                    var diags = report.Diagnostics != null
                        ? new List<ExportDiagnostic>(report.Diagnostics)
                        : new List<ExportDiagnostic>();
                    foreach (var loss in integrityReport.LossRegister)
                    {
                        if (!string.Equals(loss.Severity, "Error", StringComparison.OrdinalIgnoreCase)) continue;
                        diags.Add(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Error,
                            Outcome = ExportItemOutcome.Failed,
                            Code = loss.Code,
                            AssetType = loss.LossCategory.ToString(),
                            AssetName = loss.AssetPath,
                            Message = loss.Message
                        });
                    }

                    report = new ExportReport
                    {
                        SchemaVersion = report.SchemaVersion,
                        Operation = report.Operation,
                        Status = ExportOutcomeStatus.Failed,
                        ExporterVersion = report.ExporterVersion,
                        CommitHash = report.CommitHash,
                        BuildChannel = report.BuildChannel,
                        TimestampUtc = report.TimestampUtc,
                        ElapsedMs = sw.ElapsedMilliseconds,
                        InputPath = report.InputPath,
                        OutputDirectory = report.OutputDirectory,
                        DryRun = report.DryRun,
                        Options = report.Options,
                        ExportedCount = report.ExportedCount,
                        SkippedCount = report.SkippedCount,
                        PartialCount = report.PartialCount,
                        FailedCount = Math.Max(1, report.FailedCount + 1),
                        CancelledCount = report.CancelledCount,
                        MissingDependencies = report.MissingDependencies,
                        Diagnostics = diags
                    };
                }
                return (report, successTextLine);
            }
        }
    }
}
