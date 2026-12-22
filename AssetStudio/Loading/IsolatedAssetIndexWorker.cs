using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using static AssetStudio.ImportHelper;

namespace AssetStudio;

internal sealed class IsolatedAssetIndexWorker(AssetsManager manager)
{
    private readonly LazyAssetIndexer index = new(manager);
    private readonly AssetObjectReader reader = new(manager);

    internal async System.Threading.Tasks.Task IndexSingleFileInWorkerAsync(string filePath, bool highPriority = false, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        if (!manager.LazyLoading)
        {
            await manager.LoadFilesAsync(highPriority, new[] { filePath }, cancellationToken).ConfigureAwait(false);
            return;
        }

        long generation = manager.SessionGeneration;
        if (string.IsNullOrEmpty(manager.ProjectRoot))
            manager.InferProjectRoot(AssetInputDiscovery.TryGetPhysicalDirectory(filePath), generation);

        var toReadFiles = ProcessingSplitFiles(new[] { filePath });
        if (toReadFiles.Length == 0)
        {
            return;
        }

        var context = new LoadContext(
            toReadFiles.Length,
            isolateStreams: true,
            limits: manager.ReaderLimits,
            cancellationToken: cancellationToken,
            sessionGeneration: generation,
            onDiagnostic: d => manager.RecordDiagnosticIfCurrent(generation, d),
            loggerOverride: manager.InstanceLogger,
            typeTreeStore: manager.TypeTreeStore);
        context.OnLoadError = d => manager.ReportFileReadFailure(context, d);
        context.EnqueueInputs(toReadFiles);

        LazyAssetIndexer.Batch?[] batches = [];
        try
        {
            while (context.Queue.TryDequeue(out var nextFile))
            {
                await manager.YieldForUserInteractionIfNeededAsync(highPriority, cancellationToken).ConfigureAwait(false);
                if (cancellationToken.IsCancellationRequested || manager.EffectiveShouldStopLoading)
                {
                    break;
                }

                manager.ThrowIfMemoryPressureTooHighForInstance("loading files");
                if (manager.EffectiveShouldStopLoading)
                {
                    break;
                }

                try
                {
                    AssetContainerLoader.LoadFile(manager, nextFile, context);
                }
                catch (OperationCanceledException) when (manager.IsGenerationStale(context))
                {
                    return;
                }
                catch (Exception ex)
                {
                    bool alreadyRecorded = DiagnosticExceptionClassifier.IsRecorded(ex);
                    DiagnosticExceptionClassifier.MarkRecorded(ex);
                    if (!alreadyRecorded)
                    {
                        manager.LogError($"Error loading file {nextFile}: {DiagnosticExceptionClassifier.FormatCompactSummary(ex)}", ex);
                        manager.ReportFileReadFailure(context, AssetLoadDiagnostics.FromException(ex, nextFile, AssetOperationStage.Read));
                    }
                }
            }

            manager.ThrowIfCanceledOrSuperseded(context);
            manager.ResolveExternalTypeTrees(context.LoadedAssetsFiles, context);
            var files = reader.ClaimUnprocessedFiles(context.LoadedAssetsFiles);
            batches = new LazyAssetIndexer.Batch?[files.Count];
            var notify = manager.OnLazySerializedFileIndexed;
            for (int i = 0; i < files.Count; i++)
            {
                batches[i] = await index.ScanAsync(files[i], context, highPriority, progress: null,
                    collectMetadata: notify != null).ConfigureAwait(false);
            }
            index.Publish(batches, context);
            if (notify != null)
            {
                foreach (var batch in batches)
                {
                    if (manager.EffectiveShouldStopLoading || manager.IsGenerationStale(context))
                        break;
                    if (batch == null)
                        continue;
                    try { notify(batch.File, batch.Bundle, batch.Settings, batch.HasGameObjects); }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        Logger.Warning($"Optional lazy index metadata callback failed for '{batch.File.fileName}': {ex.Message}");
                    }
                }
            }
        }
        catch (OperationCanceledException) when (manager.IsGenerationStale(context))
        {
            // The new session owns its own index.
        }
        catch (ObjectDisposedException) when (manager.IsGenerationStale(context))
        {
            // Clear() disposed the previous session's readers before Clone().
        }
        finally
        {
            try
            {
                foreach (var batch in batches)
                    batch?.Dispose();
            }
            finally
            {
                manager.Files.ReleaseIsolatedContextKeepIndex(context);
            }
        }
    }
}
