using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using AssetStudio.Performance;

namespace AssetStudio;

public readonly record struct ExportObjectReference(SerializedFile File, long PathID)
{
    internal Object Resolve(AssetsManager manager)
    {
        var asset = manager.LazyLoading
            ? manager.ResolveHandle(manager.ProjectIndex.GetHandle(File, PathID))
            : File.TryGetObject(PathID, out var loaded) ? loaded : null;
        return asset ?? throw new InvalidDataException($"Cannot read '{File.fileName}' PathID {PathID}.");
    }
}

public sealed class ObjectExportOptions
{
    public string? Assemblies { get; init; }
    public IReadOnlyList<ExportObjectReference> Roots { get; init; } = [];
    public IReadOnlyList<ExportObjectReference> Clips { get; init; } = [];
    public IReadOnlyList<ExportObjectReference> Materials { get; init; } = [];
    public IReadOnlyList<ExportObjectReference> Textures { get; init; } = [];
    public IReadOnlyList<SerializedFile> Dependencies { get; init; } = [];
}

public static class ObjectExportService
{
    public static bool IsModel(string mode) => mode is "merge-glb" or "split-glb";
    public static bool IsHierarchy(string mode) => IsModel(mode) || mode is "scene-glb" or "prefab" or "unitypackage";

    public static IReadOnlyList<string> ModesFor(ClassIDType type) => type switch
    {
        ClassIDType.GameObject => ["scene-glb", "merge-glb", "split-glb", "prefab", "unitypackage", "raw", "dump"],
        ClassIDType.Texture2D => ["mipmaps", "exr", "tiff", "raw", "dump"],
        ClassIDType.SpriteAtlas => ["atlas", "raw", "dump"],
        _ => ["raw", "dump"]
    };

    public static ExportReport Export(AssetsManager manager, ExportObjectReference primary, string mode,
        string destination, ObjectExportOptions options, CancellationToken token = default)
    {
        try
        {
            return ExportCore(manager, primary, mode, destination, options, allowPartialSingleAsset: false, token);
        }
        catch (ObjectExportFailureException ex)
        {
            throw new InvalidDataException(ex.Message, ex);
        }
    }

