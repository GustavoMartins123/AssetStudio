using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Performance;
using static AssetStudio.ImportHelper;

namespace AssetStudio;

internal sealed class AssetLoadPipeline
{
    private readonly AssetsManager manager;
    private readonly AssetLoadQueue queue;
    private readonly CatalogDependencyLoader catalog;
    private readonly AssetReferenceLinker linker;
    private readonly AssetObjectReader objects;

    internal AssetLoadPipeline(AssetsManager manager)
    {
        this.manager = manager;
        queue = new AssetLoadQueue(manager);
        catalog = new CatalogDependencyLoader(manager, queue);
        linker = new AssetReferenceLinker(manager);
        objects = new AssetObjectReader(manager);
    }

    internal Task<AssetOperationResult<int>> FilesAsync(
        string?[] files, CancellationToken cancellationToken,
        bool structured = false, bool highPriority = false, bool connections = false,
        bool includeCatalogDependenciesWhenLazy = false, bool? lazyBlockDecompression = null)
    {
        long generation = manager.SessionGeneration;
        if (cancellationToken.IsCancellationRequested)
            return BeforeStart("File load was canceled before starting.", null, generation, structured, cancellationToken);

        manager.ResetLoadRunState();
        var inputs = files?.Where(static f => !string.IsNullOrWhiteSpace(f)).Select(static f => f!).ToArray();
        if (inputs == null || inputs.Length == 0)
            return Task.FromResult(AssetOperationResult<int>.Succeeded(0));

        manager.InferProjectRoot(AssetInputDiscovery.TryGetPhysicalDirectory(inputs[0]), generation);
        // Lazy previews avoid rescanning the directory on each click. Cold indexing merges the parts.
        if (!manager.LazyLoading || !highPriority || inputs.Any(static f => f.EndsWith(".split0", StringComparison.OrdinalIgnoreCase)))
        {
            foreach (var dir in AssetInputDiscovery.SplitDirectories(inputs, onlySplitFiles: connections))
            {
                if (cancellationToken.IsCancellationRequested || manager.SessionGeneration != generation)
                    return BeforeStart("File load was canceled before opening files.", null, generation, structured, cancellationToken);
                MergeSplitAssets(dir);
            }
        }
        var paths = ProcessingSplitFiles(inputs);
        return ExecuteAsync(paths, generation, cancellationToken, structured, highPriority,
            allowCatalog: !connections && (!manager.LazyLoading || includeCatalogDependenciesWhenLazy),
            allowCascade: !connections && !manager.LazyLoading, connections: connections,
            folder: false, lazyBlocks: lazyBlockDecompression ?? manager.LazyLoading);
    }

    internal Task<AssetOperationResult<int>> FolderAsync(string path, CancellationToken cancellationToken, bool structured)
    {
        long generation = manager.SessionGeneration;
        if (cancellationToken.IsCancellationRequested)
            return BeforeStart("Folder load was canceled before starting.", path, generation, structured, cancellationToken);

        if (structured && (string.IsNullOrWhiteSpace(path) || !Directory.Exists(path)))
        {
            var diagnostic = new AssetDiagnostic(AssetDiagnosticCode.ReadFailed, AssetOperationStage.Read,
                AssetDiagnosticSeverity.Error, $"Folder '{path}' does not exist.", FilePath: path);
            manager.RecordDiagnostic(diagnostic);
            return Task.FromResult(AssetOperationResult<int>.Failed(diagnostic, value: 0));
        }

        manager.ResetLoadRunState();
        var fullPath = Path.GetFullPath(path);
        manager.InferProjectRoot(fullPath, generation, folder: true);
        var scanPath = structured ? fullPath : path;
        string[] paths;
        try
        {
            if (manager.SessionGeneration != generation)
                throw new OperationCanceledException();
            cancellationToken.ThrowIfCancellationRequested();
            paths = AssetInputDiscovery.EnumerateFolder(scanPath, cancellationToken, mergeSplitAssets: true);
        }
        catch (OperationCanceledException)
        {
            return BeforeStart(structured ? "Folder load was canceled before scanning directory."
                : "Folder load was canceled before enumerating files.", scanPath, generation, structured, cancellationToken);
        }
        return ExecuteAsync(paths, generation, cancellationToken, structured,
            highPriority: false, allowCatalog: false, allowCascade: false, connections: false,
            folder: true, lazyBlocks: manager.LazyLoading);
    }

    private Task<AssetOperationResult<int>> BeforeStart(string reason, string? path, long generation,
        bool structured, CancellationToken cancellationToken)
    {
        var diagnostic = new AssetDiagnostic(AssetDiagnosticCode.OperationCanceled, AssetOperationStage.Read,
            AssetDiagnosticSeverity.Info, reason, FilePath: path);
        if (manager.SessionGeneration == generation)
            manager.RecordDiagnostic(diagnostic);
        if (!structured)
            cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(AssetOperationResult<int>.Canceled(new[] { diagnostic }, value: 0));
    }

