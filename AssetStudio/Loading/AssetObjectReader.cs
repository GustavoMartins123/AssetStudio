using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text;
using System.Threading.Tasks;
using AssetStudio.Scheduling;
using static AssetStudio.AssetsManager;

namespace AssetStudio;

internal sealed class AssetObjectReader(AssetsManager manager)
{
    private readonly LazyAssetIndexer lazy = new(manager);

    internal List<SerializedFile> ClaimUnprocessedFiles(IEnumerable<SerializedFile> files)
    {
        var result = new List<SerializedFile>();
        lock (manager.loadLock)
        {
            foreach (var assetsFile in files)
            {
                if (assetsFile == null || assetsFile.IsProcessed)
                {
                    continue;
                }

                assetsFile.IsProcessed = true;
                result.Add(assetsFile);
            }
        }

        return result;
    }

    internal async System.Threading.Tasks.Task ReadAssetsAsync(bool highPriority, LoadContext context)
    {
        manager.ResolveExternalTypeTrees(context.LoadedAssetsFiles, context);
        var filesForRead = context.LoadedAssetsFiles.ToArray();
        var filesToRead = ClaimUnprocessedFiles(filesForRead);
        if (filesToRead.Count == 0)
        {
            return;
        }

        manager.LogInfo("Read assets...", context);

        var progressCount = filesToRead.Sum(x => x.m_Objects.Count);
        int progressValue = 0;
        int errorCount = 0;
        manager.ResetProgress();

        var budget = manager.MemoryBudget;
        var workPriority = highPriority ? WorkPriority.Interactive : WorkPriority.Batch;
        var coordPriority = highPriority ? WorkloadPriority.Interactive : WorkloadPriority.Normal;

        if (manager.LazyLoading)
        {
            await ReadLazyAsync(filesToRead, highPriority, context, progressCount).ConfigureAwait(false);
            return;
        }

        var configuredEagerReadThreads = GetConfiguredThreadCount("ASSETSTUDIO_READ_THREADS", DefaultReadThreadRatio);
        var coordinatedEagerReadThreads = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.CpuBound,
            coordPriority,
            configuredEagerReadThreads);
        var eagerDop = budget != null
            ? Math.Max(1, Math.Min(coordinatedEagerReadThreads, budget.EffectiveMaxCpuConcurrency))
            : coordinatedEagerReadThreads;
        var parallelOptions = new System.Threading.Tasks.ParallelOptions
        {
            MaxDegreeOfParallelism = eagerDop,
            CancellationToken = context.CancellationToken
        };