    public static ExportReport ExportWithReport(AssetsManager manager, ExportObjectReference primary, string mode,
        string destination, ObjectExportOptions options, CancellationToken token = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return ExportCore(manager, primary, mode, destination, options, allowPartialSingleAsset: true, token);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return BuildObjectExportCancelledReport(primary, mode, destination, sw.ElapsedMilliseconds);
        }
        catch (ObjectExportFailureException ex)
        {
            sw.Stop();
            return BuildObjectExportFailureReport(primary, mode, destination, ex.Message, sw.ElapsedMilliseconds, ex.Diagnostics, ex.MissingDependencies);
        }
        catch (Exception ex)
        {
            sw.Stop();
            var classified = DiagnosticExceptionClassifier.Classify(
                ex,
                stage: AssetOperationStage.Export,
                filePath: primary.File?.fileName,
                pathId: primary.PathID,
                assetType: ResolveAssetTypeLabel(primary));
            return BuildObjectExportFailureReport(
                primary,
                mode,
                destination,
                $"[{classified.Code}] {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}",
                sw.ElapsedMilliseconds);
        }
    }

    public static ExportReport ExportBatchWithReport(
        AssetsManager manager,
        IReadOnlyList<ExportObjectReference> primaries,
        string mode,
        string destination,
        ObjectExportOptions? options = null,
        CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(manager);
        var sw = Stopwatch.StartNew();
        var effectiveOptions = options ?? new ObjectExportOptions();
        var diagnostics = new List<ExportDiagnostic>();
        var missingDependencies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (string.IsNullOrWhiteSpace(destination))
        {
            sw.Stop();
            return BuildBatchReport(
                mode,
                string.Empty,
                ExportOutcomeStatus.Failed,
                sw.ElapsedMilliseconds,
                exportedCount: 0,
                skippedCount: 0,
                partialCount: 0,
                failedCount: 1,
                cancelledCount: 0,
                missingDependencies,
                new List<ExportDiagnostic>
                {
                    new()
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "ObjectExportInvalidDestination",
                        AssetType = "Batch",
                        Message = "Destination directory must not be empty."
                    }
                });
        }

        if (primaries == null || primaries.Count == 0)
        {
            sw.Stop();
            return BuildBatchReport(
                mode,
                destination,
                ExportOutcomeStatus.Failed,
                sw.ElapsedMilliseconds,
                exportedCount: 0,
                skippedCount: 0,
                partialCount: 0,
                failedCount: 1,
                cancelledCount: 0,
                missingDependencies,
                new List<ExportDiagnostic>
                {
                    new()
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "ObjectExportEmptySelection",
                        AssetType = "Batch",
                        Message = "No objects were selected for export."
                    }
                });
        }

        string fullDestination;
        try
        {
            fullDestination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
            if (File.Exists(fullDestination))
            {
                throw new IOException($"Output is a file: {fullDestination}");
            }
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BuildBatchReport(
                mode,
                destination,
                ExportOutcomeStatus.Failed,
                sw.ElapsedMilliseconds,
                exportedCount: 0,
                skippedCount: 0,
                partialCount: 0,
                failedCount: 1,
                cancelledCount: 0,
                missingDependencies,
                new List<ExportDiagnostic>
                {
                    new()
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "ObjectExportInvalidDestination",
                        AssetType = "Batch",
                        Message = ex.Message
                    }
                });
        }

        int exportedCount = 0;
        int skippedCount = 0;
        int partialCount = 0;
        int failedCount = 0;
        int cancelledCount = 0;
        bool wasCancelled = false;

        for (int i = 0; i < primaries.Count; i++)
        {
            var item = primaries[i];
            if (token.IsCancellationRequested)
            {
                wasCancelled = true;
                cancelledCount += primaries.Count - i;
                diagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Cancelled,
                    Code = "ExportCancelled",
                    AssetType = ResolveAssetTypeLabel(item),
                    SourceFile = item.File?.fileName ?? string.Empty,
                    PathId = item.PathID,
                    Message = $"Batch export cancelled before item {i + 1} of {primaries.Count}."
                });
                break;
            }

            var itemDirName = string.Create(CultureInfo.InvariantCulture, $"{i + 1:D4}_{AssetExportHelper.SanitizeExportFileName(item.File?.fileName ?? "file")}_{item.PathID}");
            var itemDest = Path.Combine(fullDestination, itemDirName);
            ExportReport itemReport;
            using (var itemSuspension = manager.LruCache.SuspendEviction())
            {
                itemReport = ExportWithReport(manager, item, mode, itemDest, effectiveOptions, token);
            }

            // Release transient decoded buffers and evict LRU between batch items so memory stays bounded.
            manager.LruCache.EvictToBudget();
            SkiaSharp.SKGraphics.PurgeAllCaches();

            for (int d = 0; d < itemReport.Diagnostics.Count; d++)
            {
                diagnostics.Add(itemReport.Diagnostics[d]);
            }
            for (int m = 0; m < itemReport.MissingDependencies.Count; m++)
            {
                missingDependencies.Add(itemReport.MissingDependencies[m]);
            }

            skippedCount += itemReport.SkippedCount;
            switch (itemReport.Status)
            {
                case ExportOutcomeStatus.Completed:
                    exportedCount += Math.Max(1, itemReport.ExportedCount);
                    break;
                case ExportOutcomeStatus.Partial:
                    exportedCount += itemReport.ExportedCount;
                    partialCount += Math.Max(1, itemReport.PartialCount);
                    failedCount += itemReport.FailedCount;
                    break;
                case ExportOutcomeStatus.Failed:
                    failedCount += Math.Max(1, itemReport.FailedCount);
                    break;
                case ExportOutcomeStatus.Cancelled:
                    wasCancelled = true;
                    cancelledCount += Math.Max(1, itemReport.CancelledCount) + (primaries.Count - i - 1);
                    break;
            }

            if (wasCancelled)
            {
                break;
            }
        }

        sw.Stop();
        var status = ExportReport.ComputeOutcomeStatus(
            exportedCount: exportedCount,
            skippedCount: skippedCount,
            partialCount: partialCount,
            failedCount: failedCount,
            cancelledCount: cancelledCount,
            wasCancelled: wasCancelled);

        return BuildBatchReport(
            mode,
            fullDestination,
            status,
            sw.ElapsedMilliseconds,
            exportedCount,
            skippedCount,
            partialCount,
            failedCount,
            cancelledCount,
            missingDependencies,
            diagnostics);
    }

    public static ExportReport ExtractBundle(string input, string destination, CancellationToken token = default)
    {
        var sw = Stopwatch.StartNew();
        int extractedCount = 0;
        WriteDirectory(destination, token, directory =>
        {
            extractedCount = BundleExtractor.ExtractSingleFile(input, directory, requireAllEntries: true, cancellationToken: token);
            if (extractedCount == 0)
                throw new InvalidDataException("No bundle entries were extracted.");
        });
        sw.Stop();
        return BuildExtractBundleReport(input, destination, ExportOutcomeStatus.Completed, sw.ElapsedMilliseconds, extractedCount, failedCount: 0, cancelledCount: 0, diagnostics: new List<ExportDiagnostic>());
    }

    public static ExportReport ExtractBundleWithReport(string input, string destination, CancellationToken token = default)
    {
        var sw = Stopwatch.StartNew();
        try
        {
            return ExtractBundle(input, destination, token);
        }
        catch (OperationCanceledException)
        {
            sw.Stop();
            return BuildExtractBundleReport(
                input,
                destination,
                ExportOutcomeStatus.Cancelled,
                sw.ElapsedMilliseconds,
                exportedCount: 0,
                failedCount: 0,
                cancelledCount: 1,
                diagnostics: new List<ExportDiagnostic>
                {
                    new()
                    {
                        Severity = ExportDiagnosticSeverity.Warning,
                        Outcome = ExportItemOutcome.Cancelled,
                        Code = "ExportCancelled",
                        AssetType = "Bundle",
                        AssetName = string.IsNullOrWhiteSpace(input) ? string.Empty : Path.GetFileName(input),
                        SourceFile = input ?? string.Empty,
                        Message = "Bundle extraction cancelled."
                    }
                });
        }
        catch (Exception ex)
        {
            sw.Stop();
            return BuildExtractBundleReport(
                input,
                destination,
                ExportOutcomeStatus.Failed,
                sw.ElapsedMilliseconds,
                exportedCount: 0,
                failedCount: 1,
                cancelledCount: 0,
                diagnostics: new List<ExportDiagnostic>
                {
                    new()
                    {
                        Severity = ExportDiagnosticSeverity.Error,
                        Outcome = ExportItemOutcome.Failed,
                        Code = "BundleExtractionError",
                        AssetType = "Bundle",
                        AssetName = string.IsNullOrWhiteSpace(input) ? string.Empty : Path.GetFileName(input),
                        SourceFile = input ?? string.Empty,
                        Message = ex.Message
                    }
                });
        }
    }

    private static ExportReport ExportCore(
        AssetsManager manager,
        ExportObjectReference primary,
        string mode,
        string destination,
        ObjectExportOptions options,
        bool allowPartialSingleAsset,
        CancellationToken token)
    {
        ArgumentNullException.ThrowIfNull(manager);
        ArgumentNullException.ThrowIfNull(options);
        if (primary.File == null || !primary.File.ObjectInfoDic.TryGetValue(primary.PathID, out var primaryInfo))
            throw new InvalidDataException($"Cannot find PathID {primary.PathID} in '{primary.File?.fileName ?? string.Empty}'.");

        var sw = Stopwatch.StartNew();
        var type = ClassIDTypeHelper.FromClassId(primaryInfo.classID);
        if (!ModesFor(type).Contains(mode))
            throw new InvalidDataException($"Cannot export {type} as {mode}.");
        if ((!IsModel(mode) && (options.Roots.Count + options.Clips.Count > 0))
            || (!IsHierarchy(mode) && options.Materials.Count + options.Textures.Count + options.Dependencies.Count > 0)
            || (mode != "dump" && options.Assemblies != null))
            throw new InvalidDataException($"Invalid options for {mode}.");
        var selected = options.Roots.Concat(options.Clips).Concat(options.Materials).Concat(options.Textures);
        if (selected.Append(primary).GroupBy(r => r).Any(g => g.Count() > 1)
            || options.Dependencies.Distinct().Count() != options.Dependencies.Count)
            throw new InvalidDataException("The selection contains a duplicate asset or dependency.");

        var hub = PerformanceMetricsHub.Default;
        bool trackPerf = hub.IsDetailedCollectionEnabled;
        using var opScope = trackPerf ? hub.BeginOperationScope(PerformanceOperationKind.Export) : null;
        long exportStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
        using var suspension = manager.LruCache.SuspendEviction();
        ExportReport? innerReport = null;
        string finalDestination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        try
        {
            WriteDirectory(destination, token, directory =>
            {
                innerReport = ExportTo(manager, primary, mode, directory, finalDestination, options, allowPartialSingleAsset, token);
            });
            sw.Stop();
            return innerReport != null
                ? RebaseReportElapsedAndDestination(innerReport, finalDestination, sw.ElapsedMilliseconds)
                : BuildSingleObjectSuccessReport(primary, mode, finalDestination, sw.ElapsedMilliseconds, exportedCount: 1);
        }
        finally
        {
            if (trackPerf)
            {
                hub.RecordExportDuration(
                    PerformanceExportStage.TotalExport,
                    Stopwatch.GetElapsedTime(exportStart).TotalMilliseconds,
                    items: innerReport?.ExportedCount ?? 0);
            }
        }
    }

    private static ExportReport ExportTo(AssetsManager manager, ExportObjectReference primary, string mode,
        string directory, string finalDestination, ObjectExportOptions options, bool allowPartialSingleAsset, CancellationToken token)
    {
        if (mode == "raw")
        {
            var source = primary.File;
            using var stream = File.Create(Path.Combine(directory, "object.bin"));
            source.WriteRawObject(source.ObjectInfoDic[primary.PathID], stream, token);
            return BuildSingleObjectSuccessReport(primary, mode, finalDestination, 0, exportedCount: 1);
        }
        var asset = primary.Resolve(manager);
        token.ThrowIfCancellationRequested();
        var perfHub = PerformanceMetricsHub.Default;
        bool trackPerf = perfHub.IsDetailedCollectionEnabled;
        long convertStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
        try
        {
            switch (mode)
        {
            case "dump":
                AssemblyLoader? loader = null;
                try
                {
                    if (options.Assemblies != null)
                    {
                        if (!Directory.Exists(options.Assemblies)) throw new DirectoryNotFoundException(options.Assemblies);
                        loader = new AssemblyLoader();
                        loader.Load(options.Assemblies);
                    }
                    AssetExportHelper.WriteTextExport(Path.Combine(directory, "object.txt"), AssetExportHelper.DumpAsset(asset, loader));
                    return BuildSingleObjectSuccessReport(primary, mode, finalDestination, 0, exportedCount: 1);
                }
                finally
                {
                    loader?.Clear();
                }
            case "mipmaps" when asset is Texture2D texture:
            {
                var chain = TextureMipmapService.ExportMipChain(texture, directory, ct: token);
                int levels = texture.m_MipCount > 0 ? texture.m_MipCount : chain.TotalMipLevels;
                if (chain.ExportedMipLevels == 0)
                    throw new InvalidDataException($"Exported 0 of {levels} mip levels.");
                if (chain.ExportedMipLevels != levels)
                {
                    var message = $"Exported {chain.ExportedMipLevels} of {levels} mip levels.";
                    if (!allowPartialSingleAsset)
                        throw new InvalidDataException(message);
                    var failedLevels = Math.Max(1, levels - chain.ExportedMipLevels);
                    return BuildSingleObjectReport(
                        primary,
                        mode,
                        finalDestination,
                        ExportOutcomeStatus.Partial,
                        elapsedMs: 0,
                        exportedCount: chain.ExportedMipLevels,
                        skippedCount: chain.SkippedMipLevels,
                        partialCount: 1,
                        failedCount: failedLevels,
                        diagnostics: new List<ExportDiagnostic>
                        {
                            new()
                            {
                                Severity = ExportDiagnosticSeverity.Warning,
                                Outcome = ExportItemOutcome.Partial,
                                Code = "TextureMipChainIncomplete",
                                AssetType = "Texture2D",
                                AssetName = texture.m_Name ?? string.Empty,
                                SourceFile = primary.File.fileName ?? string.Empty,
                                PathId = primary.PathID,
                                TotalCount = levels,
                                OmittedCount = failedLevels,
                                Message = message
                            }
                        });
                }
                return BuildSingleObjectSuccessReport(primary, mode, finalDestination, 0, exportedCount: chain.ExportedMipLevels);
            }
            case "exr" or "tiff" when asset is Texture2D hdr:
                if (!HdrTextureExporter.IsHdrFormat(hdr.m_TextureFormat))
                    throw new InvalidDataException($"Expected an HDR texture, found {hdr.m_TextureFormat}.");
                var result = mode == "exr"
                    ? HdrTextureExporter.ExportTextureToExr(hdr, Path.Combine(directory, "texture.exr"), ExrPixelFormat.Float32)
                    : HdrTextureExporter.ExportTextureToFloat32Tiff(hdr, Path.Combine(directory, "texture.tiff"));
                if (!result.Success) throw new InvalidDataException(result.ErrorMessage);
                if (result.Metadata?.PreservedTrueFloatRange != true)
                    throw new InvalidDataException($"The decoder cannot preserve HDR values for {hdr.m_TextureFormat}.");
                return BuildSingleObjectSuccessReport(primary, mode, finalDestination, 0, exportedCount: 1);
            case "atlas" when asset is SpriteAtlas atlas:
            {
                var sprites = SpriteAtlasMetadataExporter.ExportSpriteAtlasBatch(atlas, directory, ct: token);
                if (sprites.FailedImages != 0 || sprites.TotalSprites != sprites.Manifest.PackedSpriteCount)
                {
                    var message = $"Exported {sprites.ExportedImages} of {sprites.Manifest.PackedSpriteCount} packed sprites.";
                    if (!allowPartialSingleAsset || sprites.ExportedImages == 0)
                        throw new InvalidDataException(message);
                    var failedSprites = Math.Max(sprites.FailedImages, Math.Max(0, sprites.Manifest.PackedSpriteCount - sprites.ExportedImages));
                    return BuildSingleObjectReport(
                        primary,
                        mode,
                        finalDestination,
                        ExportOutcomeStatus.Partial,
                        elapsedMs: 0,
                        exportedCount: sprites.ExportedImages,
                        skippedCount: 0,
                        partialCount: 1,
                        failedCount: failedSprites,
                        diagnostics: new List<ExportDiagnostic>
                        {
                            new()
                            {
                                Severity = ExportDiagnosticSeverity.Warning,
                                Outcome = ExportItemOutcome.Partial,
                                Code = "SpriteAtlasIncompleteExport",
                                AssetType = "SpriteAtlas",
                                AssetName = atlas.m_Name ?? string.Empty,
                                SourceFile = primary.File.fileName ?? string.Empty,
                                PathId = primary.PathID,
                                TotalCount = sprites.Manifest.PackedSpriteCount,
                                OmittedCount = failedSprites,
                                Message = message
                            }
                        });
                }
                return BuildSingleObjectSuccessReport(primary, mode, finalDestination, 0, exportedCount: Math.Max(1, sprites.ExportedImages));
            }
            case "scene-glb" or "merge-glb" or "split-glb" or "prefab" or "unitypackage" when asset is GameObject root:
                return ExportHierarchy(manager, primary, root, options, mode, directory, finalDestination, token);
            default:
                throw new InvalidDataException($"Cannot export {asset.type} as {mode}.");
            }
        }
        finally
        {
            if (trackPerf)
            {
                perfHub.RecordExportDuration(
                    PerformanceExportStage.Convert,
                    Stopwatch.GetElapsedTime(convertStart).TotalMilliseconds);
            }
        }
    }

    private static ExportReport ExportHierarchy(AssetsManager manager, ExportObjectReference primaryRef, GameObject primary,
        ObjectExportOptions options,
        string mode, string directory, string finalDestination, CancellationToken token)
    {
        T[] Resolve<T>(IReadOnlyList<ExportObjectReference> references) where T : Object =>
            references.Select(r => r.Resolve(manager) as T ?? throw new InvalidDataException(
                $"'{r.File.fileName}' PathID {r.PathID} is not a {typeof(T).Name}.")).ToArray();

        var roots = new List<GameObject> { primary };
        roots.AddRange(Resolve<GameObject>(options.Roots));
        var clips = Resolve<AnimationClip>(options.Clips);
        var materials = Resolve<Material>(options.Materials);
        var textures = Resolve<Texture2D>(options.Textures);

        bool prefab = mode is "prefab" or "unitypackage";
        var files = roots.Select(r => r.assetsFile)
            .Concat(options.Clips.Concat(options.Materials).Concat(options.Textures).Select(r => r.File))
            .Concat(options.Dependencies).Distinct().ToList();
        var closure = SceneGlbExporter.ResolveAndLoadSceneDependencies(
            manager,
            files,
            projectRoot: manager.ProjectRoot,
            resolveSourcePathByFileName: fileName => ResolveSourcePathFromProjectIndex(manager, fileName, primary.assetsFile?.originalPath),
            cancellationToken: token);
        var dependencies = closure.ResolvedDependencies.Concat(options.Dependencies.Select(f => f.fileName))
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var types = SceneGlbExporter.GetRequiredSceneObjectTypes(clips.Length > 0, true, prefab);
        MaterializeHierarchySubtrees(manager, roots, materials, types, includeAllSubtreeComponents: prefab, includeAnimations: clips.Length > 0 || prefab, token);
        foreach (var root in roots)
            SceneGlbExporter.EnsureGameObjectComponentsLinked(root);

        roots = SceneGlbExporter.GetTopLevelGameObjects(roots);
        if (roots.Count == 0) throw new InvalidDataException("No root in the selected hierarchy.");

        var lazyResolvers = new LazyExportResolverContext(manager);
        using var textureResolverScope = ModelConverter.PushTextureResolver(lazyResolvers.ResolveTexture);
        try
        {
            if (mode == "scene-glb")
            {
                var result = new SceneGlbExporter().ExportScene(roots, new SceneGlbExportOptions
                {
                    OutputPath = Path.Combine(directory, "scene.glb"),
                    RelativeManifestPaths = true,
                    SceneName = primary.m_Name,
                    IncludeInactive = true,
                    SceneSerializedFiles = closure.AllLoadedFiles,
                    SelectedMaterials = materials,
                    SelectedTextures = textures,
                    ResolvedDependencies = dependencies,
                    MissingDependencies = closure.MissingDependencies,
                    OnConversionCompleted = lazyResolvers.Clear,
                    ThrowOnCancellation = true
                },
                    textureResolver: lazyResolvers.ResolveTexture,
                    cancellationToken: token,
                    meshResolver: lazyResolvers.ResolveMesh,
                    materialResolver: lazyResolvers.ResolveMaterial);
                if (!result.Success)
                    throw new ObjectExportFailureException(
                        result.ErrorMessage ?? "Scene GLB export failed.",
                        result.Report?.Diagnostics,
                        result.Report?.MissingDependencies);
                return result.Report ?? BuildSingleObjectSuccessReport(primaryRef, mode, finalDestination, 0, exportedCount: roots.Count);
            }
            if (prefab)
            {
                var result = new UnityProjectExporterService().ExportPrefabToUnityProject(primary, new UnityProjectExportOptions
                {
                    OutputDirectory = directory,
                    RelativeManifestPaths = true,
                    SceneName = primary.m_Name,
                    UnityVersion = primary.assetsFile.unityVersion,
                    SelectedMaterials = materials,
                    SelectedTextures = textures,
                    ResolvedDependencies = dependencies,
                    MissingDependencies = closure.MissingDependencies,
                    MeshResolver = lazyResolvers.ResolveMesh,
                    MaterialResolver = lazyResolvers.ResolveMaterial,
                    TextureResolver = lazyResolvers.ResolveTexture,
                    AlsoBuildUnityPackage = mode == "unitypackage",
                    UnityPackageOutputPath = Path.Combine(directory, "prefab.unitypackage"),
                    ThrowOnCancellation = true
                }, cancellationToken: token);
                if (!result.Success)
                    throw new ObjectExportFailureException(
                        result.ErrorMessage ?? "Prefab export failed.",
                        result.Report?.Diagnostics,
                        result.Report?.MissingDependencies);
                return result.Report ?? BuildSingleObjectSuccessReport(primaryRef, mode, finalDestination, 0, exportedCount: 1);
            }

            void WriteGlb(string name, ModelConverter model)
            {
                token.ThrowIfCancellationRequested();
                model.IncludeSelectedAssets(materials, textures, token);
                SceneGlbExporter.ReleaseProcessedSceneMeshes(roots, closure.AllLoadedFiles);
                using var gltfExporter = new GltfExporter(
                    binary: true,
                    scaleFactor: 1f,
                    exportSkins: true,
                    exportAnimations: clips.Length > 0,
                    exportBlendShape: true)
                {
                    ReleaseImportedBuffersAfterEncode = true
                };
                gltfExporter.Export(model, Path.Combine(directory, name));
            }

            var hierarchyDiagnostics = new List<ExportDiagnostic>();
            for (int i = 0; i < closure.MissingDependencies.Count; i++)
            {
                var dep = closure.MissingDependencies[i];
                hierarchyDiagnostics.Add(new ExportDiagnostic
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Partial,
                    Code = "MissingSceneDependency",
                    AssetType = "SerializedFile",
                    AssetName = dep,
                    SourceFile = dep,
                    Message = $"External dependency '{dep}' referenced by hierarchy '{primary.m_Name}' could not be loaded."
                });
            }

            if (mode == "merge-glb")
            {
                using var model = new ModelConverter(primary.m_Name, roots, ImageFormat.Png, clips, textureResolver: lazyResolvers.ResolveTexture);
                WriteGlb("merged.glb", model);
                int partialCount = hierarchyDiagnostics.Count;
                var status = ExportReport.ComputeOutcomeStatus(roots.Count, 0, partialCount, 0);
                return BuildSingleObjectReport(
                    primaryRef,
                    mode,
                    finalDestination,
                    status,
                    elapsedMs: 0,
                    exportedCount: roots.Count,
                    skippedCount: 0,
                    partialCount: partialCount,
                    failedCount: 0,
                    diagnostics: hierarchyDiagnostics,
                    missingDependencies: closure.MissingDependencies);
            }
            else
            {
                int exportedRoots = 0;
                int failedRoots = 0;
                for (int i = 0; i < roots.Count; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var root = roots[i];
                    var name = AssetExportHelper.SanitizeExportFileName(root.m_Name);
                    try
                    {
                        using var model = new ModelConverter(root, ImageFormat.Png, clips, textureResolver: lazyResolvers.ResolveTexture);
                        WriteGlb($"{i + 1}-{name}.glb", model);
                        exportedRoots++;
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        failedRoots++;
                        hierarchyDiagnostics.Add(new ExportDiagnostic
                        {
                            Severity = ExportDiagnosticSeverity.Error,
                            Outcome = ExportItemOutcome.Failed,
                            Code = "SplitGlbExportError",
                            AssetType = "GameObject",
                            AssetName = root.m_Name ?? string.Empty,
                            SourceFile = root.assetsFile?.fileName ?? string.Empty,
                            PathId = root.m_PathID,
                            Message = $"Failed to export root '{root.m_Name}' (PathID={root.m_PathID}) in split-glb mode: {ex.Message}"
                        });
                    }
                }

                if (exportedRoots == 0)
                {
                    throw new ObjectExportFailureException(
                        $"Failed to export all {roots.Count} root GameObject(s) in split-glb mode.",
                        hierarchyDiagnostics,
                        closure.MissingDependencies);
                }

                int partialCount = 0;
                for (int i = 0; i < hierarchyDiagnostics.Count; i++)
                {
                    if (hierarchyDiagnostics[i].Outcome == ExportItemOutcome.Partial)
                    {
                        partialCount++;
                    }
                }

                var status = ExportReport.ComputeOutcomeStatus(
                    exportedCount: exportedRoots,
                    skippedCount: 0,
                    partialCount: partialCount,
                    failedCount: failedRoots);

                return BuildSingleObjectReport(
                    primaryRef,
                    mode,
                    finalDestination,
                    status,
                    elapsedMs: 0,
                    exportedCount: exportedRoots,
                    skippedCount: 0,
                    partialCount: partialCount,
                    failedCount: failedRoots,
                    diagnostics: hierarchyDiagnostics,
                    missingDependencies: closure.MissingDependencies);
            }
        }
        finally
        {
            lazyResolvers.Clear();
            SkiaSharp.SKGraphics.PurgeAllCaches();
        }
    }

    /// <summary>
    /// Demand-driven subtree materialization for single/batch object hierarchy exports.
    /// Materializes only the selected GameObject subtrees, their ancestor transform chains,
    /// skeleton bone chains, and directly referenced structural/render assets without scanning
    /// or materializing unrelated objects in loaded scene files.
    /// </summary>
    internal static void MaterializeHierarchySubtrees(
        AssetsManager manager,
        IReadOnlyList<GameObject> roots,
        IReadOnlyList<Material> explicitMaterials,
        HashSet<ClassIDType> requiredTypes,
        bool includeAllSubtreeComponents,
        bool includeAnimations,
        CancellationToken cancellationToken)
    {
        if (roots == null || roots.Count == 0)
        {
            return;
        }

        var readersByFile = new Dictionary<SerializedFile, FileReader>(ReferenceEqualityComparer.Instance);
        var originsByFile = new Dictionary<SerializedFile, AssetHandleOrigin>(ReferenceEqualityComparer.Instance);
        var visitedGameObjects = new HashSet<GameObject>(ReferenceEqualityComparer.Instance);
        var visitedAncestors = new HashSet<Transform>(ReferenceEqualityComparer.Instance);
        var visitedMaterials = new HashSet<Material>(ReferenceEqualityComparer.Instance);
        var queue = new Queue<GameObject>(roots.Count * 4);
        var projectIndex = manager?.ProjectIndex;
        int steps = 0;

        Object? MaterializeFromFile(SerializedFile? file, long pathId)
        {
            if (file == null || pathId == 0)
            {
                return null;
            }

            if (file.TryGetObject(pathId, out var existing) && existing != null)
            {
                return existing;
            }

            if (file.reader == null || file.ObjectInfoDic == null
                || !file.ObjectInfoDic.TryGetValue(pathId, out var info) || info == null)
            {
                return null;
            }

            if (!readersByFile.TryGetValue(file, out var localReader))
            {
                localReader = file.reader.Clone();
                readersByFile[file] = localReader;
            }

            try
            {
                var objReader = new ObjectReader(localReader, file, info);
                var created = AssetsManager.CreateObjectFromReader(objReader);
                created.DetachTemporaryReader();
                file.AddObject(created);

                if (projectIndex != null)
                {
                    if (!originsByFile.TryGetValue(file, out var origin))
                    {
                        origin = AssetHandleOrigin.Intern(file);
                        originsByFile[file] = origin;
                    }

                    var handle = projectIndex.GetHandle(new AssetHandleKey(origin.KeyOriginId, info.m_PathID));
                    if (handle != null)
                    {
                        handle.RealObject = created;
                        if (manager!.LazyLoading)
                        {
                            manager.LruCache.RecordAccess(handle);
                        }
                    }
                }

                return created;
            }
            catch (Exception ex)
            {
                var classId = ClassIDTypeHelper.FromClassId(info.classID);
                Logger.Warning($"Object hierarchy export skipped {classId} PathID={info.m_PathID} in '{file.fileName}': {ex.Message}");
                return null;
            }
        }

        T? MaterializePtr<T>(PPtr<T>? ptr) where T : Object
        {
            if (ptr == null || ptr.IsNull)
            {
                return null;
            }

            if (ptr.TryGet(out var loaded) && loaded != null)
            {
                return loaded;
            }

            if (ptr.TryGetAssetsFile(out var targetFile) && targetFile != null)
            {
                return MaterializeFromFile(targetFile, ptr.m_PathID) as T;
            }

            return null;
        }

        void MaterializeMaterialDependencies(Material? mat)
        {
            if (mat == null || !visitedMaterials.Add(mat))
            {
                return;
            }

            MaterializePtr(mat.m_Shader);
        }

        void MaterializeAncestorChain(Transform? start)
        {
            var current = start;
            while (current != null && visitedAncestors.Add(current))
            {
                var ownerGo = MaterializePtr(current.m_GameObject);
                if (ownerGo != null && ownerGo.m_Transform == null)
                {
                    ownerGo.m_Transform = current;
                }

                current = MaterializePtr(current.m_Father);
            }
        }

        try
        {
            if (explicitMaterials != null)
            {
                for (int i = 0; i < explicitMaterials.Count; i++)
                {
                    MaterializeMaterialDependencies(explicitMaterials[i]);
                }
            }

            for (int i = 0; i < roots.Count; i++)
            {
                if (roots[i] != null)
                {
                    queue.Enqueue(roots[i]);
                }
            }

            while (queue.Count > 0)
            {
                if ((steps++ & 63) == 0)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                }

                var go = queue.Dequeue();
                if (!visitedGameObjects.Add(go))
                {
                    continue;
                }

                var components = go.m_Components;
                List<Component>? materializedComponents = null;
                if (components != null && components.Length > 0)
                {
                    for (int i = 0; i < components.Length; i++)
                    {
                        var compPtr = components[i];
                        if (compPtr == null || compPtr.IsNull)
                        {
                            continue;
                        }

                        if (!includeAllSubtreeComponents)
                        {
                            if (compPtr.TryGetAssetsFile(out var compFile)
                                && compFile?.ObjectInfoDic != null
                                && compFile.ObjectInfoDic.TryGetValue(compPtr.m_PathID, out var compInfo)
                                && compInfo != null)
                            {
                                var compType = ClassIDTypeHelper.FromClassId(compInfo.classID);
                                if (!requiredTypes.Contains(compType) && compType != ClassIDType.SpriteRenderer)
                                {
                                    continue;
                                }
                            }
                        }

                        var comp = MaterializePtr(compPtr);
                        if (comp != null)
                        {
                            materializedComponents ??= new List<Component>(components.Length);
                            materializedComponents.Add(comp);
                        }
                    }
                }

                SceneGlbExporter.EnsureGameObjectComponentsLinked(go);

                var tr = go.m_Transform;
                if (tr != null)
                {
                    MaterializeAncestorChain(tr);

                    if (tr.m_Children != null)
                    {
                        for (int i = 0; i < tr.m_Children.Length; i++)
                        {
                            var childTr = MaterializePtr(tr.m_Children[i]);
                            if (childTr == null)
                            {
                                continue;
                            }

                            var childGo = MaterializePtr(childTr.m_GameObject);
                            if (childGo != null)
                            {
                                if (childGo.m_Transform == null)
                                {
                                    childGo.m_Transform = childTr;
                                }
                                if (!visitedGameObjects.Contains(childGo))
                                {
                                    queue.Enqueue(childGo);
                                }
                            }
                        }
                    }
                }

                if (materializedComponents == null)
                {
                    continue;
                }

                for (int i = 0; i < materializedComponents.Count; i++)
                {
                    switch (materializedComponents[i])
                    {
                        case MeshFilter mf:
                            MaterializePtr(mf.m_Mesh);
                            break;

                        case MeshRenderer mr:
                            if (mr.m_Materials != null)
                            {
                                for (int m = 0; m < mr.m_Materials.Length; m++)
                                {
                                    MaterializeMaterialDependencies(MaterializePtr(mr.m_Materials[m]));
                                }
                            }
                            break;

                        case SkinnedMeshRenderer smr:
                            MaterializePtr(smr.m_Mesh);
                            if (smr.m_Materials != null)
                            {
                                for (int m = 0; m < smr.m_Materials.Length; m++)
                                {
                                    MaterializeMaterialDependencies(MaterializePtr(smr.m_Materials[m]));
                                }
                            }
                            if (smr.m_RootBone != null)
                            {
                                var rootBoneTr = MaterializePtr(smr.m_RootBone);
                                if (rootBoneTr != null)
                                {
                                    MaterializeAncestorChain(rootBoneTr);
                                    var rootBoneGo = MaterializePtr(rootBoneTr.m_GameObject);
                                    if (rootBoneGo != null && !visitedGameObjects.Contains(rootBoneGo))
                                    {
                                        queue.Enqueue(rootBoneGo);
                                    }
                                }
                            }
                            if (smr.m_Bones != null)
                            {
                                for (int b = 0; b < smr.m_Bones.Length; b++)
                                {
                                    var boneTr = MaterializePtr(smr.m_Bones[b]);
                                    if (boneTr != null)
                                    {
                                        MaterializeAncestorChain(boneTr);
                                    }
                                }
                            }
                            break;

                        case SpriteRenderer sr:
                            MaterializePtr(sr.m_Sprite);
                            if (sr.m_Materials != null)
                            {
                                for (int m = 0; m < sr.m_Materials.Length; m++)
                                {
                                    MaterializeMaterialDependencies(MaterializePtr(sr.m_Materials[m]));
                                }
                            }
                            break;

                        case Animator animator:
                            MaterializePtr(animator.m_Avatar);
                            if (includeAnimations)
                            {
                                MaterializePtr(animator.m_Controller);
                            }
                            break;

                        case Animation legacyAnim when includeAnimations:
                            if (legacyAnim.m_Animations != null)
                            {
                                for (int a = 0; a < legacyAnim.m_Animations.Length; a++)
                                {
                                    MaterializePtr(legacyAnim.m_Animations[a]);
                                }
                            }
                            break;

                        case LODGroup lodGroup when lodGroup.m_LODs != null:
                            for (int l = 0; l < lodGroup.m_LODs.Length; l++)
                            {
                                var lodRenderers = lodGroup.m_LODs[l]?.renderers;
                                if (lodRenderers == null)
                                {
                                    continue;
                                }
                                for (int r = 0; r < lodRenderers.Length; r++)
                                {
                                    MaterializePtr(lodRenderers[r]);
                                }
                            }
                            break;

                        case Terrain terrain:
                            var terrainData = MaterializePtr(terrain.m_TerrainData);
                            if (terrainData?.m_SplatDatabase?.m_TerrainLayers != null)
                            {
                                for (int tl = 0; tl < terrainData.m_SplatDatabase.m_TerrainLayers.Count; tl++)
                                {
                                    MaterializePtr(terrainData.m_SplatDatabase.m_TerrainLayers[tl]);
                                }
                            }
                            MaterializeMaterialDependencies(MaterializePtr(terrain.m_MaterialTemplate));
                            break;

                        case MonoBehaviour mb when includeAllSubtreeComponents:
                            MaterializePtr(mb.m_Script);
                            break;
                    }
                }
            }
        }
        finally
        {
            foreach (var reader in readersByFile.Values)
            {
                try { reader.Dispose(); } catch { }
            }
            readersByFile.Clear();
        }
    }

    private sealed class ObjectExportFailureException : IOException
    {
        public List<ExportDiagnostic> Diagnostics { get; }
        public List<string> MissingDependencies { get; }

        public ObjectExportFailureException(
            string message,
            IReadOnlyList<ExportDiagnostic>? diagnostics = null,
            IReadOnlyList<string>? missingDependencies = null)
            : base(message)
        {
            Diagnostics = diagnostics != null ? new List<ExportDiagnostic>(diagnostics) : new List<ExportDiagnostic>();
            MissingDependencies = missingDependencies != null ? new List<string>(missingDependencies) : new List<string>();
        }
    }

    private static string ResolveAssetTypeLabel(ExportObjectReference reference)
    {
        if (reference.File != null
            && reference.File.ObjectInfoDic != null
            && reference.File.ObjectInfoDic.TryGetValue(reference.PathID, out var info)
            && info != null)
        {
            return ClassIDTypeHelper.FromClassId(info.classID).ToString();
        }

        return "Object";
    }

    private static ExportReport RebaseReportElapsedAndDestination(ExportReport report, string finalDestination, long elapsedMs)
    {
        return new ExportReport
        {
            SchemaVersion = report.SchemaVersion,
            Operation = report.Operation,
            Status = report.Status,
            ExporterVersion = report.ExporterVersion,
            CommitHash = report.CommitHash,
            BuildChannel = report.BuildChannel,
            TimestampUtc = report.TimestampUtc,
            ElapsedMs = elapsedMs > 0 ? elapsedMs : report.ElapsedMs,
            InputPath = report.InputPath,
            OutputDirectory = finalDestination,
            DryRun = report.DryRun,
            Options = new SortedDictionary<string, string>(report.Options, StringComparer.Ordinal),
            ExportedCount = report.ExportedCount,
            SkippedCount = report.SkippedCount,
            PartialCount = report.PartialCount,
            FailedCount = report.FailedCount,
            CancelledCount = report.CancelledCount,
            MissingDependencies = new List<string>(report.MissingDependencies),
            Diagnostics = new List<ExportDiagnostic>(report.Diagnostics)
        };
    }

    private static ExportReport BuildSingleObjectSuccessReport(
        ExportObjectReference primary,
        string mode,
        string destination,
        long elapsedMs,
        int exportedCount)
    {
        return BuildSingleObjectReport(
            primary,
            mode,
            destination,
            ExportOutcomeStatus.Completed,
            elapsedMs,
            exportedCount,
            skippedCount: 0,
            partialCount: 0,
            failedCount: 0,
            diagnostics: new List<ExportDiagnostic>());
    }

    private static ExportReport BuildSingleObjectReport(
        ExportObjectReference primary,
        string mode,
        string destination,
        ExportOutcomeStatus status,
        long elapsedMs,
        int exportedCount,
        int skippedCount,
        int partialCount,
        int failedCount,
        List<ExportDiagnostic> diagnostics,
        IReadOnlyList<string>? missingDependencies = null,
        int cancelledCount = 0)
    {
        var identity = ExportBuildIdentity.Resolve(typeof(ObjectExportService).Assembly);
        return new ExportReport
        {
            Operation = $"ObjectExport:{mode}",
            Status = status,
            ExporterVersion = identity.DisplayVersion,
            CommitHash = identity.CommitHash,
            BuildChannel = identity.BuildChannel,
            ElapsedMs = elapsedMs,
            InputPath = primary.File?.originalPath ?? primary.File?.fileName ?? string.Empty,
            OutputDirectory = destination ?? string.Empty,
            Options = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["mode"] = mode ?? string.Empty,
                ["pathId"] = primary.PathID.ToString(CultureInfo.InvariantCulture),
                ["sourceFile"] = primary.File?.fileName ?? string.Empty
            },
            ExportedCount = exportedCount,
            SkippedCount = skippedCount,
            PartialCount = partialCount,
            FailedCount = failedCount,
            CancelledCount = cancelledCount,
            MissingDependencies = missingDependencies != null ? new List<string>(missingDependencies) : new List<string>(),
            Diagnostics = new List<ExportDiagnostic>(diagnostics)
        };
    }

    private static ExportReport BuildObjectExportFailureReport(
        ExportObjectReference primary,
        string mode,
        string destination,
        string errorMessage,
        long elapsedMs,
        IReadOnlyList<ExportDiagnostic>? existingDiagnostics = null,
        IReadOnlyList<string>? missingDependencies = null)
    {
        var diagnostics = existingDiagnostics != null
            ? new List<ExportDiagnostic>(existingDiagnostics)
            : new List<ExportDiagnostic>();
        bool hasFailure = false;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            if (diagnostics[i].Outcome == ExportItemOutcome.Failed)
            {
                hasFailure = true;
                break;
            }
        }
        if (!hasFailure)
        {
            diagnostics.Add(new ExportDiagnostic
            {
                Severity = ExportDiagnosticSeverity.Error,
                Outcome = ExportItemOutcome.Failed,
                Code = "ObjectExportError",
                AssetType = ResolveAssetTypeLabel(primary),
                SourceFile = primary.File?.fileName ?? string.Empty,
                PathId = primary.PathID,
                FieldOrResource = mode ?? string.Empty,
                Message = errorMessage
            });
        }

        int failedCount = 0;
        for (int i = 0; i < diagnostics.Count; i++)
        {
            if (diagnostics[i].Outcome == ExportItemOutcome.Failed)
            {
                failedCount++;
            }
        }

        return BuildSingleObjectReport(
            primary,
            mode ?? string.Empty,
            destination,
            ExportOutcomeStatus.Failed,
            elapsedMs,
            exportedCount: 0,
            skippedCount: 0,
            partialCount: 0,
            failedCount: Math.Max(1, failedCount),
            diagnostics: diagnostics,
            missingDependencies: missingDependencies);
    }

    private static ExportReport BuildObjectExportCancelledReport(
        ExportObjectReference primary,
        string mode,
        string destination,
        long elapsedMs)
    {
        return BuildSingleObjectReport(
            primary,
            mode,
            destination,
            ExportOutcomeStatus.Cancelled,
            elapsedMs,
            exportedCount: 0,
            skippedCount: 0,
            partialCount: 0,
            failedCount: 0,
            diagnostics: new List<ExportDiagnostic>
            {
                new()
                {
                    Severity = ExportDiagnosticSeverity.Warning,
                    Outcome = ExportItemOutcome.Cancelled,
                    Code = "ExportCancelled",
                    AssetType = ResolveAssetTypeLabel(primary),
                    SourceFile = primary.File?.fileName ?? string.Empty,
                    PathId = primary.PathID,
                    FieldOrResource = mode ?? string.Empty,
                    Message = $"Object export ({mode}) cancelled."
                }
            },
            cancelledCount: 1);
    }

    private static ExportReport BuildBatchReport(
        string mode,
        string destination,
        ExportOutcomeStatus status,
        long elapsedMs,
        int exportedCount,
        int skippedCount,
        int partialCount,
        int failedCount,
        int cancelledCount,
        HashSet<string> missingDependencies,
        List<ExportDiagnostic> diagnostics)
    {
        var identity = ExportBuildIdentity.Resolve(typeof(ObjectExportService).Assembly);
        return new ExportReport
        {
            Operation = $"ObjectBatchExport:{mode}",
            Status = status,
            ExporterVersion = identity.DisplayVersion,
            CommitHash = identity.CommitHash,
            BuildChannel = identity.BuildChannel,
            ElapsedMs = elapsedMs,
            OutputDirectory = destination ?? string.Empty,
            Options = new SortedDictionary<string, string>(StringComparer.Ordinal)
            {
                ["mode"] = mode ?? string.Empty
            },
            ExportedCount = exportedCount,
            SkippedCount = skippedCount,
            PartialCount = partialCount,
            FailedCount = failedCount,
            CancelledCount = cancelledCount,
            MissingDependencies = missingDependencies.OrderBy(static d => d, StringComparer.Ordinal).ToList(),
            Diagnostics = diagnostics
        };
    }

    private static ExportReport BuildExtractBundleReport(
        string input,
        string destination,
        ExportOutcomeStatus status,
        long elapsedMs,
        int exportedCount,
        int failedCount,
        int cancelledCount,
        List<ExportDiagnostic> diagnostics)
    {
        var identity = ExportBuildIdentity.Resolve(typeof(ObjectExportService).Assembly);
        return new ExportReport
        {
            Operation = "BundleExtraction",
            Status = status,
            ExporterVersion = identity.DisplayVersion,
            CommitHash = identity.CommitHash,
            BuildChannel = identity.BuildChannel,
            ElapsedMs = elapsedMs,
            InputPath = input ?? string.Empty,
            OutputDirectory = destination ?? string.Empty,
            ExportedCount = exportedCount,
            SkippedCount = 0,
            PartialCount = 0,
            FailedCount = failedCount,
            CancelledCount = cancelledCount,
            Diagnostics = diagnostics
        };
    }

    private static string? ResolveSourcePathFromProjectIndex(
        AssetsManager manager,
        string serializedFileName,
        string? referrerOriginalPath = null)
    {
        if (string.IsNullOrWhiteSpace(serializedFileName))
        {
            return null;
        }

        var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        foreach (var candidate in BuildExternalLookupCandidates(serializedFileName))
        {
            string? extPath = candidate.AsSpan().IndexOfAny('/', '\\') >= 0 ? candidate : null;
            if (manager.ProjectIndex.Arena.TryGetSourcePath(candidate, referrerOriginalPath, extPath, out var scopedPath)
                && !string.IsNullOrWhiteSpace(scopedPath)
                && File.Exists(scopedPath))
            {
                return scopedPath;
            }

            string? uniqueMatch = null;
            bool collided = false;
            foreach (var handle in manager.ProjectIndex.GetHandlesForFile(candidate))
            {
                var origPath = handle?.OriginalPath;
                if (string.IsNullOrWhiteSpace(origPath) || !File.Exists(origPath))
                {
                    continue;
                }

                if (referrerOriginalPath != null && !UnityPlayerScope.MatchesReference(referrerOriginalPath, extPath, origPath))
                {
                    continue;
                }

                if (uniqueMatch != null && !string.Equals(uniqueMatch, origPath, pathComparison))
                {
                    collided = true;
                    break;
                }
                uniqueMatch = origPath;
            }

            if (!collided && uniqueMatch != null)
            {
                return uniqueMatch;
            }
        }

        return null;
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

    private sealed class LazyExportResolverContext
    {
        private readonly AssetsManager _manager;
        private readonly Dictionary<string, Mesh?> _meshCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Material?> _materialCache = new(StringComparer.Ordinal);
        private readonly Dictionary<string, Texture2D?> _textureCache = new(StringComparer.Ordinal);

        public LazyExportResolverContext(AssetsManager manager)
        {
            _manager = manager;
        }

        public void Clear()
        {
            _meshCache.Clear();
            _materialCache.Clear();
            _textureCache.Clear();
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
            if (_meshCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            Mesh? resolved = null;
            if (!meshPtr.TryGet(out resolved))
            {
                meshPtr.TryGetAssetsFile(out var directFile);
                resolved = TryResolveExternalObject<Mesh>(meshOwner.assetsFile, meshPtr.m_FileID, meshPtr.m_PathID, ClassIDType.Mesh, directFile);
            }

            _meshCache[cacheKey] = resolved;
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
                if (_materialCache.TryGetValue(cacheKey, out var cached))
                {
                    return cached;
                }

                Material? resolved = null;
                if (!matPtr.TryGet(out resolved))
                {
                    matPtr.TryGetAssetsFile(out var directFile);
                    resolved = TryResolveExternalObject<Material>(renderer.assetsFile, matPtr.m_FileID, matPtr.m_PathID, ClassIDType.Material, directFile);
                }

                _materialCache[cacheKey] = resolved;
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
            if (_textureCache.TryGetValue(cacheKey, out var cached))
            {
                return cached;
            }

            Texture2D? resolved = null;
            if (texPtr.TryGet(out var directTex))
            {
                resolved = directTex as Texture2D;
            }
            else
            {
                texPtr.TryGetAssetsFile(out var directFile);
                resolved = TryResolveExternalObject<Texture2D>(material.assetsFile, texPtr.m_FileID, texPtr.m_PathID, ClassIDType.Texture2D, directFile);
            }

            _textureCache[cacheKey] = resolved;
            return resolved;
        }

        private T? TryResolveExternalObject<T>(
            SerializedFile? ownerFile,
            int fileId,
            long pathId,
            ClassIDType expectedType,
            SerializedFile? directFile) where T : Object
        {
            if (pathId == 0)
            {
                return null;
            }

            if (directFile != null)
            {
                var fromDirect = TryMaterializeFromFile<T>(directFile, pathId);
                if (fromDirect != null)
                {
                    return fromDirect;
                }
            }

            if (ownerFile == null)
            {
                return null;
            }

            var candidateNames = new List<string>();
            var seenNames = new HashSet<string>(StringComparer.Ordinal);
            void AddCandidates(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw))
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

            string? ownerPath = ownerFile.originalPath;
            string? extPath = null;
            if (fileId == 0)
            {
                AddCandidates(ownerFile.fileName);
            }
            else if (fileId > 0 && ownerFile.m_Externals != null && fileId - 1 < ownerFile.m_Externals.Count)
            {
                var ext = ownerFile.m_Externals[fileId - 1];
                if (ext != null)
                {
                    extPath = ext.pathName;
                    AddCandidates(ext.fileName);
                    AddCandidates(ext.pathName);
                    if (_manager.TryFindSerializedFile(ext.fileName, ext.pathName, out var foundSf) && foundSf != null)
                    {
                        var fromFound = TryMaterializeFromFile<T>(foundSf, pathId);
                        if (fromFound != null)
                        {
                            return fromFound;
                        }
                        AddCandidates(foundSf.fileName);
                    }
                }
            }

            for (var i = 0; i < candidateNames.Count; i++)
            {
                var candidate = candidateNames[i];
                SerializedFile? loadedSf = null;
                if (!string.IsNullOrEmpty(ownerPath))
                {
                    var pathComparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                    var leaf = SceneGlbExporter.NormalizeExternalLeafName(candidate);
                    lock (_manager.loadLock)
                    {
                        foreach (var file in _manager.assetsFileList)
                        {
                            if (file == null
                                || (!string.Equals(file.fileName, candidate, StringComparison.OrdinalIgnoreCase)
                                    && !string.Equals(file.fileName, leaf, StringComparison.OrdinalIgnoreCase))
                                || !UnityPlayerScope.MatchesReference(ownerPath, extPath, file.originalPath))
                            {
                                continue;
                            }

                            if (loadedSf != null && !string.Equals(loadedSf.originalPath, file.originalPath, pathComparison))
                            {
                                loadedSf = null;
                                break;
                            }
                            loadedSf = file;
                        }
                    }
                }
                else
                {
                    _manager.TryFindSerializedFile(candidate, null, out loadedSf);
                }

                if (loadedSf != null)
                {
                    var fromLoaded = TryMaterializeFromFile<T>(loadedSf, pathId);
                    if (fromLoaded != null)
                    {
                        return fromLoaded;
                    }
                }

                foreach (var handle in _manager.ProjectIndex.GetHandlesForFile(candidate))
                {
                    if (handle == null || handle.PathID != pathId || handle.Type != expectedType)
                    {
                        continue;
                    }

                    if (!string.IsNullOrEmpty(ownerPath) && !UnityPlayerScope.MatchesReference(ownerPath, extPath, handle.OriginalPath))
                    {
                        continue;
                    }

                    if (handle.RealObject is T existing)
                    {
                        return existing;
                    }

                    if (handle.SourceFile?.reader != null)
                    {
                        var resolved = _manager.ResolveHandle(handle) as T;
                        if (resolved != null)
                        {
                            return resolved;
                        }
                    }

                    if (!string.IsNullOrWhiteSpace(handle.OriginalPath) && File.Exists(handle.OriginalPath))
                    {
                        try
                        {
                            if (_manager.LazyLoading)
                            {
                                _manager.LoadFilesForPreview(handle.OriginalPath);
                            }
                            else
                            {
                                _manager.LoadFiles(handle.OriginalPath);
                            }
                            _manager.WaitForAssetsFileLoaded(candidate, 3000);
                        }
                        catch (Exception ex)
                        {
                            Logger.Warning($"Lazy export resolver could not load '{Path.GetFileName(handle.OriginalPath)}': {ex.Message}");
                        }

                        if (_manager.TryFindSerializedFile(candidate, handle.OriginalPath, out var newlyLoaded) && newlyLoaded != null)
                        {
                            var fromNew = TryMaterializeFromFile<T>(newlyLoaded, pathId);
                            if (fromNew != null)
                            {
                                return fromNew;
                            }
                        }
                    }
                }
            }

            return null;
        }

        private T? TryMaterializeFromFile<T>(SerializedFile file, long pathId) where T : Object
        {
            if (file.TryGetObject(pathId, out var loaded) && loaded is T typed)
            {
                return typed;
            }

            var handle = _manager.ProjectIndex.GetHandle(file, pathId);
            if (handle != null)
            {
                var resolved = _manager.ResolveHandle(handle) as T;
                if (resolved != null)
                {
                    return resolved;
                }
            }

            if (file.reader != null && file.ObjectInfoDic.TryGetValue(pathId, out var info) && info != null)
            {
                try
                {
                    using var localReader = file.reader.Clone();
                    var objReader = new ObjectReader(localReader, file, info);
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
                    return created as T;
                }
                catch (Exception ex)
                {
                    Logger.Warning($"Lazy export resolver failed to materialize {typeof(T).Name} PathID={pathId} from '{file.fileName}': {ex.Message}");
                }
            }

            return null;
        }
    }

    private static void WriteDirectory(string output, CancellationToken token, Action<string> export)
    {
        string? staging = null;
        try
        {
            token.ThrowIfCancellationRequested();
            string destination = Path.TrimEndingDirectorySeparator(Path.GetFullPath(output));
            if (File.Exists(destination))
                throw new IOException($"Output is a file: {destination}");
            var parent = Path.GetDirectoryName(destination) ?? throw new IOException("Output needs a parent directory.");
            staging = Path.Combine(parent, ".assetstudio-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(staging);
            export(staging);
            token.ThrowIfCancellationRequested();
            PublishDirectory(staging, destination);
        }
        finally
        {
            if (staging != null && Directory.Exists(staging))
                Directory.Delete(staging, recursive: true);
        }
    }

    private static void PublishDirectory(string staging, string destination)
    {
        if (!Directory.Exists(destination))
        {
            Directory.Move(staging, destination);
            return;
        }
        var moved = new Stack<(string Source, string Target, bool Directory)>();
        try
        {
            foreach (var entry in new DirectoryInfo(staging).GetFileSystemInfos())
            {
                var target = Path.Combine(destination, entry.Name);
                if (entry is DirectoryInfo) Directory.Move(entry.FullName, target);
                else File.Move(entry.FullName, target);
                moved.Push((entry.FullName, target, entry is DirectoryInfo));
            }
        }
        catch
        {
            foreach (var entry in moved)
            {
                if (entry.Directory) Directory.Move(entry.Target, entry.Source);
                else File.Move(entry.Target, entry.Source);
            }
            throw;
        }
    }
}