    private async Task<AssetOperationResult<int>> ExecuteAsync(
        string[] files, long generation, CancellationToken cancellationToken, bool structured, bool highPriority,
        bool allowCatalog, bool allowCascade, bool connections, bool folder, bool lazyBlocks)
    {
        manager.SetSkippedExternalCount(generation, 0);
        bool explicitFiles = structured && !folder;
        var context = new LoadContext(files.Length,
            allowExternalCascadeGuard: allowCascade, serializedFilesOnly: connections,
            skipDecompressionCache: connections, lazyBlockDecompression: lazyBlocks,
            limits: manager.ReaderLimits, cancellationToken: cancellationToken, sessionGeneration: generation,
            trackExplicitUnsupportedFiles: explicitFiles,
            allowCompanionResourceFiles: structured && (folder || files.Length > 1),
            explicitInputPaths: explicitFiles
                ? new HashSet<string>(files.Select(AssetsManager.NormalizeInputPathKey),
                    OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
                : null,
            onDiagnostic: d => manager.RecordDiagnosticIfCurrent(generation, d),
            loggerOverride: manager.InstanceLogger,
            typeTreeStore: manager.TypeTreeStore)
        {
            ReportFailures = !structured && manager.ReportInputFailures,
            SuppressInfoLogs = highPriority || connections,
            ExplicitInput = !folder && !connections && files.Length == 1
                ? AssetsManager.NormalizeInputPathKey(files[0]) : null
        };
        context.OnLoadError = d => manager.ReportFileReadFailure(context, d);
        context.EnqueueInputs(files);
        manager.ResetProgress();

        int completedCount = 0;
        int IncrementCompleted() => Interlocked.Increment(ref completedCount);
        int threads = manager.LazyLoading
            ? AssetLoadConcurrency.GetConfiguredThreadCountOrDefault("ASSETSTUDIO_LAZY_LOAD_THREADS", AssetLoadConcurrency.DefaultLazyLoadThreadCount)
            : AssetsManager.GetConfiguredThreadCount("ASSETSTUDIO_LOAD_THREADS", AssetsManager.DefaultLoadThreadRatio);
        var hub = PerformanceMetricsHub.Default;
        bool trackPerf = hub.IsDetailedCollectionEnabled;
        using var opScope = trackPerf ? hub.BeginOperationScope(PerformanceOperationKind.Load) : null;
        long totalStart = trackPerf ? Stopwatch.GetTimestamp() : 0;

        var stage = AssetOperationStage.Read;
        try
        {
            long decompStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
            await queue.DrainLoadQueueAsync(context, highPriority, threads, IncrementCompleted).ConfigureAwait(false);
            manager.ThrowIfCanceledOrSuperseded(context);
            if (allowCatalog && manager.AutoLoadCatalogDependencies && !manager.EffectiveShouldStopLoading)
            {
                await catalog.ResolveAndLoadAutoDependenciesAsync(files, context, highPriority, threads, IncrementCompleted).ConfigureAwait(false);
                manager.ThrowIfCanceledOrSuperseded(context);
            }
            if (trackPerf)
            {
                hub.RecordLoadDuration(PerformanceLoadStage.Decompression, Stopwatch.GetElapsedTime(decompStart).TotalMilliseconds);
            }

            if (context.FirstLoadError is { } error)
                throw error;
            int skipped = context.SkippedExternalFiles.Count;
            manager.SetSkippedExternalCount(generation, skipped);
            if (skipped > 0)
                manager.LogInfo($"Skipped {skipped} external .assets dependency file(s) due to cascade settings.", context);

            stage = AssetOperationStage.Decoding;
            long objectLoadStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
            await objects.ReadAssetsAsync(highPriority, context).ConfigureAwait(false);
            if (trackPerf)
            {
                hub.RecordLoadDuration(PerformanceLoadStage.ObjectLoad, Stopwatch.GetElapsedTime(objectLoadStart).TotalMilliseconds);
            }
            if (!manager.LazyLoading)
            {
                manager.ThrowIfCanceledOrSuperseded(context);
                stage = AssetOperationStage.ReferenceResolution;
                long structStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
                linker.ProcessAssets(context);
                if (trackPerf)
                {
                    hub.RecordLoadDuration(PerformanceLoadStage.StructureBuild, Stopwatch.GetElapsedTime(structStart).TotalMilliseconds);
                }
                manager.ThrowIfCanceledOrSuperseded(context);
            }
            else
            {
                manager.ThrowIfCanceledOrSuperseded(context);
                manager.LogInfo("Ready", context);
            }
            // A completed partial load deliberately keeps its valid files. An exception aborts the operation.
            if (!structured)
            {
                manager.Resources.Commit(context);
                return AssetOperationResult<int>.Succeeded(0);
            }
            var result = AssetLoadDiagnostics.Complete(context);
            if (result.Status is AssetOperationStatus.Failed or AssetOperationStatus.UnsupportedFormat)
                manager.Files.Rollback(context);
            else
                manager.Resources.Commit(context);
            return result;
        }
        catch (OperationCanceledException)
        {
            manager.Files.Rollback(context);
            if (!context.Diagnostics.Any(static d => d.Code == AssetDiagnosticCode.OperationCanceled))
            {
                var reason = manager.IsGenerationStale(context) ? "Load operation was superseded by a newer session."
                    : !structured && stage == AssetOperationStage.Decoding ? "Asset reading was canceled."
                    : !structured && stage == AssetOperationStage.ReferenceResolution ? "Asset processing was canceled."
                    : "Load operation was canceled.";
                context.AddDiagnostic(new AssetDiagnostic(AssetDiagnosticCode.OperationCanceled, stage,
                    AssetDiagnosticSeverity.Info, reason));
            }
            if (!structured && cancellationToken.IsCancellationRequested)
                throw;
            return AssetOperationResult<int>.Canceled(context.Diagnostics.ToArray(), value: 0);
        }
        catch
        {
            manager.Files.Rollback(context);
            throw;
        }
        finally
        {
            if (trackPerf)
            {
                hub.RecordLoadDuration(PerformanceLoadStage.TotalProjectOpen, Stopwatch.GetElapsedTime(totalStart).TotalMilliseconds);
            }
        }
    }
}