        foreach (var assetsFile in filesToRead)
        {
            if (manager.IsCanceledOrSuperseded(context))
            {
                break;
            }

            var localObjects = new Object?[assetsFile.m_Objects.Count];

            System.Threading.Tasks.Parallel.For(
                0,
                assetsFile.m_Objects.Count,
                parallelOptions,
                () => assetsFile.reader.Clone(),
                (objectIndex, state, localReader) =>
                {
                    var objectInfo = assetsFile.m_Objects[objectIndex];
                    if (manager.EffectiveShouldStopLoading || manager.IsCanceledOrSuperseded(context))
                    {
                        state.Stop();
                        return localReader;
                    }

                    if ((Volatile.Read(ref progressValue) & 0xff) == 0)
                    {
                        manager.ThrowIfMemoryPressureTooHighForInstance("reading assets");
                    }

                    if (manager.EffectiveShouldStopLoading || manager.IsCanceledOrSuperseded(context))
                    {
                        state.Stop();
                        return localReader;
                    }

                    var objectReader = new ObjectReader(localReader, assetsFile, objectInfo);
                    try
                    {
                        Object obj = CreateObjectFromReader(objectReader);
                        obj.DetachTemporaryReader();
                        localObjects[objectIndex] = obj;
                    }
                    catch (Exception e)
                    {
                        var errCount = Interlocked.Increment(ref errorCount);
                        if (errCount <= 100)
                        {
                            context.AddDiagnostic(AssetLoadDiagnostics.FromException(
                                e,
                                filePath: assetsFile.originalPath ?? assetsFile.fullName,
                                defaultStage: AssetOperationStage.Decoding,
                                objectPathId: objectInfo.m_PathID,
                                assetType: objectReader.type,
                                engineVersion: string.IsNullOrWhiteSpace(assetsFile.unityVersion) ? null : assetsFile.unityVersion,
                                byteOffset: objectInfo.byteStart));

                            var sb = new StringBuilder();
                            sb.AppendLine("Unable to load object")
                                .AppendLine($"Assets {assetsFile.fileName}")
                                .AppendLine($"Path {assetsFile.originalPath}")
                                .AppendLine($"Type {objectReader.type}")
                                .AppendLine($"PathID {objectInfo.m_PathID}");

                            if (objectInfo.serializedType?.m_Type?.m_Nodes != null)
                            {
                                sb.AppendLine("TypeTree Dump:");
                                foreach (var node in objectInfo.serializedType.m_Type.m_Nodes)
                                {
                                    sb.AppendLine($"[{node.m_Level}] {node.m_Type} {node.m_Name}");
                                }
                            }

                            if (errCount <= 20)
                            {
                                try
                                {
                                    objectReader.Reset();
                                    int bytesToRead = (int)Math.Min((long)objectInfo.byteSize, 1024L);
                                    var rawBytes = objectReader.ReadBytes(bytesToRead);
                                    var hexDump = BitConverter.ToString(rawBytes).Replace("-", " ");
                                    sb.AppendLine($"Raw Object Bytes (first {bytesToRead} bytes):");
                                    sb.AppendLine(hexDump);
                                }
                                catch (Exception ex2)
                                {
                                    sb.AppendLine($"Failed to dump bytes: {ex2.Message}");
                                }
                            }

                            sb.Append(e);
                            manager.LogError(sb.ToString());
                        }
                        else if (errCount == 101)
                        {
                            manager.LogError("Too many errors encountered. Further error details are suppressed to maintain stability.");
                        }
                    }

                    var currentProgress = Interlocked.Increment(ref progressValue);
                    manager.ReportProgress(currentProgress, progressCount);

                    return localReader;
                },
                localReader => localReader.Dispose()
            );

            if (manager.IsCanceledOrSuperseded(context))
            {
                break;
            }

            foreach (var obj in localObjects)
            {
                if (obj != null)
                {
                    assetsFile.AddObject(obj);
                }
            }
        }
    }

    private async Task ReadLazyAsync(List<SerializedFile> files, bool highPriority, LoadContext context, int progressCount)
    {
        var budget = manager.MemoryBudget;
        var workPriority = highPriority ? WorkPriority.Interactive : WorkPriority.Batch;
        var coordPriority = highPriority ? WorkloadPriority.Interactive : WorkloadPriority.Normal;
        var threads = AssetLoadConcurrency.GetConfiguredThreadCountOrDefault(
            "ASSETSTUDIO_LAZY_READ_THREADS", AssetLoadConcurrency.DefaultLazyReadThreadCount);
        int coordinatedThreads = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.CpuBound,
            coordPriority,
            threads);
        int parallelism = highPriority
            ? 1
            : budget == null
                ? Math.Max(1, coordinatedThreads)
                : Math.Max(1, Math.Min(coordinatedThreads, budget.EffectiveMaxCpuConcurrency));
        using var gateLease = highPriority ? null : manager.Concurrency.GetLazyReadGate(threads);
        var gate = gateLease?.Semaphore;
        int progressValue = 0;
        void OnRecord() => manager.ReportProgress(Interlocked.Increment(ref progressValue), progressCount);

        // Keep uncommitted metadata outside the shared arena. A canceled prefix would otherwise
        // be mistaken for a complete cached file on the next open.
        var pending = new LazyAssetIndexer.Batch?[files.Count];
        using var semaphore = new SemaphoreSlim(parallelism);
        async Task ReadFile(int index)
        {
            await semaphore.WaitAsync(context.CancellationToken).ConfigureAwait(false);
            bool entered = false;
            try
            {
                if (gate != null)
                {
                    try
                    {
                        await gate.WaitAsync(context.CancellationToken).ConfigureAwait(false);
                        entered = true;
                    }
                    catch (ObjectDisposedException) when (manager.IsDisposed)
                    {
                        return;
                    }
                }
                using var cpuSlot = budget == null ? null : await budget.AcquireCpuSlotAsync(workPriority, context.CancellationToken).ConfigureAwait(false);
                pending[index] = await lazy.ScanAsync(files[index], context, highPriority, OnRecord).ConfigureAwait(false);
            }
            finally
            {
                if (entered)
                {
                    try { gate!.Release(); } catch (ObjectDisposedException) { }
                }
                semaphore.Release();
            }
        }

        var tasks = new Task[files.Count];
        try
        {
            for (int i = 0; i < files.Count; i++)
            {
                tasks[i] = ReadFile(i);
            }
            await Task.WhenAll(tasks).ConfigureAwait(false);
            lazy.Publish(pending, context);
        }
        finally
        {
            for (int i = 0; i < pending.Length; i++)
            {
                pending[i]?.Dispose();
                pending[i] = null;
            }
        }
    }
}
