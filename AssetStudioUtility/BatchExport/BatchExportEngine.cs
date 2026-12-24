#nullable enable
using System;
using System.Buffers;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Interchange;
using AssetStudio.Performance;
using AssetStudio.Security;
using AssetStudio.SpecializedExport;

namespace AssetStudio.BatchExport
{
    public readonly record struct BatchExportProgress(
        int ProcessedCount,
        int TotalCount,
        string CurrentAssetName,
        string CurrentAssetType,
        BatchEntryStatus? LastStatus);

    public sealed class BatchExportRequest
    {
        public string InputPath { get; init; } = string.Empty;
        public string OutputDirectory { get; init; } = string.Empty;
        public string? ManifestPath { get; init; }
        public IBatchDependencyResolver? DependencyResolver { get; init; }
        public TextWriter? ProgressWriter { get; init; }
        public TextWriter? ErrorWriter { get; init; }
        public Action<BatchExportProgress>? ProgressCallback { get; init; }
        public CancellationToken CancellationToken { get; init; } = CancellationToken.None;
    }

    public sealed class BatchExportResult
    {
        public BatchExportManifest Manifest { get; init; } = new();
        public string? ManifestFilePath { get; init; }
        public ExportOutcomeStatus OutcomeStatus { get; init; }
        public long ElapsedMs { get; init; }
        public bool WasCancelled { get; init; }
    }

    /// <summary>
    /// Deterministic, resumable, streaming batch export engine shared by AssetStudio.UseCases, CLI, and GUI.
    /// </summary>
    public sealed class BatchExportEngine
    {
        private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
        private static readonly object s_globalPipelineLock = new();
        private static readonly List<ByteBackpressureGate> s_activePipelineGates = new();
        private static long s_globalCompletedPeakInFlightBytes;
        private static long s_globalCompletedBackpressureWaitCount;

        public static (long InFlightBytes, long PeakInFlightBytes, long BackpressureWaits) GetGlobalPipelineTelemetry()
        {
            long inFlight = 0;
            long peak = Interlocked.Read(ref s_globalCompletedPeakInFlightBytes);
            long waits = Interlocked.Read(ref s_globalCompletedBackpressureWaitCount);

            lock (s_globalPipelineLock)
            {
                for (int i = 0; i < s_activePipelineGates.Count; i++)
                {
                    var gate = s_activePipelineGates[i];
                    inFlight += gate.InFlightBytes;
                    long activePeak = gate.PeakInFlightBytes;
                    if (activePeak > peak)
                    {
                        peak = activePeak;
                    }
                    waits += gate.BackpressureWaitCount;
                }
            }

            return (inFlight, peak, waits);
        }

        private static void RegisterGlobalActivePipelineGate(ByteBackpressureGate gate)
        {
            lock (s_globalPipelineLock)
            {
                s_activePipelineGates.Add(gate);
            }
        }

        private static void UnregisterGlobalActivePipelineGate(ByteBackpressureGate gate)
        {
            lock (s_globalPipelineLock)
            {
                s_activePipelineGates.Remove(gate);
            }

            RecordGlobalCompletedPeakInFlightBytes(gate.PeakInFlightBytes);
            Interlocked.Add(ref s_globalCompletedBackpressureWaitCount, gate.BackpressureWaitCount);
        }

        private static void RecordGlobalCompletedPeakInFlightBytes(long candidatePeak)
        {
            while (true)
            {
                long current = Interlocked.Read(ref s_globalCompletedPeakInFlightBytes);
                if (candidatePeak <= current)
                {
                    return;
                }
                if (Interlocked.CompareExchange(ref s_globalCompletedPeakInFlightBytes, candidatePeak, current) == current)
                {
                    return;
                }
            }
        }

        public static readonly IReadOnlyList<ClassIDType> AllSupportedTypes = new[]
        {
            ClassIDType.Texture2D,
            ClassIDType.Texture2DArray,
            ClassIDType.Cubemap,
            ClassIDType.TextAsset,
            ClassIDType.Mesh,
            ClassIDType.Sprite,
            ClassIDType.SpriteAtlas,
            ClassIDType.AudioClip,
            ClassIDType.Font,
            ClassIDType.Shader,
            ClassIDType.ComputeShader,
            ClassIDType.MonoBehaviour,
            ClassIDType.VideoClip,
            ClassIDType.AnimationClip,
            ClassIDType.Animator,
            ClassIDType.Material,
            ClassIDType.Avatar,
            ClassIDType.AnimatorController,
            ClassIDType.AnimatorOverrideController
        };

        private static readonly HashSet<ClassIDType> SupportedTypeSet = new(AllSupportedTypes);

        private readonly AssetsManager _assetsManager;
        private readonly ExportPreset _preset;
        private readonly ConcurrentDictionary<string, string> _sourceFileSha256Cache = new(StringComparer.OrdinalIgnoreCase);
        private readonly object _engineInitLock = new();
        private AssemblyLoader? _assemblyLoader;
        private Dictionary<uint, string>? _bonePathHash;
        private Dictionary<uint, string>? _morphChannelNames;
        private WeakReference<ByteBackpressureGate>? _activeBackpressureGate;
        private long _completedPeakInFlightBytes;
        private long _completedBackpressureWaitCount;

        public long ActiveBackpressureInFlightBytes
        {
            get
            {
                var gateRef = Volatile.Read(ref _activeBackpressureGate);
                return gateRef != null && gateRef.TryGetTarget(out var gate) ? gate.InFlightBytes : 0;
            }
        }

        public long PeakBackpressureInFlightBytes
        {
            get
            {
                long peak = Interlocked.Read(ref _completedPeakInFlightBytes);
                var gateRef = Volatile.Read(ref _activeBackpressureGate);
                if (gateRef != null && gateRef.TryGetTarget(out var gate))
                {
                    long activePeak = gate.PeakInFlightBytes;
                    if (activePeak > peak)
                    {
                        peak = activePeak;
                    }
                }
                return peak;
            }
        }

        public long BackpressureWaitCount
        {
            get
            {
                long waits = Interlocked.Read(ref _completedBackpressureWaitCount);
                var gateRef = Volatile.Read(ref _activeBackpressureGate);
                if (gateRef != null && gateRef.TryGetTarget(out var gate))
                {
                    waits += gate.BackpressureWaitCount;
                }
                return waits;
            }
        }

        private void RecordCompletedPeakInFlightBytes(long candidatePeak)
        {
            while (true)
            {
                long current = Interlocked.Read(ref _completedPeakInFlightBytes);
                if (candidatePeak <= current)
                {
                    return;
                }
                if (Interlocked.CompareExchange(ref _completedPeakInFlightBytes, candidatePeak, current) == current)
                {
                    return;
                }
            }
        }

        public BatchExportEngine(AssetsManager assetsManager, ExportPreset preset)
        {
            _assetsManager = assetsManager ?? throw new ArgumentNullException(nameof(assetsManager));
            _preset = (preset ?? throw new ArgumentNullException(nameof(preset))).Clone();
            _preset.EnsureValid();
        }

        private sealed class BatchRunContext : IDisposable
        {
            public readonly SharedExportAssetCache SharedCache;
            public readonly ConcurrentDictionary<SerializedFile, object> SourceFileLocks = new(ReferenceEqualityComparer.Instance);
            public readonly object NormalMapLock = new();
            public bool NormalMapsLoaded;

            public BatchRunContext(SharedExportAssetCache sharedCache)
            {
                SharedCache = sharedCache;
            }

            public object GetSourceFileLock(SerializedFile file) =>
                SourceFileLocks.GetOrAdd(file, static _ => new object());

            public void Dispose()
            {
                SharedCache.Dispose();
            }
        }

        private sealed class CanonicalItemPlan
        {
            public required AssetHandle Handle { get; init; }
            public required string SourceKey { get; init; }
            public string BaseName { get; init; } = string.Empty;
            public string Extension { get; init; } = string.Empty;
            public bool IsSkipped { get; init; }
            public string? SkipCode { get; init; }
            public string? SkipMessage { get; init; }
            public Exception? PlanError { get; init; }
            public ResolvedExportPath? ResolvedPath { get; set; }
            public string[]? SliceNames { get; init; }
            public ResolvedExportPath[]? SlicePaths { get; set; }
            public bool AudioCanStreamDirect { get; init; }
            public bool WasResolvedForPlan { get; init; }
            public bool DeferMissingAssemblyCheck { get; init; }
            public string SourceSha256 { get; set; } = string.Empty;
        }

        private sealed class StagedFileCommit : IDisposable
        {
            public string? TempPath;
            public string FinalPath = string.Empty;
            public string? StagingDir;
            public List<string>? UncommittedSideFiles;
            public Action<string, string, List<BatchCompanionArtifact>>? WriteCompanionsAfterCommit;
            public required BatchExportManifestEntry Entry { get; init; }
            public bool Committed;

            public void Dispose()
            {
                if (Committed)
                {
                    return;
                }

                if (!string.IsNullOrEmpty(TempPath))
                {
                    TryDeleteFile(TempPath);
                    TempPath = null;
                }

                if (!string.IsNullOrEmpty(StagingDir))
                {
                    TryDeleteDirectory(StagingDir);
                    StagingDir = null;
                }

                if (UncommittedSideFiles != null)
                {
                    for (int i = 0; i < UncommittedSideFiles.Count; i++)
                    {
                        TryDeleteFile(UncommittedSideFiles[i]);
                    }
                    UncommittedSideFiles = null;
                }
            }
        }

        private sealed class StagedAssetResult : IDisposable
        {
            public required int CanonicalIndex { get; init; }
            public required string AssetName { get; init; }
            public required string AssetType { get; init; }
            public required List<StagedFileCommit> Items { get; init; }
            public bool Disposed;

            public void Dispose()
            {
                if (Disposed)
                {
                    return;
                }

                Disposed = true;
                for (int i = 0; i < Items.Count; i++)
                {
                    Items[i].Dispose();
                }
            }
        }

        private SharedExportAssetCache CreateRunAssetCache()
        {
            if (_assetsManager.MemoryBudget != null)
            {
                return new SharedExportAssetCache(_assetsManager.MemoryBudget, fractionOfExportBudget: 0.25);
            }

            GCMemoryInfo gcInfo = GC.GetGCMemoryInfo();
            long available = gcInfo.TotalAvailableMemoryBytes > 0
                ? gcInfo.TotalAvailableMemoryBytes
                : 256L * 1024 * 1024;
            return new SharedExportAssetCache(Math.Max(1L, available / 8));
        }

        public BatchExportResult Execute(BatchExportRequest request)
        {
            ArgumentNullException.ThrowIfNull(request);
            if (string.IsNullOrWhiteSpace(request.OutputDirectory))
            {
                throw new ArgumentException("OutputDirectory is required.", nameof(request));
            }

            var sw = Stopwatch.StartNew();
            var perfHub = PerformanceMetricsHub.Default;
            bool trackPerf = perfHub.IsDetailedCollectionEnabled;
            using var exportScope = trackPerf ? perfHub.BeginOperationScope(PerformanceOperationKind.Export) : null;
            long totalExportStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
            int totalExportedForPerf = 0;
            try
            {
            string fullOutputRoot = Path.GetFullPath(request.OutputDirectory);
            string manifestPath = !string.IsNullOrWhiteSpace(request.ManifestPath)
                ? Path.GetFullPath(request.ManifestPath)
                : SafePathGuard.ResolveSafePath(fullOutputRoot, _preset.Execution.ManifestFileName);
            SafePathGuard.ValidateWritableOutputPath(
                manifestPath,
                rootDirectory: string.IsNullOrWhiteSpace(request.ManifestPath) ? fullOutputRoot : null);

            string optionsFingerprint = _preset.ComputeOptionsFingerprint();
            bool dryRun = _preset.Execution.DryRun;
            bool resumeEnabled = _preset.Execution.ResumeEnabled
                && _preset.Execution.OverwritePolicy != ExportOverwritePolicy.OverwriteAll;

            BatchExportManifest? previousManifest = resumeEnabled
                ? BatchExportManifest.TryLoadFromFile(manifestPath)
                : null;

            bool canReusePreviousManifest = previousManifest != null
                && string.Equals(previousManifest.OptionsFingerprint, optionsFingerprint, StringComparison.Ordinal);

            var previousByKey = BuildPreviousEntryLookup(canReusePreviousManifest ? previousManifest : null);

            long discoveryStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
            var matchedHandles = ExportFilterEvaluator.SelectHandles(
                _assetsManager,
                _preset.Filter,
                request.DependencyResolver,
                SupportedTypeSet);
            if (trackPerf)
            {
                perfHub.RecordExportDuration(PerformanceExportStage.Discovery, Stopwatch.GetElapsedTime(discoveryStart).TotalMilliseconds);
            }

            var resolver = new ExportPathResolver(fullOutputRoot, _preset.PathLayout);
            var entries = new List<BatchExportManifestEntry>(matchedHandles.Count);

            int exportedCount = 0;
            int resumedSkippedCount = 0;
            int skippedCount = 0;
            int failedCount = 0;
            int plannedCount = 0;
            int collisionCount = 0;
            int formatLossCount = 0;
            int modelsValidatedCount = 0;
            int modelsValidCount = 0;
            int modelsInvalidCount = 0;
            int companionArtifactCount = 0;
            int checkpointCount = 0;
            int completedSinceCheckpoint = 0;
            int processedCount = 0;
            bool wasCancelled = false;
            bool stopEarly = false;

            var identity = ExportBuildIdentity.Resolve(typeof(BatchExportEngine).Assembly);
            string createdUtc = previousManifest?.CreatedUtc ?? DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            string normalizedInputPath = string.IsNullOrWhiteSpace(request.InputPath) ? string.Empty : Path.GetFullPath(request.InputPath);
            int checkpointInterval = _preset.Execution.ManifestCheckpointInterval;

            using var runContext = new BatchRunContext(CreateRunAssetCache());
            using BatchExportManifestJournal? journal = !dryRun
                ? new BatchExportManifestJournal(
                    manifestPath,
                    optionsFingerprint,
                    BatchExportManifest.CurrentSchemaVersion,
                    resetExistingJournal: !canReusePreviousManifest)
                : null;

            var plans = new CanonicalItemPlan[matchedHandles.Count];
            var localityPreplan = AdaptivePipelineConcurrency.OrderBySourceLocality(
                matchedHandles,
                static h => h.SourceFile,
                static h => h.ByteStart);

            var hashBuffer = _preset.Execution.ComputeSourceChecksums
                ? ArrayPool<byte>.Shared.Rent(64 * 1024)
                : null;
            long decodePlanStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
            try
            {
                for (int p = 0; p < localityPreplan.Count; p++)
                {
                    if (request.CancellationToken.IsCancellationRequested)
                    {
                        wasCancelled = true;
                        break;
                    }

                    var ordered = localityPreplan[p];
                    plans[ordered.CanonicalIndex] = BuildItemPlan(
                        ordered.Item,
                        request.DependencyResolver,
                        dryRun,
                        hashBuffer,
                        runContext,
                        request.CancellationToken);
                }
            }
            finally
            {
                if (hashBuffer != null)
                {
                    ArrayPool<byte>.Shared.Return(hashBuffer);
                }
                if (trackPerf)
                {
                    perfHub.RecordExportDuration(PerformanceExportStage.Decode, Stopwatch.GetElapsedTime(decodePlanStart).TotalMilliseconds);
                }
            }

            if (!wasCancelled)
            {
                for (int i = 0; i < plans.Length; i++)
                {
                    var plan = plans[i];
                    if (plan.IsSkipped || plan.PlanError != null || plan.DeferMissingAssemblyCheck)
                    {
                        continue;
                    }

                    if (plan.SliceNames != null)
                    {
                        var slicePaths = new ResolvedExportPath[plan.SliceNames.Length];
                        for (int s = 0; s < plan.SliceNames.Length; s++)
                        {
                            slicePaths[s] = resolver.Resolve(plan.Handle, plan.SliceNames[s], plan.Extension);
                        }
                        plan.SlicePaths = slicePaths;
                    }
                    else
                    {
                        plan.ResolvedPath = resolver.Resolve(plan.Handle, plan.BaseName, plan.Extension);
                    }
                }
            }

            var canonicalSlots = new StagedAssetResult?[matchedHandles.Count];
            var commitLock = new object();
            int nextCanonicalToCommit = 0;

            using var runCts = CancellationTokenSource.CreateLinkedTokenSource(request.CancellationToken);

            void RecordSlotAndDrain(StagedAssetResult result)
            {
                bool shouldCancelPipeline = false;
                lock (commitLock)
                {
                    if (wasCancelled || stopEarly || result.CanonicalIndex < nextCanonicalToCommit)
                    {
                        result.Dispose();
                        return;
                    }

                    canonicalSlots[result.CanonicalIndex] = result;

                    while (nextCanonicalToCommit < canonicalSlots.Length)
                    {
                        var ready = canonicalSlots[nextCanonicalToCommit];
                        if (ready == null)
                        {
                            break;
                        }

                        canonicalSlots[nextCanonicalToCommit] = null;
                        nextCanonicalToCommit++;

                        if (wasCancelled || stopEarly)
                        {
                            ready.Dispose();
                            continue;
                        }

                        bool commitSucceeded = false;
                        try
                        {
                            CommitSingleAssetResult(
                                ready,
                                entries,
                                fullOutputRoot,
                                dryRun,
                                request,
                                journal,
                                ref exportedCount,
                                ref resumedSkippedCount,
                                ref skippedCount,
                                ref failedCount,
                                ref plannedCount,
                                ref collisionCount,
                                ref formatLossCount,
                                ref modelsValidatedCount,
                                ref modelsValidCount,
                                ref modelsInvalidCount,
                                ref companionArtifactCount,
                                ref completedSinceCheckpoint,
                                ref processedCount,
                                matchedHandles.Count);
                            commitSucceeded = true;
                        }
                        catch (OperationCanceledException)
                        {
                            ready.Dispose();
                            wasCancelled = true;
                            shouldCancelPipeline = true;
                            break;
                        }
                        catch (Exception ex)
                        {
                            ready.Dispose();
                            failedCount++;
                            processedCount++;
                            var handle = plans[ready.CanonicalIndex].Handle;
                            string srcKey = plans[ready.CanonicalIndex].SourceKey;
                            request.ErrorWriter?.WriteLine($"Failed: {handle.Type} {handle.PathID} ({ready.AssetName}): {ex.Message}");
                            var failEntry = CreateSimpleEntry(
                                handle,
                                srcKey,
                                string.Empty,
                                ready.AssetName,
                                string.Empty,
                                BatchEntryStatus.Failed,
                                failureCode: "ExportError",
                                failureMessage: ex.Message);
                            entries.Add(failEntry);
                            journal?.Append(failEntry);
                            ReportProgress(request, processedCount, matchedHandles.Count, ready.AssetName, ready.AssetType, BatchEntryStatus.Failed);
                        }
                        finally
                        {
                            ready.Dispose();
                        }

                        if (commitSucceeded
                            && !dryRun
                            && journal != null
                            && checkpointInterval > 0
                            && completedSinceCheckpoint >= checkpointInterval
                            && processedCount < matchedHandles.Count)
                        {
                            journal.FlushDelta();
                            checkpointCount++;
                            completedSinceCheckpoint = 0;
                        }

                        if (request.CancellationToken.IsCancellationRequested)
                        {
                            wasCancelled = true;
                            shouldCancelPipeline = true;
                            break;
                        }

                        if (!_preset.Execution.ContinueOnError && failedCount > 0)
                        {
                            stopEarly = true;
                            shouldCancelPipeline = true;
                            break;
                        }
                    }
                }

                if (shouldCancelPipeline)
                {
                    try
                    {
                        runCts.Cancel();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            try
            {
                if (!wasCancelled && plans.Length > 0)
                {
                    var workItems = new LocalityOrderedItem<CanonicalItemPlan>[localityPreplan.Count];
                    for (int w = 0; w < localityPreplan.Count; w++)
                    {
                        var entry = localityPreplan[w];
                        workItems[w] = new LocalityOrderedItem<CanonicalItemPlan>(
                            plans[entry.CanonicalIndex],
                            entry.CanonicalIndex,
                            entry.Key);
                    }

                    string? inputAnchor = !string.IsNullOrWhiteSpace(normalizedInputPath)
                        ? normalizedInputPath
                        : matchedHandles.Select(static h => h.OriginalPath).FirstOrDefault(static p => !string.IsNullOrWhiteSpace(p));

                    var stagePlan = AdaptivePipelineConcurrency.Calculate(
                        inputAnchor,
                        fullOutputRoot,
                        estimatedBytesPerItem: 4L * 1024 * 1024,
                        maxDegreeOfParallelism: null,
                        memoryBudget: _assetsManager.MemoryBudget);

                    int effectiveDecode = Math.Max(1, Math.Min(stagePlan.DecodeAndConvert, workItems.Length));
                    int effectiveWrite = Math.Max(1, Math.Min(Math.Min(stagePlan.Write, effectiveDecode), workItems.Length));
                    var effectivePlan = stagePlan with
                    {
                        DecodeAndConvert = effectiveDecode,
                        Write = effectiveWrite,
                        BoundedQueueCapacity = Math.Max(2, effectiveWrite * 2)
                    };

                    using var pipelineGate = new ByteBackpressureGate(Math.Max(1L, effectivePlan.MaxPendingWriteBytes));
                    bool registeredGate = false;
                    if (trackPerf)
                    {
                        Volatile.Write(ref _activeBackpressureGate, new WeakReference<ByteBackpressureGate>(pipelineGate));
                        RegisterGlobalActivePipelineGate(pipelineGate);
                        registeredGate = true;
                    }
                    try
                    {
                        BoundedStagedPipeline.RunAsync<LocalityOrderedItem<CanonicalItemPlan>, LocalityOrderedItem<CanonicalItemPlan>, StagedAssetResult>(
                            workItems,
                            effectivePlan,
                            prepareStage: static (item, _, ct) =>
                            {
                                ct.ThrowIfCancellationRequested();
                                return ValueTask.FromResult(item);
                            },
                            estimatePendingBytes: static item => Math.Max(1024L, item.Item.Handle.ByteSize),
                            writeStage: (item, ct) =>
                            {
                                long itemStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
                                var staged = ExecuteSingleItem(
                                    item.CanonicalIndex,
                                    item.Item,
                                    resolver,
                                    fullOutputRoot,
                                    previousByKey,
                                    dryRun,
                                    runContext,
                                    ct);
                                if (trackPerf)
                                {
                                    perfHub.RecordExportDuration(PerformanceExportStage.Encode, Stopwatch.GetElapsedTime(itemStart).TotalMilliseconds);
                                }
                                return ValueTask.FromResult(staged);
                            },
                            finalizeInOrder: (staged, _) => RecordSlotAndDrain(staged),
                            onError: (item, _, ex) =>
                            {
                                if (ex is OperationCanceledException && runCts.IsCancellationRequested)
                                {
                                    return;
                                }

                                var handle = item.Item.Handle;
                                request.ErrorWriter?.WriteLine($"Failed: {handle.Type} {handle.PathID} ({handle.Name}): {ex.Message}");
                                var failEntry = CreateSimpleEntry(
                                    handle,
                                    item.Item.SourceKey,
                                    string.Empty,
                                    handle.Name ?? string.Empty,
                                    string.Empty,
                                    BatchEntryStatus.Failed,
                                    failureCode: "ExportError",
                                    failureMessage: ex.Message);
                                RecordSlotAndDrain(new StagedAssetResult
                                {
                                    CanonicalIndex = item.CanonicalIndex,
                                    AssetName = handle.Name ?? string.Empty,
                                    AssetType = handle.Type.ToString(),
                                    Items = new List<StagedFileCommit> { new() { Entry = failEntry } }
                                });
                            },
                            cancellationToken: runCts.Token,
                            backpressureGate: pipelineGate,
                            preserveFinalizationOrder: false).GetAwaiter().GetResult();
                    }
                    catch (OperationCanceledException) when (runCts.IsCancellationRequested || request.CancellationToken.IsCancellationRequested)
                    {
                        if (!stopEarly && request.CancellationToken.IsCancellationRequested)
                        {
                            wasCancelled = true;
                        }
                    }
                    finally
                    {
                        if (registeredGate)
                        {
                            Volatile.Write(ref _activeBackpressureGate, null);
                            UnregisterGlobalActivePipelineGate(pipelineGate);
                        }
                        RecordCompletedPeakInFlightBytes(pipelineGate.PeakInFlightBytes);
                        Interlocked.Add(ref _completedBackpressureWaitCount, pipelineGate.BackpressureWaitCount);
                    }
                }
            }
            finally
            {
                lock (commitLock)
                {
                    for (int i = 0; i < canonicalSlots.Length; i++)
                    {
                        var leftover = canonicalSlots[i];
                        if (leftover != null)
                        {
                            canonicalSlots[i] = null;
                            leftover.Dispose();
                        }
                    }
                }
            }

            sw.Stop();
            int effectiveSuccessCount = exportedCount + resumedSkippedCount + plannedCount;
            var outcomeStatus = ExportReport.ComputeOutcomeStatus(
                exportedCount: effectiveSuccessCount,
                skippedCount: skippedCount,
                partialCount: 0,
                failedCount: failedCount,
                cancelledCount: wasCancelled ? Math.Max(1, matchedHandles.Count - entries.Count) : 0,
                wasCancelled: wasCancelled);

            var manifest = BuildManifestSnapshot(
                identity,
                optionsFingerprint,
                normalizedInputPath,
                fullOutputRoot,
                dryRun,
                outcomeStatus,
                createdUtc,
                matchedHandles.Count,
                exportedCount,
                resumedSkippedCount,
                skippedCount,
                failedCount,
                plannedCount,
                collisionCount,
                formatLossCount,
                modelsValidatedCount,
                modelsValidCount,
                modelsInvalidCount,
                companionArtifactCount,
                checkpointCount,
                entries);

            string? writtenManifestPath = null;
            if (!dryRun && journal != null)
            {
                journal.CompactToManifest(manifest);
                writtenManifestPath = manifestPath;
            }

            totalExportedForPerf = exportedCount;
            return new BatchExportResult
            {
                Manifest = manifest,
                ManifestFilePath = writtenManifestPath,
                OutcomeStatus = outcomeStatus,
                ElapsedMs = sw.ElapsedMilliseconds,
                WasCancelled = wasCancelled
            };
            }
            finally
            {
                if (trackPerf)
                {
                    perfHub.RecordExportDuration(PerformanceExportStage.TotalExport, Stopwatch.GetElapsedTime(totalExportStart).TotalMilliseconds, items: totalExportedForPerf);
                }
            }
        }

        private void CommitSingleAssetResult(
            StagedAssetResult ready,
            List<BatchExportManifestEntry> targetEntries,
            string fullOutputRoot,
            bool dryRun,
            BatchExportRequest request,
            BatchExportManifestJournal? journal,
            ref int exportedCount,
            ref int resumedSkippedCount,
            ref int skippedCount,
            ref int failedCount,
            ref int plannedCount,
            ref int collisionCount,
            ref int formatLossCount,
            ref int modelsValidatedCount,
            ref int modelsValidCount,
            ref int modelsInvalidCount,
            ref int companionArtifactCount,
            ref int completedSinceCheckpoint,
            ref int processedCount,
            int totalMatchedCount)
        {
            var entries = new List<BatchExportManifestEntry>(ready.Items.Count);
            BatchEntryStatus? lastStatus = null;

            for (int e = 0; e < ready.Items.Count; e++)
            {
                var commit = ready.Items[e];
                var entry = commit.Entry;
                var companions = entry.CompanionArtifacts;

                if (!dryRun && !string.IsNullOrEmpty(commit.TempPath))
                {
                    var perfHub = PerformanceMetricsHub.Default;
                    bool trackWritePerf = perfHub.IsDetailedCollectionEnabled;
                    long writeStart = trackWritePerf ? Stopwatch.GetTimestamp() : 0;
                    EnsureParentDirectory(commit.FinalPath);
                    File.Move(commit.TempPath, commit.FinalPath, overwrite: true);
                    commit.TempPath = null;
                    commit.Committed = true;
                    if (trackWritePerf && entry.OutputByteSize > 0)
                    {
                        perfHub.RecordIoWrite(entry.OutputByteSize, 1);
                    }

                    if (commit.UncommittedSideFiles != null)
                    {
                        commit.UncommittedSideFiles = null;
                    }

                    if (!string.IsNullOrEmpty(commit.StagingDir))
                    {
                        string stagingDir = commit.StagingDir;
                        commit.StagingDir = null;
                        string targetDir = Path.GetDirectoryName(commit.FinalPath)!;
                        try
                        {
                            companions ??= new List<BatchCompanionArtifact>();
                            foreach (var stagedSidecar in Directory.EnumerateFiles(stagingDir, "*", SearchOption.AllDirectories))
                            {
                                string relFromStage = Path.GetRelativePath(stagingDir, stagedSidecar);
                                string destPath = SafePathGuard.ResolveSafePath(targetDir, relFromStage, allowMixedSeparators: false, validateNoReparsePointEscape: true);
                                SafePathGuard.ValidateWritableOutputPath(destPath, fullOutputRoot);
                                EnsureParentDirectory(destPath, fullOutputRoot);
                                File.Move(stagedSidecar, destPath, overwrite: true);
                                companions.Add(BuildCompanionArtifact(fullOutputRoot, destPath, "ModelCompanion", request.CancellationToken));
                            }
                        }
                        finally
                        {
                            TryDeleteDirectory(stagingDir);
                        }
                    }

                    if (commit.WriteCompanionsAfterCommit != null)
                    {
                        companions ??= new List<BatchCompanionArtifact>();
                        commit.WriteCompanionsAfterCommit(commit.FinalPath, entry.Sha256, companions);
                    }

                    if (trackWritePerf)
                    {
                        perfHub.RecordExportDuration(PerformanceExportStage.Write, Stopwatch.GetElapsedTime(writeStart).TotalMilliseconds);
                    }

                    if (companions != null && companions.Count > 0 && !ReferenceEquals(companions, entry.CompanionArtifacts))
                    {
                        entry = new BatchExportManifestEntry
                        {
                            SourceKey = entry.SourceKey,
                            SerializedFileName = entry.SerializedFileName,
                            OriginalPath = entry.OriginalPath,
                            PathId = entry.PathId,
                            SliceIndex = entry.SliceIndex,
                            AssetType = entry.AssetType,
                            AssetName = entry.AssetName,
                            Container = entry.Container,
                            UnityVersion = entry.UnityVersion,
                            SourceByteSize = entry.SourceByteSize,
                            SourceSha256 = entry.SourceSha256,
                            OutputRelativePath = entry.OutputRelativePath,
                            Status = entry.Status,
                            Sha256 = entry.Sha256,
                            OutputByteSize = entry.OutputByteSize,
                            AppliedConversions = entry.AppliedConversions,
                            FormatLosses = entry.FormatLosses,
                            ModelValidation = entry.ModelValidation,
                            CompanionArtifacts = companions,
                            CollisionResolvedFrom = entry.CollisionResolvedFrom,
                            FailureCode = entry.FailureCode,
                            FailureMessage = entry.FailureMessage
                        };
                    }

                    request.ProgressWriter?.WriteLine($"Exported: {entry.OutputRelativePath}");
                }
                else if (entry.Status == BatchEntryStatus.ResumedSkipped)
                {
                    request.ProgressWriter?.WriteLine($"[resume-skip] {entry.AssetType} {entry.PathId} -> {entry.OutputRelativePath}");
                }
                else if (entry.Status == BatchEntryStatus.Planned)
                {
                    request.ProgressWriter?.WriteLine($"[dry-run] {entry.AssetType} {entry.PathId} -> {entry.OutputRelativePath}");
                }
                else if (entry.Status == BatchEntryStatus.Failed && !string.IsNullOrEmpty(entry.FailureMessage))
                {
                    request.ErrorWriter?.WriteLine($"Failed: {entry.AssetType} {entry.PathId} ({entry.AssetName}): {entry.FailureMessage}");
                }

                entries.Add(entry);
                lastStatus = entry.Status;

                if (!string.IsNullOrEmpty(entry.CollisionResolvedFrom))
                {
                    collisionCount++;
                }
                formatLossCount += entry.FormatLosses.Count;

                if (entry.ModelValidation != null)
                {
                    modelsValidatedCount++;
                    if (entry.ModelValidation.IsValid)
                    {
                        modelsValidCount++;
                    }
                    else
                    {
                        modelsInvalidCount++;
                    }
                }

                if (entry.CompanionArtifacts != null)
                {
                    companionArtifactCount += entry.CompanionArtifacts.Count;
                }

                switch (entry.Status)
                {
                    case BatchEntryStatus.Exported:
                        exportedCount++;
                        completedSinceCheckpoint++;
                        break;
                    case BatchEntryStatus.ResumedSkipped:
                        resumedSkippedCount++;
                        break;
                    case BatchEntryStatus.Skipped:
                        skippedCount++;
                        break;
                    case BatchEntryStatus.Failed:
                        failedCount++;
                        break;
                    case BatchEntryStatus.Planned:
                        plannedCount++;
                        break;
                }

                journal?.Append(entry);
            }

            targetEntries.AddRange(entries);
            processedCount++;
            ReportProgress(request, processedCount, totalMatchedCount, ready.AssetName, ready.AssetType, lastStatus);
        }

        private CanonicalItemPlan BuildItemPlan(
            AssetHandle handle,
            IBatchDependencyResolver? depResolver,
            bool dryRun,
            byte[]? hashBuffer,
            BatchRunContext runContext,
            CancellationToken cancellationToken)
        {
            string sourceKey = GetSourceKey(handle, depResolver);
            if (!SupportedTypeSet.Contains(handle.Type))
            {
                return new CanonicalItemPlan
                {
                    Handle = handle,
                    SourceKey = sourceKey,
                    BaseName = handle.Name ?? string.Empty,
                    IsSkipped = true,
                    SkipCode = "UnsupportedType",
                    SkipMessage = $"Asset type '{handle.Type}' is not supported by batch export."
                };
            }

            try
            {
                Object? obj = ResolveHandleThreadSafe(handle, runContext);
                if (obj == null)
                {
                    return new CanonicalItemPlan
                    {
                        Handle = handle,
                        SourceKey = sourceKey,
                        BaseName = handle.Name ?? string.Empty,
                        IsSkipped = true,
                        SkipCode = "ResolveFailed",
                        SkipMessage = "Asset handle could not be resolved from its serialized file."
                    };
                }

                string baseName = GetExportBaseName(handle, obj);
                string sourceSha256 = hashBuffer != null
                    ? ComputeSourceSha256(handle, obj, sourceKey, hashBuffer, runContext, cancellationToken)
                    : string.Empty;
                CanonicalItemPlan plan = BuildItemPlanForObject(handle, obj, sourceKey, baseName, dryRun);
                if (!plan.IsSkipped)
                {
                    plan.SourceSha256 = sourceSha256;
                }
                return plan;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                return new CanonicalItemPlan
                {
                    Handle = handle,
                    SourceKey = sourceKey,
                    BaseName = handle.Name ?? string.Empty,
                    PlanError = ex
                };
            }
        }

        private CanonicalItemPlan BuildItemPlanForObject(
            AssetHandle handle,
            Object obj,
            string sourceKey,
            string baseName,
            bool dryRun)
        {
            switch (obj)
                {
                    case Texture2D:
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = _preset.Format.ImageFormat.GetFileExtension(), WasResolvedForPlan = true };

                    case Cubemap cube:
                    {
                        var converter = Texture2DArrayConverter.FromCubemap(cube);
                        if (converter.IsTruncated || !converter.IsFormatSupported || converter.SliceCount <= 0)
                        {
                            return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, IsSkipped = true, SkipCode = "DecodeFailed", SkipMessage = $"Cannot decode {handle.TypeString} '{baseName}' ({converter.Format})." };
                        }
                        var names = new string[converter.SliceCount];
                        for (int s = 0; s < converter.SliceCount; s++)
                        {
                            names[s] = converter.GetSliceName(baseName, s);
                        }
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = _preset.Format.ImageFormat.GetFileExtension(), SliceNames = names, WasResolvedForPlan = true };
                    }

                    case Texture2DArray texArray:
                    {
                        var converter = new Texture2DArrayConverter(texArray);
                        if (converter.IsTruncated || !converter.IsFormatSupported || converter.SliceCount <= 0)
                        {
                            return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, IsSkipped = true, SkipCode = "DecodeFailed", SkipMessage = $"Cannot decode {handle.TypeString} '{baseName}' ({converter.Format})." };
                        }
                        var names = new string[converter.SliceCount];
                        for (int s = 0; s < converter.SliceCount; s++)
                        {
                            names[s] = converter.GetSliceName(baseName, s);
                        }
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = _preset.Format.ImageFormat.GetFileExtension(), SliceNames = names, WasResolvedForPlan = true };
                    }

                    case Sprite:
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = _preset.Format.ImageFormat.GetFileExtension(), WasResolvedForPlan = true };

                    case SpriteAtlas:
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = ".atlas.json", WasResolvedForPlan = true };

                    case TextAsset textAsset:
                    {
                        string ext = AssetExportHelper.GetTextAssetExtension(
                            baseName,
                            handle.Container,
                            () => textAsset.m_Script,
                            _preset.Format.RestoreTextAssetExtension);
                        return new CanonicalItemPlan
                        {
                            Handle = handle,
                            SourceKey = sourceKey,
                            BaseName = AssetExportHelper.GetTextAssetBaseName(baseName, ext),
                            Extension = ext,
                            WasResolvedForPlan = true
                        };
                    }

                    case Mesh mesh:
                    {
                        mesh.EnsureProcessed();
                        if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length == 0)
                        {
                            return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, IsSkipped = true, SkipCode = "EmptyGeometry", SkipMessage = $"Mesh '{baseName}' has no vertex data." };
                        }
                        bool useInterchangeModel = !string.IsNullOrWhiteSpace(_preset.Format.ModelProfileName)
                            || _preset.Format.ModelFormat is ModelExportFormat.Usda or ModelExportFormat.Usdz;
                        string ext = useInterchangeModel ? ModelExporter.GetModelFileExtension(ResolveEffectiveModelProfile().Format) : ".obj";
                        if (handle.SourceFile?.assetsManager?.LazyLoading == true)
                        {
                            mesh.ReleaseProcessedData();
                        }
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = ext, WasResolvedForPlan = true };
                    }

                    case AudioClip clip:
                    {
                        byte[] header;
                        try
                        {
                            long totalSize = clip.m_AudioData.LongSize;
                            if (totalSize <= 0)
                            {
                                string resSrc = clip.m_Source ?? string.Empty;
                                return new CanonicalItemPlan
                                {
                                    Handle = handle,
                                    SourceKey = sourceKey,
                                    BaseName = baseName,
                                    IsSkipped = true,
                                    SkipCode = string.IsNullOrEmpty(resSrc) ? "EmptyAsset" : "MissingStreamedResource",
                                    SkipMessage = string.IsNullOrEmpty(resSrc)
                                        ? "AudioClip contains no audio payload."
                                        : $"AudioClip external resource could not be loaded: {resSrc}"
                                };
                            }

                            int headerLen = (int)Math.Min(64L, totalSize);
                            header = new byte[headerLen];
                            int totalRead = 0;
                            using (var session = clip.m_AudioData.OpenReadSession())
                            {
                                while (totalRead < headerLen)
                                {
                                    int read = session.ReadSegment(totalRead, header, totalRead, headerLen - totalRead);
                                    if (read <= 0)
                                    {
                                        break;
                                    }
                                    totalRead += read;
                                }
                            }
                            if (totalRead < headerLen)
                            {
                                Array.Resize(ref header, totalRead);
                            }
                        }
                        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException)
                        {
                            string resSrc = clip.m_Source ?? string.Empty;
                            return new CanonicalItemPlan
                            {
                                Handle = handle,
                                SourceKey = sourceKey,
                                BaseName = baseName,
                                IsSkipped = true,
                                SkipCode = string.IsNullOrEmpty(resSrc) ? "EmptyAsset" : "MissingStreamedResource",
                                SkipMessage = string.IsNullOrEmpty(resSrc)
                                    ? $"AudioClip payload could not be read: {ex.Message}"
                                    : $"AudioClip external resource could not be loaded ({resSrc}): {ex.Message}"
                            };
                        }

                        if (header.Length == 0)
                        {
                            string resSrc = clip.m_Source ?? string.Empty;
                            return new CanonicalItemPlan
                            {
                                Handle = handle,
                                SourceKey = sourceKey,
                                BaseName = baseName,
                                IsSkipped = true,
                                SkipCode = string.IsNullOrEmpty(resSrc) ? "EmptyAsset" : "MissingStreamedResource",
                                SkipMessage = string.IsNullOrEmpty(resSrc)
                                    ? "AudioClip contains no audio payload."
                                    : $"AudioClip external resource could not be loaded: {resSrc}"
                            };
                        }

                        string ext = AssetExportHelper.GetAudioExportExtension(clip, header, _preset.Format.AudioExportMode);
                        bool isFsb5 = header.AsSpan().StartsWith("FSB5"u8);
                        bool canStreamDirect = !isFsb5 || string.Equals(ext, ".fsb", StringComparison.OrdinalIgnoreCase);
                        return new CanonicalItemPlan
                        {
                            Handle = handle,
                            SourceKey = sourceKey,
                            BaseName = baseName,
                            Extension = ext,
                            AudioCanStreamDirect = canStreamDirect,
                            WasResolvedForPlan = true
                        };
                    }

                    case Font font:
                    {
                        if (font.m_FontData == null || font.m_FontData.Length == 0)
                        {
                            return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, IsSkipped = true, SkipCode = "EmptyAsset", SkipMessage = "Font has no embedded font data." };
                        }
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = AssetExportHelper.GetFontExtension(font), WasResolvedForPlan = true };
                    }

                    case Shader:
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = ".shader", WasResolvedForPlan = true };

                    case ComputeShader:
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = ".compute", WasResolvedForPlan = true };

                    case MonoBehaviour behaviour:
                    {
                        if (!dryRun && behaviour.serializedType?.m_Type == null && GetAssemblyLoader() == null)
                        {
                            return new CanonicalItemPlan
                            {
                                Handle = handle,
                                SourceKey = sourceKey,
                                BaseName = baseName,
                                Extension = ".json",
                                DeferMissingAssemblyCheck = true,
                                WasResolvedForPlan = true
                            };
                        }
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = ".json", WasResolvedForPlan = true };
                    }

                    case VideoClip video:
                    {
                        if (video.m_ExternalResources.m_Size <= 0)
                        {
                            string extSrc = video.m_ExternalResources?.m_Source ?? string.Empty;
                            return new CanonicalItemPlan
                            {
                                Handle = handle,
                                SourceKey = sourceKey,
                                BaseName = baseName,
                                IsSkipped = true,
                                SkipCode = "MissingStreamedResource",
                                SkipMessage = string.IsNullOrEmpty(extSrc)
                                    ? "VideoClip has no embedded or streamed media data."
                                    : $"VideoClip external resource is empty or missing: {extSrc}"
                            };
                        }
                        return new CanonicalItemPlan
                        {
                            Handle = handle,
                            SourceKey = sourceKey,
                            BaseName = baseName,
                            Extension = AssetExportHelper.SanitizeExtension(Path.GetExtension(video.m_OriginalPath), ".mp4"),
                            WasResolvedForPlan = true
                        };
                    }

                    case AnimationClip:
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = ".anim", WasResolvedForPlan = true };

                    case Animator:
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = ModelExporter.GetModelFileExtension(ResolveEffectiveModelProfile().Format), WasResolvedForPlan = true };

                    case Material:
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = ".mat", WasResolvedForPlan = true };

                    case Avatar:
                        return new CanonicalItemPlan { Handle = handle, SourceKey = sourceKey, BaseName = baseName, Extension = ".asset", WasResolvedForPlan = true };

                    case RuntimeAnimatorController controller:
                        return new CanonicalItemPlan
                        {
                            Handle = handle,
                            SourceKey = sourceKey,
                            BaseName = baseName,
                            Extension = controller is AnimatorOverrideController ? ".overrideController" : ".controller",
                            WasResolvedForPlan = true
                        };

                    default:
                        return new CanonicalItemPlan
                        {
                            Handle = handle,
                            SourceKey = sourceKey,
                            BaseName = baseName,
                            IsSkipped = true,
                            SkipCode = "UnsupportedType",
                            SkipMessage = $"Unsupported object runtime type '{obj.GetType().Name}'."
                        };
                }
        }

        private Object? ResolveHandleThreadSafe(AssetHandle handle, BatchRunContext runContext)
        {
            if (handle.RealObject != null)
            {
                return handle.RealObject;
            }

            if (handle.SourceFile != null)
            {
                lock (runContext.GetSourceFileLock(handle.SourceFile))
                {
                    return handle.RealObject ?? _assetsManager.ResolveHandle(handle);
                }
            }

            return _assetsManager.ResolveHandle(handle);
        }

        private StagedAssetResult ExecuteSingleItem(
            int canonicalIndex,
            CanonicalItemPlan plan,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            BatchRunContext runContext,
            CancellationToken cancellationToken)
        {
            var handle = plan.Handle;
            if (plan.PlanError != null)
            {
                return new StagedAssetResult
                {
                    CanonicalIndex = canonicalIndex,
                    AssetName = plan.BaseName,
                    AssetType = handle.Type.ToString(),
                    Items = new List<StagedFileCommit>
                    {
                        new()
                        {
                            Entry = CreateSimpleEntry(
                                handle,
                                plan.SourceKey,
                                string.Empty,
                                plan.BaseName,
                                string.Empty,
                                BatchEntryStatus.Failed,
                                failureCode: "ExportError",
                                failureMessage: plan.PlanError.Message)
                        }
                    }
                };
            }

            if (plan.IsSkipped)
            {
                return new StagedAssetResult
                {
                    CanonicalIndex = canonicalIndex,
                    AssetName = plan.BaseName,
                    AssetType = handle.Type.ToString(),
                    Items = new List<StagedFileCommit>
                    {
                        new()
                        {
                            Entry = CreateSimpleEntry(
                                handle,
                                plan.SourceKey,
                                string.Empty,
                                plan.BaseName,
                                string.Empty,
                                BatchEntryStatus.Skipped,
                                failureCode: plan.SkipCode,
                                failureMessage: plan.SkipMessage)
                        }
                    }
                };
            }

            if (plan.DeferMissingAssemblyCheck)
            {
                return new StagedAssetResult
                {
                    CanonicalIndex = canonicalIndex,
                    AssetName = plan.BaseName,
                    AssetType = handle.Type.ToString(),
                    Items = new List<StagedFileCommit>
                    {
                        new()
                        {
                            Entry = CreateSimpleEntry(
                                handle,
                                plan.SourceKey,
                                string.Empty,
                                plan.BaseName,
                                string.Empty,
                                BatchEntryStatus.Skipped,
                                failureCode: "MissingAssembly",
                                failureMessage: "MonoBehaviour has no TypeTree and no assemblies directory was configured.")
                        }
                    }
                };
            }

            var obj = ResolveHandleThreadSafe(handle, runContext);
            if (obj == null)
            {
                return new StagedAssetResult
                {
                    CanonicalIndex = canonicalIndex,
                    AssetName = plan.BaseName,
                    AssetType = handle.Type.ToString(),
                    Items = new List<StagedFileCommit>
                    {
                        new()
                        {
                            Entry = CreateSimpleEntry(
                                handle,
                                plan.SourceKey,
                                string.Empty,
                                plan.BaseName,
                                string.Empty,
                                BatchEntryStatus.Skipped,
                                failureCode: "ResolveFailed",
                                failureMessage: "Asset handle could not be resolved from its serialized file.")
                        }
                    }
                };
            }

            string sourceSha256 = plan.SourceSha256;

            var perfHub = PerformanceMetricsHub.Default;
            bool trackPerf = perfHub.IsDetailedCollectionEnabled;
            long convertStart = trackPerf ? Stopwatch.GetTimestamp() : 0;
            List<StagedFileCommit> stagedItems;
            try
            {
                stagedItems = StageAsset(
                    plan,
                    obj,
                    sourceSha256,
                    resolver,
                    fullOutputRoot,
                    previousByKey,
                    dryRun,
                    runContext,
                    cancellationToken);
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

            return new StagedAssetResult
            {
                CanonicalIndex = canonicalIndex,
                AssetName = plan.BaseName,
                AssetType = handle.Type.ToString(),
                Items = stagedItems
            };
        }

        public static BatchModelValidationInfo ValidateModelFile(string filePath, ModelExportFormat format)
        {
            if (!Enum.IsDefined(format))
            {
                return new BatchModelValidationInfo
                {
                    Format = format.ToString(),
                    IsValid = false,
                    ErrorCount = 1,
                    Errors = new List<string> { $"Unsupported model validation format '{format}'." }
                };
            }
            var validation = ModelOutputValidation.Inspect(filePath, format);
            return ToBatchValidation(format, validation, summary: null)
                ?? throw new InvalidOperationException($"No validation result for '{format}'.");
        }

        public static BatchModelValidationInfo? BuildModelValidationInfo(InterchangeExportReport report)
        {
            ArgumentNullException.ThrowIfNull(report);
            return ToBatchValidation(report.Format, new ModelOutputValidation(
                report.GltfValidation, report.FbxValidation, report.UsdValidation), report.ExportedSummary);
        }

        private static BatchModelValidationInfo? ToBatchValidation(
            ModelExportFormat format, ModelOutputValidation validation, InterchangeAssetSummary? summary)
        {
            if (validation.Gltf is { } gltf)
                return Project(gltf.IsValid, gltf.Errors, gltf.Warnings, gltf.MeshCount, gltf.MaterialCount,
                    gltf.TextureCount, gltf.SkinCount, gltf.AnimationCount, 0);
            if (validation.Fbx is { } fbx)
                return Project(fbx.IsValid, fbx.Errors, fbx.Warnings, fbx.GeometryCount, fbx.MaterialCount,
                    fbx.TextureCount, fbx.SkinCount, fbx.AnimStackCount, fbx.UvLayerCount);
            if (validation.Usd is { } usd)
                return Project(usd.IsValid, usd.Errors, usd.Warnings, usd.MeshCount, usd.MaterialCount,
                    usd.TextureEntryCount, 0, 0, 0);
            return null;

            BatchModelValidationInfo Project(bool isValid, IReadOnlyList<string> errors,
                IReadOnlyList<string> warnings, int meshCount, int materialCount, int textureCount,
                int skinCount, int animationCount, int uvChannels) => new()
            {
                Format = format.ToString(),
                IsValid = isValid,
                ErrorCount = errors.Count,
                WarningCount = warnings.Count,
                MeshCount = Math.Max(meshCount, summary?.MeshCount ?? 0),
                TriangleCount = summary?.TriangleCount ?? 0,
                MaterialCount = Math.Max(materialCount, summary?.MaterialCount ?? 0),
                TextureCount = Math.Max(textureCount, summary?.TextureCount ?? 0),
                MaxUvChannels = Math.Max(uvChannels, summary?.MaxUvChannels ?? 0),
                SkinCount = skinCount,
                AnimationCount = animationCount,
                Errors = new List<string>(errors),
                Warnings = new List<string>(warnings)
            };
        }

        private BatchExportManifest BuildManifestSnapshot(
            ExportBuildIdentity identity,
            string optionsFingerprint,
            string inputPath,
            string fullOutputRoot,
            bool dryRun,
            ExportOutcomeStatus outcomeStatus,
            string createdUtc,
            int totalMatched,
            int exportedCount,
            int resumedSkippedCount,
            int skippedCount,
            int failedCount,
            int plannedCount,
            int collisionCount,
            int formatLossCount,
            int modelsValidatedCount,
            int modelsValidCount,
            int modelsInvalidCount,
            int companionArtifactCount,
            int checkpointCount,
            List<BatchExportManifestEntry> entries)
        {
            return new BatchExportManifest
            {
                SchemaVersion = BatchExportManifest.CurrentSchemaVersion,
                PresetName = _preset.Name,
                PresetSchemaVersion = _preset.SchemaVersion,
                OptionsFingerprint = optionsFingerprint,
                ExporterVersion = identity.DisplayVersion,
                CommitHash = identity.CommitHash,
                BuildChannel = identity.BuildChannel,
                InputPath = inputPath,
                OutputDirectory = fullOutputRoot,
                DryRun = dryRun,
                OutcomeStatus = outcomeStatus,
                CreatedUtc = createdUtc,
                UpdatedUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                Summary = new BatchExportManifestSummary
                {
                    TotalMatched = totalMatched,
                    ExportedCount = exportedCount,
                    ResumedSkippedCount = resumedSkippedCount,
                    SkippedCount = skippedCount,
                    FailedCount = failedCount,
                    PlannedCount = plannedCount,
                    CollisionCount = collisionCount,
                    FormatLossCount = formatLossCount,
                    ModelsValidatedCount = modelsValidatedCount,
                    ModelsValidCount = modelsValidCount,
                    ModelsInvalidCount = modelsInvalidCount,
                    CompanionArtifactCount = companionArtifactCount,
                    CheckpointCount = checkpointCount
                },
                Entries = entries
            };
        }

        private static void ReportProgress(
            BatchExportRequest request,
            int processedCount,
            int totalCount,
            string assetName,
            string assetType,
            BatchEntryStatus? lastStatus)
        {
            request.ProgressCallback?.Invoke(new BatchExportProgress(
                processedCount,
                totalCount,
                assetName,
                assetType,
                lastStatus));
        }

        private string ComputeSourceSha256(
            AssetHandle handle,
            Object obj,
            string sourceKey,
            byte[] reusableBuffer,
            BatchRunContext runContext,
            CancellationToken cancellationToken)
        {
            try
            {
                var sourceFile = handle.SourceFile;
                var stream = sourceFile?.reader?.BaseStream;
                if (sourceFile != null
                    && stream != null
                    && stream.CanRead
                    && stream.CanSeek
                    && handle.ByteStart >= 0
                    && handle.ByteSize > 0)
                {
                    lock (runContext.GetSourceFileLock(sourceFile))
                    {
                        if (stream.CanRead && stream.CanSeek && handle.ByteStart + handle.ByteSize <= stream.Length)
                        {
                            return BatchExportManifest.ComputeStreamSliceSha256(
                                stream,
                                handle.ByteStart,
                                handle.ByteSize,
                                reusableBuffer,
                                cancellationToken);
                        }
                    }
                }

                if (!string.IsNullOrWhiteSpace(handle.OriginalPath) && File.Exists(handle.OriginalPath))
                {
                    string fullOriginal = Path.GetFullPath(handle.OriginalPath);
                    if (!_sourceFileSha256Cache.TryGetValue(fullOriginal, out string? fileHash))
                    {
                        fileHash = BatchExportManifest.ComputeFileSha256(fullOriginal, cancellationToken);
                        _sourceFileSha256Cache.TryAdd(fullOriginal, fileHash);
                    }
                    return fileHash;
                }

                using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
                string meta = string.Create(
                    CultureInfo.InvariantCulture,
                    $"{sourceKey}|{handle.Type}|{handle.Name}|{handle.ByteSize}|{handle.UnityVersion}");
                hasher.AppendData(Utf8NoBom.GetBytes(meta));
                if (obj is TextAsset ta && ta.m_Script != null && ta.m_Script.Length > 0)
                {
                    hasher.AppendData(ta.m_Script);
                }
                return Convert.ToHexStringLower(hasher.GetHashAndReset());
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return string.Empty;
            }
        }

        private List<StagedFileCommit> StageAsset(
            CanonicalItemPlan plan,
            Object obj,
            string sourceSha256,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            BatchRunContext runContext,
            CancellationToken cancellationToken)
        {
            var handle = plan.Handle;
            string sourceKey = plan.SourceKey;
            string baseName = plan.BaseName;
            var resolved = plan.ResolvedPath ?? resolver.Resolve(handle, baseName, plan.Extension);

            switch (obj)
            {
                case Texture2D tex2d:
                {
                    var fmt = _preset.Format.ImageFormat;
                    var conversions = new List<string> { $"Texture2D:{tex2d.m_TextureFormat}->{fmt}" };
                    var losses = CollectTextureFormatLosses(tex2d.m_TextureFormat, fmt, _preset.Format.WebpLossless);
                    return new List<StagedFileCommit>
                    {
                        StageSingleFile(
                            handle, sourceKey, sourceSha256, baseName, sliceIndex: null, resolved,
                            fullOutputRoot, previousByKey, dryRun, conversions, losses,
                            writeToStream: stream =>
                            {
                                bool isNormal = _preset.Format.UnpackNormalMaps && IsKnownNormalMap(tex2d, runContext);
                                using var image = tex2d.ConvertToImage(
                                    flip: true,
                                    unpackNormalMap: _preset.Format.UnpackNormalMaps,
                                    forceNormalMapUnpack: isNormal);
                                if (image == null)
                                {
                                    string streamPath = tex2d.m_StreamData?.path ?? string.Empty;
                                    string msg = string.IsNullOrEmpty(streamPath)
                                        ? $"Texture2D '{baseName}' ({tex2d.m_TextureFormat}) could not be decoded."
                                        : $"Texture2D '{baseName}' could not be decoded (streamed resource: {streamPath}).";
                                    throw new SkipExportException(string.IsNullOrEmpty(streamPath) ? "DecodeFailed" : "MissingStreamedResource", msg);
                                }
                                image.WriteToStream(stream, fmt, _preset.Format.WebpQuality, _preset.Format.WebpLossless);
                            },
                            cancellationToken: cancellationToken)
                    };
                }

                case Cubemap cube:
                    return StageTextureSlices(plan, Texture2DArrayConverter.FromCubemap(cube), sourceSha256, resolver, fullOutputRoot, previousByKey, dryRun, cancellationToken);

                case Texture2DArray texArray:
                    return StageTextureSlices(plan, new Texture2DArrayConverter(texArray), sourceSha256, resolver, fullOutputRoot, previousByKey, dryRun, cancellationToken);

                case Sprite sprite:
                    return new List<StagedFileCommit>
                    {
                        StageSprite(plan, sprite, sourceSha256, resolved, fullOutputRoot, previousByKey, dryRun, cancellationToken)
                    };

                case SpriteAtlas spriteAtlas:
                    return new List<StagedFileCommit>
                    {
                        StageSpriteAtlas(plan, spriteAtlas, sourceSha256, resolved, resolver, fullOutputRoot, previousByKey, dryRun, cancellationToken)
                    };

                case TextAsset textAsset:
                    return new List<StagedFileCommit>
                    {
                        StageSingleFile(
                            handle, sourceKey, sourceSha256, baseName, sliceIndex: null, resolved,
                            fullOutputRoot, previousByKey, dryRun,
                            conversions: new List<string> { $"TextAsset->Raw({plan.Extension})" },
                            losses: new List<BatchFormatLoss>(),
                            writeToStream: stream =>
                            {
                                byte[] data = textAsset.m_Script ?? Array.Empty<byte>();
                                if (data.Length > 0)
                                {
                                    stream.Write(data, 0, data.Length);
                                }
                            },
                            cancellationToken: cancellationToken)
                    };

                case Mesh mesh:
                    return new List<StagedFileCommit>
                    {
                        StageMesh(plan, mesh, sourceSha256, resolved, fullOutputRoot, previousByKey, dryRun, runContext, cancellationToken)
                    };

                case AudioClip clip:
                    return new List<StagedFileCommit>
                    {
                        StageAudioClip(plan, clip, sourceSha256, resolved, fullOutputRoot, previousByKey, dryRun, cancellationToken)
                    };

                case Font font:
                    return new List<StagedFileCommit>
                    {
                        StageSingleFile(
                            handle, sourceKey, sourceSha256, baseName, sliceIndex: null, resolved,
                            fullOutputRoot, previousByKey, dryRun,
                            conversions: new List<string> { $"Font->Raw({plan.Extension})" },
                            losses: new List<BatchFormatLoss>(),
                            writeToStream: stream =>
                            {
                                if (font.m_FontData == null || font.m_FontData.Length == 0)
                                {
                                    throw new SkipExportException("EmptyAsset", "Font has no embedded font data.");
                                }
                                stream.Write(font.m_FontData, 0, font.m_FontData.Length);
                            },
                            cancellationToken: cancellationToken)
                    };

                case Shader shader:
                    return new List<StagedFileCommit>
                    {
                        StageSingleFile(
                            handle, sourceKey, sourceSha256, baseName, sliceIndex: null, resolved,
                            fullOutputRoot, previousByKey, dryRun,
                            conversions: new List<string> { "Shader->ShaderLab(.shader)" },
                            losses: new List<BatchFormatLoss>(),
                            writeToPath: path =>
                            {
                                EnsureParentDirectory(path);
                                if (handle.SourceFile != null)
                                {
                                    lock (runContext.GetSourceFileLock(handle.SourceFile))
                                    {
                                        AssetExportHelper.ExportShaderToFile(shader, path, cancellationToken);
                                    }
                                }
                                else
                                {
                                    AssetExportHelper.ExportShaderToFile(shader, path, cancellationToken);
                                }
                            },
                            cancellationToken: cancellationToken)
                    };

                case ComputeShader computeShader:
                    return new List<StagedFileCommit>
                    {
                        StageComputeShader(plan, computeShader, sourceSha256, resolved, fullOutputRoot, previousByKey, dryRun, cancellationToken)
                    };

                case MonoBehaviour behaviour:
                    return new List<StagedFileCommit>
                    {
                        StageMonoBehaviour(plan, behaviour, sourceSha256, resolved, fullOutputRoot, previousByKey, dryRun, runContext, cancellationToken)
                    };

                case VideoClip video:
                    return new List<StagedFileCommit>
                    {
                        StageSingleFile(
                            handle, sourceKey, sourceSha256, baseName, sliceIndex: null, resolved,
                            fullOutputRoot, previousByKey, dryRun,
                            conversions: new List<string> { $"VideoClip->Raw({plan.Extension})" },
                            losses: new List<BatchFormatLoss>(),
                            writeToStream: stream => CopyResourceToStream(video.m_VideoData, stream, _assetsManager.MemoryBudget, cancellationToken),
                            cancellationToken: cancellationToken)
                    };

                case AnimationClip animClip:
                    return new List<StagedFileCommit>
                    {
                        StageSingleFile(
                            handle, sourceKey, sourceSha256, baseName, sliceIndex: null, resolved,
                            fullOutputRoot, previousByKey, dryRun,
                            conversions: new List<string> { "AnimationClip->UnityYaml(.anim)" },
                            losses: new List<BatchFormatLoss>(),
                            writeToPath: path =>
                            {
                                EnsureAnimationMaps(runContext);
                                EnsureParentDirectory(path);
                                bool ok;
                                if (handle.SourceFile != null)
                                {
                                    lock (runContext.GetSourceFileLock(handle.SourceFile))
                                    {
                                        ok = AssetExportHelper.ExportAnimationClipToFile(animClip, path, _bonePathHash!, _morphChannelNames!);
                                    }
                                }
                                else
                                {
                                    ok = AssetExportHelper.ExportAnimationClipToFile(animClip, path, _bonePathHash!, _morphChannelNames!);
                                }
                                if (!ok)
                                {
                                    throw new InvalidDataException($"Could not export AnimationClip '{baseName}'.");
                                }
                            },
                            cancellationToken: cancellationToken)
                    };

                case Animator animator:
                    return new List<StagedFileCommit>
                    {
                        StageInterchangeModel(
                            handle,
                            () => new ModelConverter(animator, _preset.Format.ImageFormat),
                            ResolveEffectiveModelProfile(),
                            sourceKey,
                            sourceSha256,
                            baseName,
                            sourceKindLabel: "Animator",
                            resolved,
                            fullOutputRoot,
                            previousByKey,
                            dryRun,
                            runContext,
                            cancellationToken)
                    };

                case Material material:
                    return new List<StagedFileCommit>
                    {
                        StageSingleFile(
                            handle, sourceKey, sourceSha256, baseName, sliceIndex: null, resolved,
                            fullOutputRoot, previousByKey, dryRun,
                            conversions: new List<string> { "Material->UnityYaml(.mat)" },
                            losses: new List<BatchFormatLoss>(),
                            writeToPath: path =>
                            {
                                if (!AssetExportHelper.ExportMaterialToFile(material, baseName, Path.GetDirectoryName(path)!, path, _preset.Format.ImageFormat))
                                {
                                    throw new InvalidDataException($"Could not export Material '{baseName}'.");
                                }
                            },
                            cancellationToken: cancellationToken)
                    };

                case Avatar avatar:
                    return new List<StagedFileCommit>
                    {
                        StageSingleFile(
                            handle, sourceKey, sourceSha256, baseName, sliceIndex: null, resolved,
                            fullOutputRoot, previousByKey, dryRun,
                            conversions: new List<string> { "Avatar->UnityYaml(.asset)" },
                            losses: new List<BatchFormatLoss>(),
                            writeToPath: path =>
                            {
                                if (!AssetExportHelper.ExportAvatar(avatar, path))
                                {
                                    throw new InvalidDataException($"Could not export Avatar '{baseName}'.");
                                }
                            },
                            cancellationToken: cancellationToken)
                    };

                case RuntimeAnimatorController controller:
                {
                    var bundle = new Lazy<(string Yaml, Action<string, Action<string>> WriteCompanions)>(
                        () => UnityProjectExporterService.PrepareStandaloneAnimator(controller));
                    return new List<StagedFileCommit>
                    {
                        StageSingleFile(
                            handle, sourceKey, sourceSha256, baseName, sliceIndex: null, resolved,
                            fullOutputRoot, previousByKey, dryRun,
                            conversions: new List<string> { $"{controller.GetType().Name}->UnityYaml({plan.Extension})" },
                            losses: new List<BatchFormatLoss>(),
                            writeToStream: stream =>
                            {
                                using var sw = new StreamWriter(stream, Utf8NoBom, 64 * 1024, leaveOpen: true);
                                sw.Write(bundle.Value.Yaml);
                                sw.Flush();
                            },
                            writeCompanionsAfterCommit: (finalPath, _, companions) =>
                                bundle.Value.WriteCompanions(finalPath, path => companions.Add(
                                    BuildCompanionArtifact(fullOutputRoot, path, "AnimatorDependency", cancellationToken))),
                            cancellationToken: cancellationToken)
                    };
                }

                default:
                    return new List<StagedFileCommit>
                    {
                        new()
                        {
                            Entry = CreateSimpleEntry(handle, sourceKey, sourceSha256, baseName, string.Empty, BatchEntryStatus.Skipped, "UnsupportedType", $"Unsupported object runtime type '{obj.GetType().Name}'.")
                        }
                    };
            }
        }

        private bool IsKnownNormalMap(Texture2D tex2d, BatchRunContext runContext)
        {
            if (tex2d.assetsFile == null)
            {
                return false;
            }

            if (!runContext.NormalMapsLoaded)
            {
                lock (runContext.NormalMapLock)
                {
                    if (!runContext.NormalMapsLoaded)
                    {
                        var keys = AssetExportHelper.BuildKnownNormalMapKeys(_assetsManager.SnapshotAssetsFiles());
                        foreach (var (file, pathId) in keys)
                        {
                            runContext.SharedCache.MarkNormalMap(file, pathId);
                        }
                        runContext.NormalMapsLoaded = true;
                    }
                }
            }

            return runContext.SharedCache.IsKnownNormalMap(tex2d.assetsFile, tex2d.m_PathID);
        }

        private static void CopyResourceToStream(
            ResourceReader resource,
            Stream destination,
            MemoryBudgetTracker? memoryBudget,
            CancellationToken cancellationToken)
        {
            long totalSize = resource.LongSize;
            if (totalSize <= 0)
            {
                return;
            }

            using var readSession = resource.OpenReadSession();
            int chunkSize = (int)Math.Min(totalSize, 128L * 1024L);
            if (memoryBudget != null)
            {
                long cap = memoryBudget.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export);
                int budgetedSize = (int)Math.Min(chunkSize, cap);
                if (budgetedSize > 0)
                {
                    using var lease = memoryBudget.RentBuffer(budgetedSize, MemoryBudgetCategory.Export, WorkPriority.Batch, cancellationToken: cancellationToken);
                    long offset = 0;
                    while (offset < totalSize)
                    {
                        cancellationToken.ThrowIfCancellationRequested();
                        int toRead = (int)Math.Min(lease.Length, totalSize - offset);
                        int read = readSession.ReadSegment(offset, lease.Array, 0, toRead);
                        if (read <= 0)
                        {
                            throw new EndOfStreamException($"Reached EOF while streaming resource at offset {offset} of {totalSize}.");
                        }
                        destination.Write(lease.Array, 0, read);
                        offset += read;
                    }
                    return;
                }
            }

            byte[] buffer = ArrayPool<byte>.Shared.Rent(chunkSize);
            try
            {
                long offset = 0;
                while (offset < totalSize)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    int toRead = (int)Math.Min(buffer.Length, totalSize - offset);
                    int read = readSession.ReadSegment(offset, buffer, 0, toRead);
                    if (read <= 0)
                    {
                        throw new EndOfStreamException($"Reached EOF while streaming resource at offset {offset} of {totalSize}.");
                    }
                    destination.Write(buffer, 0, read);
                    offset += read;
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private List<StagedFileCommit> StageTextureSlices(
            CanonicalItemPlan plan,
            Texture2DArrayConverter converter,
            string sourceSha256,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            CancellationToken cancellationToken)
        {
            var handle = plan.Handle;
            if (converter.IsTruncated || !converter.IsFormatSupported || converter.SliceCount <= 0)
            {
                return new List<StagedFileCommit>
                {
                    new()
                    {
                        Entry = CreateSimpleEntry(
                            handle,
                            plan.SourceKey,
                            sourceSha256,
                            plan.BaseName,
                            string.Empty,
                            BatchEntryStatus.Skipped,
                            failureCode: "DecodeFailed",
                            failureMessage: $"Cannot decode {handle.TypeString} '{plan.BaseName}' ({converter.Format}).")
                    }
                };
            }

            var fmt = _preset.Format.ImageFormat;
            int sliceCount = converter.SliceCount;
            var results = new List<StagedFileCommit>(sliceCount);
            var sliceNames = new string[sliceCount];
            var slicePaths = new ResolvedExportPath[sliceCount];
            var sliceConversions = new List<string>[sliceCount];
            var sliceLosses = new List<BatchFormatLoss>[sliceCount];
            var pendingSlices = new HashSet<int>();

            for (int slice = 0; slice < sliceCount; slice++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string sliceName = plan.SliceNames != null && slice < plan.SliceNames.Length
                    ? plan.SliceNames[slice]
                    : converter.GetSliceName(plan.BaseName, slice);
                var resolved = plan.SlicePaths != null && slice < plan.SlicePaths.Length
                    ? plan.SlicePaths[slice]
                    : resolver.Resolve(handle, sliceName, fmt.GetFileExtension());
                var conversions = new List<string> { $"{handle.TypeString}:{converter.Format}[slice {slice}]->{fmt}" };
                var losses = CollectTextureFormatLosses(converter.Format, fmt, _preset.Format.WebpLossless);

                sliceNames[slice] = sliceName;
                slicePaths[slice] = resolved;
                sliceConversions[slice] = conversions;
                sliceLosses[slice] = losses;

                if (resolved.SkippedDueToCollision || resolved.FailedDueToCollision)
                {
                    results.Add(new StagedFileCommit { Entry = BuildCollisionEntry(handle, plan.SourceKey, sourceSha256, sliceName, slice, resolved) });
                }
                else if (TryVerifyResumableEntry(
                    plan.SourceKey,
                    sourceSha256,
                    resolved.RelativePosixPath,
                    resolved.FullPath,
                    fullOutputRoot,
                    slice,
                    previousByKey,
                    out var validPrevious,
                    cancellationToken))
                {
                    results.Add(new StagedFileCommit { Entry = BuildResumedEntry(handle, plan.SourceKey, sourceSha256, sliceName, slice, resolved, validPrevious) });
                }
                else if (dryRun)
                {
                    results.Add(new StagedFileCommit { Entry = BuildPlannedEntry(handle, plan.SourceKey, sourceSha256, sliceName, slice, resolved, conversions, losses) });
                }
                else if (TryHandleExistingOverwritePolicy(handle, plan.SourceKey, sourceSha256, sliceName, slice, resolved, out var existingEntry, cancellationToken))
                {
                    results.Add(new StagedFileCommit { Entry = existingEntry! });
                }
                else
                {
                    pendingSlices.Add(slice);
                    results.Add(new StagedFileCommit
                    {
                        Entry = CreateSimpleEntry(
                            handle,
                            plan.SourceKey,
                            sourceSha256,
                            sliceName,
                            resolved.RelativePosixPath,
                            BatchEntryStatus.Skipped,
                            failureCode: "DecodeFailed",
                            failureMessage: $"Could not decode '{plan.BaseName}' slice {slice}.")
                    });
                }
            }

            if (pendingSlices.Count == 0)
            {
                return results;
            }

            try
            {
                converter.ForEachDecodedSlice(
                    flip: true,
                    (sliceIndex, bitmap) =>
                    {
                        using var image = bitmap;
                        if (!pendingSlices.Contains(sliceIndex))
                        {
                            return;
                        }

                        if (image == null)
                        {
                            return;
                        }

                        var resolved = slicePaths[sliceIndex];
                        string tempPath = resolved.FullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
                        try
                        {
                            EnsureParentDirectory(resolved.FullPath);
                            long byteLength;
                            string sha256;
                            using (var fs = new FileStream(
                                tempPath,
                                FileMode.CreateNew,
                                FileAccess.Write,
                                FileShare.None,
                                64 * 1024,
                                FileOptions.SequentialScan))
                            {
                                using var hashing = new HashingWriteStream(fs, leaveOpen: true);
                                image.WriteToStream(hashing, fmt, _preset.Format.WebpQuality, _preset.Format.WebpLossless);
                                cancellationToken.ThrowIfCancellationRequested();
                                hashing.Flush();
                                fs.Flush();
                                byteLength = hashing.BytesWritten;
                                sha256 = hashing.CompleteHashHex();
                            }

                            cancellationToken.ThrowIfCancellationRequested();
                            results[sliceIndex] = new StagedFileCommit
                            {
                                TempPath = tempPath,
                                FinalPath = resolved.FullPath,
                                Entry = new BatchExportManifestEntry
                                {
                                    SourceKey = plan.SourceKey,
                                    SerializedFileName = handle.SerializedFileName ?? string.Empty,
                                    OriginalPath = handle.OriginalPath ?? string.Empty,
                                    PathId = handle.PathID,
                                    SliceIndex = sliceIndex,
                                    AssetType = handle.Type.ToString(),
                                    AssetName = sliceNames[sliceIndex],
                                    Container = handle.Container ?? string.Empty,
                                    UnityVersion = handle.UnityVersion ?? string.Empty,
                                    SourceByteSize = handle.ByteSize,
                                    SourceSha256 = sourceSha256,
                                    OutputRelativePath = resolved.RelativePosixPath,
                                    Status = BatchEntryStatus.Exported,
                                    Sha256 = sha256,
                                    OutputByteSize = byteLength,
                                    AppliedConversions = sliceConversions[sliceIndex],
                                    FormatLosses = sliceLosses[sliceIndex],
                                    CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
                                }
                            };
                        }
                        catch
                        {
                            TryDeleteFile(tempPath);
                            throw;
                        }
                    },
                    cancellationToken);
            }
            catch
            {
                for (int i = 0; i < results.Count; i++)
                {
                    results[i].Dispose();
                }
                throw;
            }

            return results;
        }

        private StagedFileCommit StageSprite(
            CanonicalItemPlan plan,
            Sprite sprite,
            string sourceSha256,
            ResolvedExportPath resolved,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            CancellationToken cancellationToken)
        {
            var fmt = _preset.Format.ImageFormat;
            bool emitMetadata = _preset.Format.ExportSpriteAtlasMetadata;
            var conversions = new List<string> { $"Sprite->{fmt}" };
            if (emitMetadata)
            {
                conversions.Add("Sprite->StructuredMetadata");
            }

            var losses = new List<BatchFormatLoss>();
            if (!emitMetadata)
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "SpriteMetadataNotEmbedded",
                    Message = $"Raster {fmt} export does not embed Sprite pivot, border, or physics shape metadata.",
                    Severity = ExportDiagnosticSeverity.Info
                });
            }
            if (fmt == ImageFormat.Jpeg)
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "AlphaChannelDiscarded",
                    Message = "JPEG format does not support alpha transparency; Sprite alpha channel was discarded.",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            return StageSingleFile(
                plan.Handle, plan.SourceKey, sourceSha256, plan.BaseName, sliceIndex: null, resolved,
                fullOutputRoot, previousByKey, dryRun, conversions, losses,
                writeToStream: stream =>
                {
                    using var image = sprite.GetImage();
                    if (image == null)
                    {
                        throw new SkipExportException("UnreadableSprite", "Sprite texture could not be decoded or resolved.");
                    }
                    image.WriteToStream(stream, fmt, _preset.Format.WebpQuality, _preset.Format.WebpLossless);
                },
                writeCompanionsAfterCommit: emitMetadata
                    ? (finalImagePath, imageSha256, companions) =>
                    {
                        var formats = GetEffectiveSpriteMetadataFormats();
                        var descriptor = SpriteAtlasStructuredExporter.ExtractSprite(sprite);
                        descriptor.ExportedImageFile = Path.GetFileName(finalImagePath);
                        descriptor.ExportedImageSha256 = imageSha256;

                        string stemPath = Path.Combine(
                            Path.GetDirectoryName(finalImagePath)!,
                            Path.GetFileNameWithoutExtension(finalImagePath));

                        if (formats.Contains(SpriteMetadataFormat.Json))
                        {
                            string jsonPath = stemPath + ".sprite.json";
                            SpriteAtlasStructuredExporter.ExportSpriteJson(descriptor, jsonPath, indented: true);
                            companions.Add(BuildCompanionArtifact(fullOutputRoot, jsonPath, "SpriteMetadataJson", cancellationToken));
                        }

                        if (formats.Contains(SpriteMetadataFormat.Csv))
                        {
                            string csvPath = stemPath + ".sprite.csv";
                            WriteAtomicText(csvPath, sw => SpriteAtlasStructuredExporter.WriteSpritesCsv(sw, new[] { descriptor }));
                            companions.Add(BuildCompanionArtifact(fullOutputRoot, csvPath, "SpriteMetadataCsv", cancellationToken));
                        }

                        if (formats.Contains(SpriteMetadataFormat.TexturePackerJson))
                        {
                            string tpPath = stemPath + ".sprite.tp.json";
                            var singleDoc = new SpriteAtlasStructuredDocument
                            {
                                SchemaVersion = 1,
                                AtlasName = descriptor.AtlasName ?? descriptor.Name,
                                PathId = descriptor.PathId,
                                SourceFile = descriptor.SourceFile,
                                PackedSpriteCount = 1,
                                RenderDataCount = 1,
                                ScaleVariants = new[] { descriptor.DownscaleMultiplier },
                                AtlasTextures = descriptor.TextureReference != null
                                    ? new[] { descriptor.TextureReference }
                                    : Array.Empty<SpriteTextureReference>(),
                                Sprites = new[] { descriptor }
                            };
                            SpriteAtlasStructuredExporter.ExportTexturePackerJsonHash(singleDoc, tpPath, indented: true);
                            companions.Add(BuildCompanionArtifact(fullOutputRoot, tpPath, "SpriteTexturePackerJson", cancellationToken));
                        }
                    }
                    : null,
                cancellationToken: cancellationToken);
        }

        private StagedFileCommit StageSpriteAtlas(
            CanonicalItemPlan plan,
            SpriteAtlas atlas,
            string sourceSha256,
            ResolvedExportPath resolved,
            ExportPathResolver resolver,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            CancellationToken cancellationToken)
        {
            var formats = GetEffectiveSpriteMetadataFormats();
            var conversions = new List<string> { "SpriteAtlas->StructuredMetadata(Json)" };
            if (formats.Contains(SpriteMetadataFormat.Csv))
            {
                conversions.Add("SpriteAtlas->Csv");
            }
            if (formats.Contains(SpriteMetadataFormat.TexturePackerJson))
            {
                conversions.Add("SpriteAtlas->TexturePackerJsonHash");
            }
            if (_preset.Format.ExportSpriteAtlasImages)
            {
                conversions.Add($"SpriteAtlas->SpriteImages({_preset.Format.ImageFormat})");
            }

            var losses = new List<BatchFormatLoss>();
            SpriteAtlasStructuredDocument? builtDoc = null;
            var exportedImagePaths = new List<string>();

            var commit = StageSingleFile(
                plan.Handle, plan.SourceKey, sourceSha256, plan.BaseName, sliceIndex: null, resolved,
                fullOutputRoot, previousByKey, dryRun, conversions, losses,
                writeToStream: stream =>
                {
                    builtDoc = SpriteAtlasStructuredExporter.ExtractAtlas(atlas);

                    try
                    {
                        if (_preset.Format.ExportSpriteAtlasImages && atlas.m_PackedSprites != null && atlas.m_PackedSprites.Length > 0)
                        {
                            string parentDir = Path.GetDirectoryName(resolved.FullPath)!;
                            string resolvedStem = Path.GetFileNameWithoutExtension(resolved.FullPath);
                            if (resolvedStem.EndsWith(".atlas", StringComparison.OrdinalIgnoreCase))
                            {
                                resolvedStem = resolvedStem[..^6];
                            }
                            string spritesSubDir = SafePathGuard.ResolveSafePath(
                                parentDir,
                                resolver.SanitizeSegment(resolvedStem + "_sprites", "atlas_sprites"));
                            SafePathGuard.EnsureSafeDirectory(fullOutputRoot, spritesSubDir, allowEqualToRoot: false);

                            var batchOpts = new SpriteAtlasExportOptions
                            {
                                ImageFormat = _preset.Format.ImageFormat,
                                WebpQuality = _preset.Format.WebpQuality,
                                WebpLossless = _preset.Format.WebpLossless,
                                ExportImages = true,
                                ExportManifestJson = false,
                                ExportCsv = false,
                                ExportTexturePackerJson = false,
                                ComputeImageChecksums = true
                            };

                            var batchResult = SpriteAtlasMetadataExporter.ExportSpriteAtlasBatch(atlas, spritesSubDir, batchOpts, ct: cancellationToken);
                            exportedImagePaths.AddRange(batchResult.ExportedFilePaths);

                            var byPathId = new Dictionary<long, SpriteMetadataRecord>(batchResult.Manifest.Sprites.Count);
                            for (int i = 0; i < batchResult.Manifest.Sprites.Count; i++)
                            {
                                byPathId.TryAdd(batchResult.Manifest.Sprites[i].PathId, batchResult.Manifest.Sprites[i]);
                            }

                            string subDirName = Path.GetFileName(spritesSubDir);
                            for (int i = 0; i < builtDoc.Sprites.Count; i++)
                            {
                                var desc = builtDoc.Sprites[i];
                                if (byPathId.TryGetValue(desc.PathId, out var rec) && !string.IsNullOrEmpty(rec.ExportedImageFile))
                                {
                                    desc.ExportedImageFile = $"{subDirName}/{rec.ExportedImageFile}";
                                    desc.ExportedImageSha256 = rec.ExportedImageSha256;
                                }
                            }

                            for (int w = 0; w < batchResult.Warnings.Count; w++)
                            {
                                losses.Add(new BatchFormatLoss
                                {
                                    Code = "SpriteAtlasSpriteWarning",
                                    Message = batchResult.Warnings[w],
                                    Severity = ExportDiagnosticSeverity.Warning
                                });
                            }
                        }

                        SpriteAtlasStructuredExporter.WriteAtlasJson(stream, builtDoc, indented: true);
                    }
                    catch
                    {
                        for (int i = 0; i < exportedImagePaths.Count; i++)
                        {
                            TryDeleteFile(exportedImagePaths[i]);
                        }
                        exportedImagePaths.Clear();
                        throw;
                    }
                },
                writeCompanionsAfterCommit: (finalManifestPath, _, companions) =>
                {
                    var doc = builtDoc ?? SpriteAtlasStructuredExporter.ExtractAtlas(atlas);
                    string dir = Path.GetDirectoryName(finalManifestPath)!;
                    string stem = Path.GetFileNameWithoutExtension(finalManifestPath);
                    if (stem.EndsWith(".atlas", StringComparison.OrdinalIgnoreCase))
                    {
                        stem = stem[..^6];
                    }

                    for (int i = 0; i < exportedImagePaths.Count; i++)
                    {
                        if (File.Exists(exportedImagePaths[i]))
                        {
                            companions.Add(BuildCompanionArtifact(fullOutputRoot, exportedImagePaths[i], "SpriteAtlasImage", cancellationToken));
                        }
                    }

                    if (formats.Contains(SpriteMetadataFormat.Csv))
                    {
                        string csvPath = SafePathGuard.ResolveSafePath(dir, stem + ".atlas.csv");
                        SafePathGuard.ValidateWritableOutputPath(csvPath, fullOutputRoot);
                        SpriteAtlasStructuredExporter.ExportAtlasCsv(doc, csvPath);
                        companions.Add(BuildCompanionArtifact(fullOutputRoot, csvPath, "SpriteAtlasCsv", cancellationToken));
                    }

                    if (formats.Contains(SpriteMetadataFormat.TexturePackerJson))
                    {
                        string tpPath = SafePathGuard.ResolveSafePath(dir, stem + ".tp.json");
                        SafePathGuard.ValidateWritableOutputPath(tpPath, fullOutputRoot);
                        SpriteAtlasStructuredExporter.ExportTexturePackerJsonHash(doc, tpPath, indented: true);
                        companions.Add(BuildCompanionArtifact(fullOutputRoot, tpPath, "SpriteAtlasTexturePackerJson", cancellationToken));
                    }
                },
                cancellationToken: cancellationToken);

            if (exportedImagePaths.Count > 0 && !string.IsNullOrEmpty(commit.TempPath))
            {
                commit.UncommittedSideFiles = exportedImagePaths;
            }
            return commit;
        }

        private StagedFileCommit StageComputeShader(
            CanonicalItemPlan plan,
            ComputeShader computeShader,
            string sourceSha256,
            ResolvedExportPath resolved,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            CancellationToken cancellationToken)
        {
            var conversions = new List<string> { "ComputeShader->ReconstructedHlsl(.compute)", "ComputeShader->MetadataJson" };
            var losses = new List<BatchFormatLoss>();
            ComputeShaderInspectionReport? report = null;

            return StageSingleFile(
                plan.Handle, plan.SourceKey, sourceSha256, plan.BaseName, sliceIndex: null, resolved,
                fullOutputRoot, previousByKey, dryRun, conversions, losses,
                writeToStream: stream =>
                {
                    report = ComputeShaderInspector.TryInspect(computeShader);
                    if (!report.Success)
                    {
                        string diagSummary = report.Diagnostics.Count > 0
                            ? string.Join("; ", report.Diagnostics.Select(static d => d.Message))
                            : "no diagnostic details reported by ComputeShaderInspector";
                        losses.Add(new BatchFormatLoss
                        {
                            Code = "ComputeShaderParsePartial",
                            Message = $"ComputeShader '{plan.BaseName}' could not be fully parsed ({diagSummary}).",
                            Severity = ExportDiagnosticSeverity.Warning
                        });
                    }
                    else if (report.IsIncludeOnly)
                    {
                        losses.Add(new BatchFormatLoss
                        {
                            Code = "ComputeShaderIncludeOnly",
                            Message = $"ComputeShader '{plan.BaseName}' contains zero compiled variants.",
                            Severity = ExportDiagnosticSeverity.Info
                        });
                    }
                    else
                    {
                        losses.Add(new BatchFormatLoss
                        {
                            Code = "ComputeShaderStructuralReconstruction",
                            Message = "Reconstructed .compute file reflects kernel declarations and resource bindings; original HLSL bodies are not stored in compiled Unity bundles.",
                            Severity = ExportDiagnosticSeverity.Info
                        });
                    }

                    using var sw = new StreamWriter(stream, Utf8NoBom, 64 * 1024, leaveOpen: true) { NewLine = "\n" };
                    ComputeShaderExporter.WriteReconstructedComputeShader(sw, report, ComputeShaderExportOptions.Default, cancellationToken);
                    sw.Flush();
                },
                writeCompanionsAfterCommit: (finalComputePath, _, companions) =>
                {
                    var effectiveReport = report ?? ComputeShaderInspector.TryInspect(computeShader);
                    string metaPath = finalComputePath + ".metadata.json";
                    var metadataPayload = new
                    {
                        schemaVersion = 1,
                        name = effectiveReport.Name,
                        pathId = plan.Handle.PathID,
                        sourceFile = plan.Handle.SerializedFileName ?? string.Empty,
                        success = effectiveReport.Success,
                        isIncludeOnly = effectiveReport.IsIncludeOnly,
                        variantCount = effectiveReport.Variants.Count,
                        diagnostics = effectiveReport.Diagnostics.Select(static d => d.Message).ToArray(),
                        variants = effectiveReport.Variants.Select(static v => new
                        {
                            renderer = ComputeShaderInspector.GetRendererDisplayName(v.TargetRenderer),
                            targetLevel = v.TargetLevel,
                            kernelCount = v.KernelParents.Count,
                            kernels = v.KernelParents.Select(static k => k.Name).ToArray(),
                            constantBufferCount = v.ConstantBuffers.Count
                        }).ToArray()
                    };

                    WriteAtomicJson(metaPath, metadataPayload);
                    companions.Add(BuildCompanionArtifact(fullOutputRoot, metaPath, "ComputeShaderMetadataJson", cancellationToken));
                },
                cancellationToken: cancellationToken);
        }

        private StagedFileCommit StageMesh(
            CanonicalItemPlan plan,
            Mesh mesh,
            string sourceSha256,
            ResolvedExportPath resolved,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            BatchRunContext runContext,
            CancellationToken cancellationToken)
        {
            if (plan.Handle.SourceFile != null)
            {
                lock (runContext.GetSourceFileLock(plan.Handle.SourceFile))
                {
                    mesh.EnsureProcessed();
                }
            }
            else
            {
                mesh.EnsureProcessed();
            }
            if (mesh.m_VertexCount <= 0 || mesh.m_Vertices == null || mesh.m_Vertices.Length == 0)
            {
                return new StagedFileCommit
                {
                    Entry = CreateSimpleEntry(
                        plan.Handle,
                        plan.SourceKey,
                        sourceSha256,
                        plan.BaseName,
                        string.Empty,
                        BatchEntryStatus.Skipped,
                        failureCode: "EmptyGeometry",
                        failureMessage: $"Mesh '{plan.BaseName}' has no vertex data.")
                };
            }

            bool useInterchangeModel = !string.IsNullOrWhiteSpace(_preset.Format.ModelProfileName)
                || _preset.Format.ModelFormat is ModelExportFormat.Usda or ModelExportFormat.Usdz;

            if (useInterchangeModel)
            {
                var profile = ResolveEffectiveModelProfile();
                return StageInterchangeModel(
                    plan.Handle,
                    () => BuildImportedFromSingleMesh(mesh, plan.BaseName),
                    profile,
                    plan.SourceKey,
                    sourceSha256,
                    plan.BaseName,
                    "Mesh",
                    resolved,
                    fullOutputRoot,
                    previousByKey,
                    dryRun,
                    runContext,
                    cancellationToken);
            }

            var losses = new List<BatchFormatLoss>();
            if (mesh.m_Skin != null && mesh.m_Skin.Length > 0)
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "ObjLosesSkinning",
                    Message = "Wavefront OBJ does not support skeletal bone weights or bind poses.",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            if (mesh.m_Shapes?.channels != null && mesh.m_Shapes.channels.Length > 0)
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "ObjLosesBlendShapes",
                    Message = $"Wavefront OBJ does not preserve {mesh.m_Shapes.channels.Length} blend shape channel(s).",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            return StageSingleFile(
                plan.Handle, plan.SourceKey, sourceSha256, plan.BaseName, sliceIndex: null, resolved,
                fullOutputRoot, previousByKey, dryRun,
                conversions: new List<string> { "Mesh->Obj" },
                losses: losses,
                writeToPath: path =>
                {
                    EnsureParentDirectory(path);
                    if (!AssetExportHelper.ExportMeshToObj(mesh, path))
                    {
                        throw new SkipExportException("EmptyGeometry", $"Mesh '{plan.BaseName}' produced no writable OBJ geometry.");
                    }
                },
                cancellationToken: cancellationToken);
        }

        private StagedFileCommit StageAudioClip(
            CanonicalItemPlan plan,
            AudioClip clip,
            string sourceSha256,
            ResolvedExportPath resolved,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            CancellationToken cancellationToken)
        {
            string ext = plan.Extension;
            var conversions = new List<string> { $"AudioClip({_preset.Format.AudioExportMode})->{ext}" };
            var losses = new List<BatchFormatLoss>();
            if (string.Equals(ext, ".fsb", StringComparison.OrdinalIgnoreCase))
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "Fsb5RawContainerPreserved",
                    Message = "AudioClip exported as raw FSB5 container without decoding to PCM/OGG.",
                    Severity = ExportDiagnosticSeverity.Info
                });
            }

            if (plan.AudioCanStreamDirect)
            {
                return StageSingleFile(
                    plan.Handle, plan.SourceKey, sourceSha256, plan.BaseName, sliceIndex: null, resolved,
                    fullOutputRoot, previousByKey, dryRun, conversions, losses,
                    writeToStream: stream => CopyResourceToStream(clip.m_AudioData, stream, _assetsManager.MemoryBudget, cancellationToken),
                    cancellationToken: cancellationToken);
            }

            return StageSingleFile(
                plan.Handle, plan.SourceKey, sourceSha256, plan.BaseName, sliceIndex: null, resolved,
                fullOutputRoot, previousByKey, dryRun, conversions, losses,
                writeToPath: path =>
                {
                    bool exported;
                    try
                    {
                        exported = AssetExportHelper.ExportAudioClipToFile(
                            clip,
                            _ => path,
                            _preset.Format.AudioExportMode,
                            dryRun: false,
                            fileExported: null,
                            cancellationToken: cancellationToken);
                    }
                    catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or EndOfStreamException)
                    {
                        string resSrc = clip.m_Source ?? string.Empty;
                        throw new SkipExportException(
                            string.IsNullOrEmpty(resSrc) ? "EmptyAsset" : "MissingStreamedResource",
                            string.IsNullOrEmpty(resSrc)
                                ? $"AudioClip payload could not be read: {ex.Message}"
                                : $"AudioClip external resource could not be loaded ({resSrc}): {ex.Message}");
                    }

                    if (!exported)
                    {
                        string resSrc = clip.m_Source ?? string.Empty;
                        throw new SkipExportException(
                            string.IsNullOrEmpty(resSrc) ? "EmptyAsset" : "MissingStreamedResource",
                            string.IsNullOrEmpty(resSrc)
                                ? "AudioClip contains no audio payload."
                                : $"AudioClip external resource could not be loaded: {resSrc}");
                    }
                },
                cancellationToken: cancellationToken);
        }

        private static System.Collections.Specialized.OrderedDictionary? ReadMonoBehaviourData(
            MonoBehaviour behaviour,
            AssemblyLoader? loader)
        {
            var data = behaviour.ToType();
            if (data == null && loader != null)
            {
                TypeTree? tree;
                lock (loader)
                {
                    tree = behaviour.ConvertToTypeTree(loader);
                }
                data = behaviour.ToType(tree);
            }
            return data;
        }

        private StagedFileCommit StageMonoBehaviour(
            CanonicalItemPlan plan,
            MonoBehaviour behaviour,
            string sourceSha256,
            ResolvedExportPath resolved,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            BatchRunContext runContext,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (dryRun)
            {
                return StageSingleFile(
                    plan.Handle, plan.SourceKey, sourceSha256, plan.BaseName, sliceIndex: null, resolved,
                    fullOutputRoot, previousByKey, dryRun: true,
                    conversions: new List<string> { "MonoBehaviour->Json" },
                    losses: new List<BatchFormatLoss>(),
                    writeToStream: static _ => { },
                    cancellationToken: cancellationToken);
            }

            var loader = GetAssemblyLoader();
            System.Collections.Specialized.OrderedDictionary? data;
            if (plan.Handle.SourceFile != null)
            {
                lock (runContext.GetSourceFileLock(plan.Handle.SourceFile))
                {
                    data = ReadMonoBehaviourData(behaviour, loader);
                }
            }
            else
            {
                data = ReadMonoBehaviourData(behaviour, loader);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (data != null)
            {
                var policy = _assetsManager.MemoryBudget?.Policy ?? MemoryBudgetPolicy.Default;
                long maxExpansionBytes = policy.GetEffectiveCategoryCapBytes(MemoryBudgetCategory.Export);
                return StageSingleFile(
                    plan.Handle, plan.SourceKey, sourceSha256, plan.BaseName, sliceIndex: null, resolved,
                    fullOutputRoot, previousByKey, dryRun: false,
                    conversions: new List<string> { "MonoBehaviour->Json" },
                    losses: new List<BatchFormatLoss>(),
                    writeToStream: stream => TypeTreeJsonWriter.Write(stream, data, cancellationToken, maxExpansionBytes),
                    cancellationToken: cancellationToken);
            }

            return new StagedFileCommit
            {
                Entry = CreateSimpleEntry(
                    plan.Handle,
                    plan.SourceKey,
                    sourceSha256,
                    plan.BaseName,
                    string.Empty,
                    BatchEntryStatus.Skipped,
                    failureCode: loader == null ? "MissingAssembly" : "MissingTypeTree",
                    failureMessage: loader == null
                        ? "MonoBehaviour has no TypeTree and no assemblies directory was configured."
                        : "MonoBehaviour has no TypeTree and its script was not found in the configured assemblies.")
            };
        }

        private StagedFileCommit StageInterchangeModel(
            AssetHandle handle,
            Func<IImported> buildImported,
            ModelExportProfile profile,
            string sourceKey,
            string sourceSha256,
            string baseName,
            string sourceKindLabel,
            ResolvedExportPath resolved,
            string fullOutputRoot,
            Dictionary<(string, string, int?), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            BatchRunContext runContext,
            CancellationToken cancellationToken)
        {
            var conversions = new List<string> { $"{sourceKindLabel}->{profile.Format}({profile.Name})" };
            var losses = new List<BatchFormatLoss>();

            if (resolved.SkippedDueToCollision || resolved.FailedDueToCollision)
            {
                return new StagedFileCommit { Entry = BuildCollisionEntry(handle, sourceKey, sourceSha256, baseName, null, resolved) };
            }

            if (TryVerifyResumableEntry(
                    sourceKey,
                    sourceSha256,
                    resolved.RelativePosixPath,
                    resolved.FullPath,
                    fullOutputRoot,
                    sliceIndex: null,
                    previousByKey,
                    out var validPrevious,
                    cancellationToken))
            {
                return new StagedFileCommit { Entry = BuildResumedEntry(handle, sourceKey, sourceSha256, baseName, null, resolved, validPrevious) };
            }

            if (dryRun)
            {
                return new StagedFileCommit { Entry = BuildPlannedEntry(handle, sourceKey, sourceSha256, baseName, null, resolved, conversions, losses) };
            }

            if (TryHandleExistingOverwritePolicy(handle, sourceKey, sourceSha256, baseName, null, resolved, out var existingEntry, cancellationToken))
            {
                return new StagedFileCommit { Entry = existingEntry! };
            }

            EnsureParentDirectory(resolved.FullPath);
            string targetDir = Path.GetDirectoryName(resolved.FullPath)!;
            string finalFileName = Path.GetFileName(resolved.FullPath);
            string stagingDir = Path.Combine(targetDir, ".as-stage-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(stagingDir);

            try
            {
                string stagedModelPath = Path.Combine(stagingDir, finalFileName);
                IImported imported;
                using (ModelConverter.PushSharedCache(runContext.SharedCache))
                {
                    imported = buildImported();
                }
                cancellationToken.ThrowIfCancellationRequested();

                var report = ModelInterchangeExporter.Export(imported, stagedModelPath, profile);
                cancellationToken.ThrowIfCancellationRequested();

                for (int i = 0; i < report.Losses.Count; i++)
                {
                    var loss = report.Losses[i];
                    losses.Add(new BatchFormatLoss
                    {
                        Code = string.IsNullOrWhiteSpace(loss.FormatLimit) ? loss.Category.ToString() : loss.FormatLimit!,
                        Message = loss.Message,
                        Severity = loss.Severity switch
                        {
                            InterchangeLossSeverity.Info => ExportDiagnosticSeverity.Info,
                            InterchangeLossSeverity.Warning => ExportDiagnosticSeverity.Warning,
                            _ => ExportDiagnosticSeverity.Warning
                        }
                    });
                }

                BatchModelValidationInfo? validationInfo = profile.ValidateOutput
                    ? BuildModelValidationInfo(report)
                    : null;

                string primarySha256;
                long primaryBytes;
                if (!string.IsNullOrEmpty(report.Sha256Hex) && report.OutputBytes >= 0)
                {
                    primarySha256 = report.Sha256Hex.ToLowerInvariant();
                    primaryBytes = report.OutputBytes;
                }
                else
                {
                    primarySha256 = BatchExportManifest.ComputeFileSha256(stagedModelPath, cancellationToken);
                    primaryBytes = new FileInfo(stagedModelPath).Length;
                }

                bool validationFailed = validationInfo != null && !validationInfo.IsValid;
                if (validationFailed && _preset.Execution.FailOnModelValidationError)
                {
                    return new StagedFileCommit
                    {
                        TempPath = stagedModelPath,
                        FinalPath = resolved.FullPath,
                        StagingDir = stagingDir,
                        Entry = new BatchExportManifestEntry
                        {
                            SourceKey = sourceKey,
                            SerializedFileName = handle.SerializedFileName ?? string.Empty,
                            OriginalPath = handle.OriginalPath ?? string.Empty,
                            PathId = handle.PathID,
                            AssetType = handle.Type.ToString(),
                            AssetName = baseName,
                            Container = handle.Container ?? string.Empty,
                            UnityVersion = handle.UnityVersion ?? string.Empty,
                            SourceByteSize = handle.ByteSize,
                            SourceSha256 = sourceSha256,
                            OutputRelativePath = resolved.RelativePosixPath,
                            Status = BatchEntryStatus.Failed,
                            Sha256 = primarySha256,
                            OutputByteSize = primaryBytes,
                            AppliedConversions = conversions,
                            FormatLosses = losses,
                            ModelValidation = validationInfo,
                            CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                            FailureCode = "ModelValidationFailed",
                            FailureMessage = string.Join("; ", validationInfo!.Errors)
                        }
                    };
                }

                return new StagedFileCommit
                {
                    TempPath = stagedModelPath,
                    FinalPath = resolved.FullPath,
                    StagingDir = stagingDir,
                    Entry = new BatchExportManifestEntry
                    {
                        SourceKey = sourceKey,
                        SerializedFileName = handle.SerializedFileName ?? string.Empty,
                        OriginalPath = handle.OriginalPath ?? string.Empty,
                        PathId = handle.PathID,
                        AssetType = handle.Type.ToString(),
                        AssetName = baseName,
                        Container = handle.Container ?? string.Empty,
                        UnityVersion = handle.UnityVersion ?? string.Empty,
                        SourceByteSize = handle.ByteSize,
                        SourceSha256 = sourceSha256,
                        OutputRelativePath = resolved.RelativePosixPath,
                        Status = BatchEntryStatus.Exported,
                        Sha256 = primarySha256,
                        OutputByteSize = primaryBytes,
                        AppliedConversions = conversions,
                        FormatLosses = losses,
                        ModelValidation = validationInfo,
                        CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
                    }
                };
            }
            catch
            {
                TryDeleteDirectory(stagingDir);
                throw;
            }
        }

        private StagedFileCommit StageSingleFile(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            int? sliceIndex,
            ResolvedExportPath resolved,
            string fullOutputRoot,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            bool dryRun,
            List<string> conversions,
            List<BatchFormatLoss> losses,
            Action<Stream>? writeToStream = null,
            Action<string>? writeToPath = null,
            Action<string, string, List<BatchCompanionArtifact>>? writeCompanionsAfterCommit = null,
            CancellationToken cancellationToken = default)
        {
            if (resolved.SkippedDueToCollision || resolved.FailedDueToCollision)
            {
                return new StagedFileCommit { Entry = BuildCollisionEntry(handle, sourceKey, sourceSha256, baseName, sliceIndex, resolved) };
            }

            if (TryVerifyResumableEntry(
                    sourceKey,
                    sourceSha256,
                    resolved.RelativePosixPath,
                    resolved.FullPath,
                    fullOutputRoot,
                    sliceIndex,
                    previousByKey,
                    out var validPrevious,
                    cancellationToken))
            {
                return new StagedFileCommit { Entry = BuildResumedEntry(handle, sourceKey, sourceSha256, baseName, sliceIndex, resolved, validPrevious) };
            }

            if (dryRun)
            {
                return new StagedFileCommit { Entry = BuildPlannedEntry(handle, sourceKey, sourceSha256, baseName, sliceIndex, resolved, conversions, losses) };
            }

            if (TryHandleExistingOverwritePolicy(handle, sourceKey, sourceSha256, baseName, sliceIndex, resolved, out var existingEntry, cancellationToken))
            {
                return new StagedFileCommit { Entry = existingEntry! };
            }

            string tempPath = resolved.FullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            string sha256;
            long byteLength;
            try
            {
                EnsureParentDirectory(resolved.FullPath);
                if (writeToStream != null)
                {
                    using var fs = new FileStream(
                        tempPath,
                        FileMode.CreateNew,
                        FileAccess.Write,
                        FileShare.None,
                        64 * 1024,
                        FileOptions.SequentialScan);
                    using var hashing = new HashingWriteStream(fs, leaveOpen: true);
                    writeToStream(hashing);
                    cancellationToken.ThrowIfCancellationRequested();
                    hashing.Flush();
                    fs.Flush();
                    byteLength = hashing.BytesWritten;
                    sha256 = hashing.CompleteHashHex();
                }
                else
                {
                    writeToPath!(tempPath);
                    cancellationToken.ThrowIfCancellationRequested();
                    sha256 = BatchExportManifest.ComputeFileSha256(tempPath, cancellationToken);
                    byteLength = new FileInfo(tempPath).Length;
                }

                cancellationToken.ThrowIfCancellationRequested();
                return new StagedFileCommit
                {
                    TempPath = tempPath,
                    FinalPath = resolved.FullPath,
                    WriteCompanionsAfterCommit = writeCompanionsAfterCommit,
                    Entry = new BatchExportManifestEntry
                    {
                        SourceKey = sourceKey,
                        SerializedFileName = handle.SerializedFileName ?? string.Empty,
                        OriginalPath = handle.OriginalPath ?? string.Empty,
                        PathId = handle.PathID,
                        SliceIndex = sliceIndex,
                        AssetType = handle.Type.ToString(),
                        AssetName = baseName,
                        Container = handle.Container ?? string.Empty,
                        UnityVersion = handle.UnityVersion ?? string.Empty,
                        SourceByteSize = handle.ByteSize,
                        SourceSha256 = sourceSha256,
                        OutputRelativePath = resolved.RelativePosixPath,
                        Status = BatchEntryStatus.Exported,
                        Sha256 = sha256,
                        OutputByteSize = byteLength,
                        AppliedConversions = conversions,
                        FormatLosses = losses,
                        CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
                    }
                };
            }
            catch (SkipExportException skipEx)
            {
                TryDeleteFile(tempPath);
                return new StagedFileCommit
                {
                    Entry = new BatchExportManifestEntry
                    {
                        SourceKey = sourceKey,
                        SerializedFileName = handle.SerializedFileName ?? string.Empty,
                        OriginalPath = handle.OriginalPath ?? string.Empty,
                        PathId = handle.PathID,
                        SliceIndex = sliceIndex,
                        AssetType = handle.Type.ToString(),
                        AssetName = baseName,
                        Container = handle.Container ?? string.Empty,
                        UnityVersion = handle.UnityVersion ?? string.Empty,
                        SourceByteSize = handle.ByteSize,
                        SourceSha256 = sourceSha256,
                        OutputRelativePath = resolved.RelativePosixPath,
                        Status = BatchEntryStatus.Skipped,
                        CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                        FailureCode = skipEx.Code,
                        FailureMessage = skipEx.Message
                    }
                };
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }

        private ModelExportProfile ResolveEffectiveModelProfile()
        {
            ModelExportProfile? baseProfile = null;
            if (!string.IsNullOrWhiteSpace(_preset.Format.ModelProfileName))
            {
                ModelExportProfile.TryGetByName(_preset.Format.ModelProfileName, out baseProfile);
            }

            var targetFormat = _preset.Format.ModelFormat;
            bool validate = _preset.Format.ValidateModels;
            var usdOpts = _preset.Format.UsdOptions?.ToUsdExportOptions();

            if (baseProfile != null && baseProfile.Format == targetFormat)
            {
                return new ModelExportProfile
                {
                    Name = baseProfile.Name,
                    Workflow = baseProfile.Workflow,
                    Format = baseProfile.Format,
                    FbxAscii = baseProfile.FbxAscii,
                    FbxVersionIndex = baseProfile.FbxVersionIndex,
                    CoordinateConvention = baseProfile.CoordinateConvention,
                    ScaleFactor = baseProfile.ScaleFactor,
                    IncludeSkins = baseProfile.IncludeSkins,
                    IncludeAnimations = baseProfile.IncludeAnimations,
                    IncludeBlendShapes = baseProfile.IncludeBlendShapes,
                    IncludeVertexColors = baseProfile.IncludeVertexColors,
                    IncludeTangents = baseProfile.IncludeTangents,
                    MaxUvChannels = baseProfile.MaxUvChannels,
                    CombineMeshes = baseProfile.CombineMeshes,
                    EnableInstancing = baseProfile.EnableInstancing,
                    CastToBone = baseProfile.CastToBone,
                    BoneSize = baseProfile.BoneSize,
                    AnimationSampling = baseProfile.AnimationSampling,
                    DependencyScope = baseProfile.DependencyScope,
                    WriteCompanionReport = false,
                    ValidateOutput = validate && (_preset.Format.UsdOptions?.ValidateOutput ?? true),
                    UsdOptions = usdOpts ?? baseProfile.UsdOptions
                };
            }

            return targetFormat switch
            {
                ModelExportFormat.Glb => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.GameEngineGodot.Name,
                    Workflow = ModelWorkflowKind.GameEngine,
                    Format = ModelExportFormat.Glb,
                    CoordinateConvention = ExportCoordinateConvention.GltfRightHandedYUpMeters,
                    ValidateOutput = validate
                },
                ModelExportFormat.Gltf => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.VisualizationWebGltf.Name,
                    Workflow = ModelWorkflowKind.Visualization,
                    Format = ModelExportFormat.Gltf,
                    CoordinateConvention = ExportCoordinateConvention.GltfRightHandedYUpMeters,
                    ValidateOutput = validate
                },
                ModelExportFormat.Usda => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.VisualizationUsda.Name,
                    Workflow = ModelWorkflowKind.Visualization,
                    Format = ModelExportFormat.Usda,
                    CoordinateConvention = (usdOpts?.UpAxis == UpAxisKind.ZUp)
                        ? ExportCoordinateConvention.FbxRightHandedZUpMeters
                        : ExportCoordinateConvention.GltfRightHandedYUpMeters,
                    IncludeSkins = false,
                    IncludeAnimations = false,
                    IncludeBlendShapes = false,
                    IncludeTangents = false,
                    ValidateOutput = validate && (_preset.Format.UsdOptions?.ValidateOutput ?? true),
                    UsdOptions = usdOpts ?? ModelExportProfile.VisualizationUsda.UsdOptions
                },
                ModelExportFormat.Usdz => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.VisualizationUsdz.Name,
                    Workflow = ModelWorkflowKind.Visualization,
                    Format = ModelExportFormat.Usdz,
                    CoordinateConvention = (usdOpts?.UpAxis == UpAxisKind.ZUp)
                        ? ExportCoordinateConvention.FbxRightHandedZUpMeters
                        : ExportCoordinateConvention.GltfRightHandedYUpMeters,
                    IncludeSkins = false,
                    IncludeAnimations = false,
                    IncludeBlendShapes = false,
                    IncludeTangents = false,
                    ValidateOutput = validate && (_preset.Format.UsdOptions?.ValidateOutput ?? true),
                    UsdOptions = usdOpts ?? ModelExportProfile.VisualizationUsdz.UsdOptions
                },
                _ => new ModelExportProfile
                {
                    Name = baseProfile?.Name ?? ModelExportProfile.ModelingMaya.Name,
                    Workflow = ModelWorkflowKind.Modeling,
                    Format = ModelExportFormat.Fbx,
                    FbxAscii = false,
                    FbxVersionIndex = 4,
                    CoordinateConvention = ExportCoordinateConvention.FbxRightHandedYUpCentimeters,
                    ValidateOutput = validate
                }
            };
        }

        private static IImported BuildImportedFromSingleMesh(Mesh mesh, string baseName)
        {
            mesh.EnsureProcessed();
            int vertexCount = mesh.m_VertexCount;
            var root = new ImportedFrame { Name = "SceneRoot", LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            var meshFrame = new ImportedFrame { Name = baseName, LocalPosition = Vector3.Zero, LocalRotation = Vector3.Zero, LocalScale = Vector3.One };
            root.AddChild(meshFrame);

            int posStride = mesh.m_Vertices != null && vertexCount > 0 ? mesh.m_Vertices.Length / vertexCount : 3;
            if (posStride < 3) posStride = 3;

            var positions = new float[vertexCount * 3];
            for (int i = 0; i < vertexCount; i++)
            {
                int src = i * posStride;
                int dst = i * 3;
                // Unity LH -> canonical RH Y-up via X reflection.
                positions[dst] = -mesh.m_Vertices![src];
                positions[dst + 1] = mesh.m_Vertices[src + 1];
                positions[dst + 2] = mesh.m_Vertices[src + 2];
            }

            float[]? normals = null;
            bool hasNormal = mesh.m_Normals != null && mesh.m_Normals.Length >= vertexCount * 3;
            if (hasNormal)
            {
                int nStride = mesh.m_Normals!.Length / vertexCount;
                if (nStride < 3) nStride = 3;
                normals = new float[vertexCount * 3];
                for (int i = 0; i < vertexCount; i++)
                {
                    int src = i * nStride;
                    int dst = i * 3;
                    normals[dst] = -mesh.m_Normals[src];
                    normals[dst + 1] = mesh.m_Normals[src + 1];
                    normals[dst + 2] = mesh.m_Normals[src + 2];
                }
            }

            float[]? tangents = null;
            bool hasTangent = mesh.m_Tangents != null && mesh.m_Tangents.Length >= vertexCount * 4;
            if (hasTangent)
            {
                tangents = new float[vertexCount * 4];
                for (int i = 0; i < vertexCount; i++)
                {
                    int o = i * 4;
                    tangents[o] = -mesh.m_Tangents![o];
                    tangents[o + 1] = mesh.m_Tangents[o + 1];
                    tangents[o + 2] = mesh.m_Tangents[o + 2];
                    tangents[o + 3] = -mesh.m_Tangents[o + 3];
                }
            }

            float[]? colors = null;
            bool hasColor = mesh.m_Colors != null && mesh.m_Colors.Length >= vertexCount * 4;
            if (hasColor)
            {
                colors = new float[vertexCount * 4];
                Array.Copy(mesh.m_Colors!, colors, vertexCount * 4);
            }

            float[]?[] rawUvs =
            {
                mesh.m_UV0, mesh.m_UV1, mesh.m_UV2, mesh.m_UV3,
                mesh.m_UV4, mesh.m_UV5, mesh.m_UV6, mesh.m_UV7
            };
            var hasUv = new bool[8];
            var flatUvs = new float[]?[8];
            for (int u = 0; u < 8; u++)
            {
                var srcUv = rawUvs[u];
                if (srcUv != null && srcUv.Length >= vertexCount * 2)
                {
                    int uvStride = srcUv.Length / vertexCount;
                    if (uvStride < 2) uvStride = 2;
                    var dstUv = new float[vertexCount * 2];
                    for (int i = 0; i < vertexCount; i++)
                    {
                        dstUv[i * 2] = srcUv[i * uvStride];
                        dstUv[i * 2 + 1] = srcUv[i * uvStride + 1];
                    }
                    hasUv[u] = true;
                    flatUvs[u] = dstUv;
                }
            }

            var indices = new List<int>(mesh.m_Indices?.Count ?? 0);
            var flatSubmeshes = new List<ImportedFlatSubmesh>();
            if (mesh.m_SubMeshes != null && mesh.m_SubMeshes.Length > 0 && mesh.m_Indices != null)
            {
                int indexCursor = 0;
                for (int s = 0; s < mesh.m_SubMeshes.Length; s++)
                {
                    var sub = mesh.m_SubMeshes[s];
                    int count = (int)sub.indexCount;
                    if (sub.topology != GfxPrimitiveType.Triangles || count < 3)
                    {
                        indexCursor += count;
                        continue;
                    }

                    int startOut = indices.Count;
                    int end = Math.Min(indexCursor + count, mesh.m_Indices.Count);
                    for (int idx = indexCursor; idx + 2 < end; idx += 3)
                    {
                        int i0 = (int)mesh.m_Indices[idx];
                        int i1 = (int)mesh.m_Indices[idx + 1];
                        int i2 = (int)mesh.m_Indices[idx + 2];
                        if ((uint)i0 < (uint)vertexCount && (uint)i1 < (uint)vertexCount && (uint)i2 < (uint)vertexCount)
                        {
                            // Flip winding order for X-reflection handedness conversion.
                            indices.Add(i0);
                            indices.Add(i2);
                            indices.Add(i1);
                        }
                    }

                    int emittedCount = indices.Count - startOut;
                    if (emittedCount > 0)
                    {
                        flatSubmeshes.Add(new ImportedFlatSubmesh
                        {
                            Material = "DefaultMaterial",
                            BaseVertex = 0,
                            IndexOffset = startOut,
                            IndexCount = emittedCount
                        });
                    }
                    indexCursor += count;
                }
            }
            else if (mesh.m_Indices != null && mesh.m_Indices.Count >= 3)
            {
                for (int idx = 0; idx + 2 < mesh.m_Indices.Count; idx += 3)
                {
                    int i0 = (int)mesh.m_Indices[idx];
                    int i1 = (int)mesh.m_Indices[idx + 1];
                    int i2 = (int)mesh.m_Indices[idx + 2];
                    if ((uint)i0 < (uint)vertexCount && (uint)i1 < (uint)vertexCount && (uint)i2 < (uint)vertexCount)
                    {
                        indices.Add(i0);
                        indices.Add(i2);
                        indices.Add(i1);
                    }
                }
                if (indices.Count > 0)
                {
                    flatSubmeshes.Add(new ImportedFlatSubmesh
                    {
                        Material = "DefaultMaterial",
                        BaseVertex = 0,
                        IndexOffset = 0,
                        IndexCount = indices.Count
                    });
                }
            }

            var impMesh = new ImportedMesh
            {
                Path = meshFrame.Path,
                SourceMeshName = baseName,
                GeometryKey = $"mesh_{mesh.m_PathID}",
                TargetFrame = meshFrame,
                hasNormal = hasNormal,
                hasTangent = hasTangent,
                hasColor = hasColor,
                hasUV = hasUv
            };
            impMesh.SetFlatData(new ImportedFlatMeshData
            {
                VertexCount = vertexCount,
                Positions = positions,
                Normals = normals,
                Tangents = tangents,
                Colors = colors,
                Uvs = flatUvs,
                Indices = indices.ToArray(),
                Submeshes = flatSubmeshes.ToArray()
            });

            return new SingleMeshImported
            {
                RootFrame = root,
                MeshList = new List<ImportedMesh> { impMesh },
                MaterialList = new List<ImportedMaterial>
                {
                    new() { Name = "DefaultMaterial", Diffuse = new Color(0.8f, 0.8f, 0.8f, 1f), Roughness = 0.5f, Metallic = 0f }
                }
            };
        }

        private sealed class SingleMeshImported : IImported
        {
            public ImportedFrame RootFrame { get; set; } = new();
            public List<ImportedMesh> MeshList { get; set; } = new();
            public List<ImportedMaterial> MaterialList { get; set; } = new();
            public List<ImportedTexture> TextureList { get; set; } = new();
            public List<ImportedKeyframedAnimation> AnimationList { get; set; } = new();
            public List<ImportedMorph> MorphList { get; set; } = new();
            public List<ImportedCamera> CameraList { get; set; } = new();
            public List<ImportedLight> LightList { get; set; } = new();
        }

        private bool TryHandleExistingOverwritePolicy(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            int? sliceIndex,
            ResolvedExportPath resolved,
            out BatchExportManifestEntry? resultEntry,
            CancellationToken cancellationToken)
        {
            resultEntry = null;
            if (!File.Exists(resolved.FullPath))
            {
                return false;
            }

            if (_preset.Execution.OverwritePolicy == ExportOverwritePolicy.SkipExisting)
            {
                string existingHash = BatchExportManifest.ComputeFileSha256(resolved.FullPath, cancellationToken);
                long existingLen = new FileInfo(resolved.FullPath).Length;
                resultEntry = new BatchExportManifestEntry
                {
                    SourceKey = sourceKey,
                    SerializedFileName = handle.SerializedFileName ?? string.Empty,
                    OriginalPath = handle.OriginalPath ?? string.Empty,
                    PathId = handle.PathID,
                    SliceIndex = sliceIndex,
                    AssetType = handle.Type.ToString(),
                    AssetName = baseName,
                    Container = handle.Container ?? string.Empty,
                    UnityVersion = handle.UnityVersion ?? string.Empty,
                    SourceByteSize = handle.ByteSize,
                    SourceSha256 = sourceSha256,
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.Skipped,
                    Sha256 = existingHash,
                    OutputByteSize = existingLen,
                    CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                    FailureCode = "ExistingFileSkipped",
                    FailureMessage = $"Skipped existing file at '{resolved.RelativePosixPath}'."
                };
                return true;
            }

            if (_preset.Execution.OverwritePolicy == ExportOverwritePolicy.FailOnExisting)
            {
                resultEntry = new BatchExportManifestEntry
                {
                    SourceKey = sourceKey,
                    SerializedFileName = handle.SerializedFileName ?? string.Empty,
                    OriginalPath = handle.OriginalPath ?? string.Empty,
                    PathId = handle.PathID,
                    SliceIndex = sliceIndex,
                    AssetType = handle.Type.ToString(),
                    AssetName = baseName,
                    Container = handle.Container ?? string.Empty,
                    UnityVersion = handle.UnityVersion ?? string.Empty,
                    SourceByteSize = handle.ByteSize,
                    SourceSha256 = sourceSha256,
                    OutputRelativePath = resolved.RelativePosixPath,
                    Status = BatchEntryStatus.Failed,
                    CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null,
                    FailureCode = "ExistingFileConflict",
                    FailureMessage = $"Output file already exists at '{resolved.RelativePosixPath}'."
                };
                return true;
            }

            return false;
        }

        private bool TryVerifyResumableEntry(
            string sourceKey,
            string currentSourceSha256,
            string relativePath,
            string fullPath,
            string fullOutputRoot,
            int? sliceIndex,
            Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> previousByKey,
            out BatchExportManifestEntry validPrevious,
            CancellationToken cancellationToken)
        {
            validPrevious = null!;
            if (previousByKey.Count == 0
                || !_preset.Execution.ResumeEnabled
                || _preset.Execution.OverwritePolicy == ExportOverwritePolicy.OverwriteAll)
            {
                return false;
            }

            if (!previousByKey.TryGetValue((sourceKey, relativePath, sliceIndex), out var prev))
            {
                return false;
            }

            if (prev.Status is not (BatchEntryStatus.Exported or BatchEntryStatus.ResumedSkipped)
                || string.IsNullOrWhiteSpace(prev.Sha256)
                || !File.Exists(fullPath))
            {
                return false;
            }

            // If both manifests recorded a source SHA-256 and the source changed, force re-export.
            if (!string.IsNullOrWhiteSpace(prev.SourceSha256)
                && !string.IsNullOrWhiteSpace(currentSourceSha256)
                && !string.Equals(prev.SourceSha256, currentSourceSha256, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            try
            {
                if (_preset.Execution.VerifyChecksumsOnResume)
                {
                    var fi = new FileInfo(fullPath);
                    if (prev.OutputByteSize > 0 && fi.Length != prev.OutputByteSize)
                    {
                        return false;
                    }

                    string currentHash = BatchExportManifest.ComputeFileSha256(fullPath, cancellationToken);
                    if (!string.Equals(currentHash, prev.Sha256, StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                // Verify companion artifacts as well so corrupted/missing metadata sidecars trigger clean re-export.
                if (prev.CompanionArtifacts != null && prev.CompanionArtifacts.Count > 0)
                {
                    for (int i = 0; i < prev.CompanionArtifacts.Count; i++)
                    {
                        var artifact = prev.CompanionArtifacts[i];
                        if (string.IsNullOrWhiteSpace(artifact.RelativePath))
                        {
                            return false;
                        }

                        string companionFull = SafePathValidator.ResolveSafeOutputPath(
                            fullOutputRoot,
                            artifact.RelativePath,
                            validateNoSymlinkEscape: true);
                        if (!File.Exists(companionFull))
                        {
                            return false;
                        }

                        if (_preset.Execution.VerifyChecksumsOnResume && !string.IsNullOrWhiteSpace(artifact.Sha256))
                        {
                            if (artifact.ByteSize > 0 && new FileInfo(companionFull).Length != artifact.ByteSize)
                            {
                                return false;
                            }
                            string companionHash = BatchExportManifest.ComputeFileSha256(companionFull, cancellationToken);
                            if (!string.Equals(companionHash, artifact.Sha256, StringComparison.OrdinalIgnoreCase))
                            {
                                return false;
                            }
                        }
                    }
                }

                validPrevious = prev;
                return true;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return false;
            }
        }

        private static BatchExportManifestEntry BuildCollisionEntry(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            int? sliceIndex,
            ResolvedExportPath resolved)
        {
            bool skipped = resolved.SkippedDueToCollision;
            return new BatchExportManifestEntry
            {
                SourceKey = sourceKey,
                SerializedFileName = handle.SerializedFileName ?? string.Empty,
                OriginalPath = handle.OriginalPath ?? string.Empty,
                PathId = handle.PathID,
                SliceIndex = sliceIndex,
                AssetType = handle.Type.ToString(),
                AssetName = baseName,
                Container = handle.Container ?? string.Empty,
                UnityVersion = handle.UnityVersion ?? string.Empty,
                SourceByteSize = handle.ByteSize,
                SourceSha256 = sourceSha256,
                OutputRelativePath = resolved.RelativePosixPath,
                Status = skipped ? BatchEntryStatus.Skipped : BatchEntryStatus.Failed,
                CollisionResolvedFrom = resolved.CollisionOriginalRelativePath,
                FailureCode = skipped ? "PathCollisionSkipped" : "PathCollisionFailed",
                FailureMessage = skipped
                    ? $"Skipped due to path collision at '{resolved.RelativePosixPath}'."
                    : $"Failed due to path collision at '{resolved.RelativePosixPath}'."
            };
        }

        private static BatchExportManifestEntry BuildResumedEntry(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            int? sliceIndex,
            ResolvedExportPath resolved,
            BatchExportManifestEntry validPrevious)
        {
            return new BatchExportManifestEntry
            {
                SourceKey = sourceKey,
                SerializedFileName = handle.SerializedFileName ?? string.Empty,
                OriginalPath = handle.OriginalPath ?? string.Empty,
                PathId = handle.PathID,
                SliceIndex = sliceIndex,
                AssetType = handle.Type.ToString(),
                AssetName = baseName,
                Container = handle.Container ?? string.Empty,
                UnityVersion = handle.UnityVersion ?? string.Empty,
                SourceByteSize = handle.ByteSize,
                SourceSha256 = !string.IsNullOrWhiteSpace(sourceSha256) ? sourceSha256 : validPrevious.SourceSha256,
                OutputRelativePath = resolved.RelativePosixPath,
                Status = BatchEntryStatus.ResumedSkipped,
                Sha256 = validPrevious.Sha256,
                OutputByteSize = validPrevious.OutputByteSize,
                AppliedConversions = new List<string>(validPrevious.AppliedConversions),
                FormatLosses = new List<BatchFormatLoss>(validPrevious.FormatLosses),
                ModelValidation = validPrevious.ModelValidation,
                CompanionArtifacts = validPrevious.CompanionArtifacts != null
                    ? new List<BatchCompanionArtifact>(validPrevious.CompanionArtifacts)
                    : null,
                CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
            };
        }

        private static BatchExportManifestEntry BuildPlannedEntry(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string baseName,
            int? sliceIndex,
            ResolvedExportPath resolved,
            List<string> conversions,
            List<BatchFormatLoss> losses)
        {
            return new BatchExportManifestEntry
            {
                SourceKey = sourceKey,
                SerializedFileName = handle.SerializedFileName ?? string.Empty,
                OriginalPath = handle.OriginalPath ?? string.Empty,
                PathId = handle.PathID,
                SliceIndex = sliceIndex,
                AssetType = handle.Type.ToString(),
                AssetName = baseName,
                Container = handle.Container ?? string.Empty,
                UnityVersion = handle.UnityVersion ?? string.Empty,
                SourceByteSize = handle.ByteSize,
                SourceSha256 = sourceSha256,
                OutputRelativePath = resolved.RelativePosixPath,
                Status = BatchEntryStatus.Planned,
                AppliedConversions = conversions,
                FormatLosses = losses,
                CollisionResolvedFrom = resolved.HadCollision ? resolved.CollisionOriginalRelativePath : null
            };
        }

        private HashSet<SpriteMetadataFormat> GetEffectiveSpriteMetadataFormats()
        {
            if (_preset.Format.SpriteMetadataFormats == null || _preset.Format.SpriteMetadataFormats.Count == 0)
            {
                return new HashSet<SpriteMetadataFormat> { SpriteMetadataFormat.Json };
            }
            return new HashSet<SpriteMetadataFormat>(_preset.Format.SpriteMetadataFormats);
        }

        private static BatchCompanionArtifact BuildCompanionArtifact(
            string fullOutputRoot,
            string fullFilePath,
            string kind,
            CancellationToken cancellationToken)
        {
            string relPosix = Path.GetRelativePath(fullOutputRoot, fullFilePath).Replace('\\', '/');
            long byteSize = new FileInfo(fullFilePath).Length;
            string sha256 = BatchExportManifest.ComputeFileSha256(fullFilePath, cancellationToken);
            return new BatchCompanionArtifact
            {
                RelativePath = relPosix,
                Kind = kind,
                Sha256 = sha256,
                ByteSize = byteSize
            };
        }

        private static void WriteAtomicText(string fullPath, Action<TextWriter> writeAction)
        {
            EnsureParentDirectory(fullPath);
            string tmp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                using (var sw = new StreamWriter(fs, Utf8NoBom, 64 * 1024) { NewLine = "\n" })
                {
                    writeAction(sw);
                    sw.Flush();
                }
                File.Move(tmp, fullPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tmp);
                throw;
            }
        }

        private static void WriteAtomicJson(string fullPath, object payload)
        {
            EnsureParentDirectory(fullPath);
            string tmp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 64 * 1024))
                {
                    JsonSerializer.Serialize(fs, payload, BatchExportManifest.JsonOptions);
                    fs.Flush();
                }
                File.Move(tmp, fullPath, overwrite: true);
            }
            catch
            {
                TryDeleteFile(tmp);
                throw;
            }
        }

        private static Dictionary<(string SourceKey, string OutputRelativePath, int? SliceIndex), BatchExportManifestEntry> BuildPreviousEntryLookup(
            BatchExportManifest? previousManifest)
        {
            var dict = new Dictionary<(string, string, int?), BatchExportManifestEntry>();
            if (previousManifest == null || previousManifest.Entries.Count == 0)
            {
                return dict;
            }

            for (int i = 0; i < previousManifest.Entries.Count; i++)
            {
                var entry = previousManifest.Entries[i];
                if (entry.Status is BatchEntryStatus.Exported or BatchEntryStatus.ResumedSkipped
                    && !string.IsNullOrWhiteSpace(entry.OutputRelativePath)
                    && !string.IsNullOrWhiteSpace(entry.Sha256))
                {
                    dict[(entry.SourceKey, entry.OutputRelativePath, entry.SliceIndex)] = entry;
                }
            }

            return dict;
        }

        private static List<BatchFormatLoss> CollectTextureFormatLosses(TextureFormat sourceFormat, ImageFormat targetFormat, bool webpLossless)
        {
            var losses = new List<BatchFormatLoss>();

            if (HdrTextureExporter.IsHdrFormat(sourceFormat))
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "HdrClampedToLdr",
                    Message = $"HDR texture format '{sourceFormat}' was tone-mapped/clamped to 8-bit LDR '{targetFormat}'.",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            if (targetFormat == ImageFormat.Jpeg && TextureFormatHasAlpha(sourceFormat))
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "AlphaChannelDiscarded",
                    Message = $"Texture format '{sourceFormat}' has an alpha channel that JPEG does not support.",
                    Severity = ExportDiagnosticSeverity.Warning
                });
            }

            if (targetFormat == ImageFormat.Jpeg || (targetFormat == ImageFormat.Webp && !webpLossless))
            {
                losses.Add(new BatchFormatLoss
                {
                    Code = "LossyImageCompression",
                    Message = $"Exported with lossy '{targetFormat}' compression.",
                    Severity = ExportDiagnosticSeverity.Info
                });
            }

            return losses;
        }

        private static bool TextureFormatHasAlpha(TextureFormat format)
        {
            return format is TextureFormat.Alpha8
                or TextureFormat.ARGB4444
                or TextureFormat.RGBA32
                or TextureFormat.ARGB32
                or TextureFormat.DXT5
                or TextureFormat.DXT5Crunched
                or TextureFormat.RGBA4444
                or TextureFormat.BGRA32
                or TextureFormat.RGBAHalf
                or TextureFormat.RGBAFloat
                or TextureFormat.ARGBFloat
                or TextureFormat.BC7
                or TextureFormat.PVRTC_RGBA2
                or TextureFormat.PVRTC_RGBA4
                or TextureFormat.ETC2_RGBA1
                or TextureFormat.ETC2_RGBA8
                or TextureFormat.ETC2_RGBA8Crunched
                or TextureFormat.ASTC_RGB_4x4
                or TextureFormat.ASTC_RGB_5x5
                or TextureFormat.ASTC_RGB_6x6
                or TextureFormat.ASTC_RGB_8x8
                or TextureFormat.ASTC_RGB_10x10
                or TextureFormat.ASTC_RGB_12x12
                or TextureFormat.ASTC_RGBA_4x4
                or TextureFormat.ASTC_RGBA_5x5
                or TextureFormat.ASTC_RGBA_6x6
                or TextureFormat.ASTC_RGBA_8x8
                or TextureFormat.ASTC_RGBA_10x10
                or TextureFormat.ASTC_RGBA_12x12
                or TextureFormat.ASTC_HDR_4x4
                or TextureFormat.ASTC_HDR_5x5
                or TextureFormat.ASTC_HDR_6x6
                or TextureFormat.ASTC_HDR_8x8
                or TextureFormat.ASTC_HDR_10x10
                or TextureFormat.ASTC_HDR_12x12;
        }

        private static string GetSourceKey(AssetHandle handle, IBatchDependencyResolver? resolver)
        {
            if (resolver != null)
            {
                return resolver.GetAssetKey(handle).FormattedKey;
            }

            return BatchAssetKey.FromHandle(handle).FormattedKey;
        }

        private static string GetExportBaseName(AssetHandle handle, Object obj)
        {
            string? name = obj is NamedObject named && !string.IsNullOrWhiteSpace(named.m_Name)
                ? named.m_Name
                : handle.Name;

            bool genericName = string.IsNullOrWhiteSpace(name)
                || name.StartsWith("Unnamed_", StringComparison.Ordinal)
                || name == $"{handle.TypeString}_{handle.PathID.ToString(CultureInfo.InvariantCulture)}";

            if (genericName)
            {
                string? display = obj switch
                {
                    Shader shader => AssetExportHelper.GetShaderName(shader),
                    MonoBehaviour behaviour => behaviour.GetDisplayName(),
                    Component component => component.m_GameObject.TryGet(out var gameObject) ? gameObject.m_Name : null,
                    _ => null
                };

                if (!string.IsNullOrWhiteSpace(display))
                {
                    return display;
                }
            }

            return !string.IsNullOrWhiteSpace(name)
                ? name
                : $"{handle.TypeString}_{handle.PathID.ToString(CultureInfo.InvariantCulture)}";
        }

        private AssemblyLoader? GetAssemblyLoader()
        {
            if (_assemblyLoader == null && !string.IsNullOrWhiteSpace(_preset.Format.AssembliesDirectory))
            {
                lock (_engineInitLock)
                {
                    if (_assemblyLoader == null)
                    {
                        var loader = new AssemblyLoader();
                        loader.Load(_preset.Format.AssembliesDirectory);
                        _assemblyLoader = loader;
                    }
                }
            }

            return _assemblyLoader;
        }

        private void EnsureAnimationMaps(BatchRunContext runContext)
        {
            if (Volatile.Read(ref _bonePathHash) != null)
            {
                return;
            }

            lock (_engineInitLock)
            {
                if (_bonePathHash != null)
                {
                    return;
                }

                var bonePathHash = new Dictionary<uint, string>();
                var morphChannelNames = new Dictionary<uint, string>();

                var handles = ExportFilterEvaluator.GetAllHandles(_assetsManager)
                    .Where(h => h.Type is ClassIDType.Transform or ClassIDType.RectTransform or ClassIDType.Avatar or ClassIDType.Mesh)
                    .ToList();
                for (int i = 0; i < handles.Count; i++)
                {
                    var obj = ResolveHandleThreadSafe(handles[i], runContext);
                    if (obj == null)
                    {
                        continue;
                    }

                    AssetExportHelper.CollectBonePathHash(obj, bonePathHash);
                    AssetExportHelper.CollectMorphChannelNames(obj, morphChannelNames);
                }

                _morphChannelNames = morphChannelNames;
                Volatile.Write(ref _bonePathHash, bonePathHash);
            }
        }

        private static BatchExportManifestEntry CreateSimpleEntry(
            AssetHandle handle,
            string sourceKey,
            string sourceSha256,
            string assetName,
            string outputRelativePath,
            BatchEntryStatus status,
            string? failureCode = null,
            string? failureMessage = null)
        {
            return new BatchExportManifestEntry
            {
                SourceKey = sourceKey,
                SerializedFileName = handle.SerializedFileName ?? string.Empty,
                OriginalPath = handle.OriginalPath ?? string.Empty,
                PathId = handle.PathID,
                AssetType = handle.Type.ToString(),
                AssetName = assetName,
                Container = handle.Container ?? string.Empty,
                UnityVersion = handle.UnityVersion ?? string.Empty,
                SourceByteSize = handle.ByteSize,
                SourceSha256 = sourceSha256,
                OutputRelativePath = outputRelativePath,
                Status = status,
                FailureCode = failureCode,
                FailureMessage = failureMessage
            };
        }

        private static void EnsureParentDirectory(string filePath, string? rootDirectory = null)
        {
            SafePathGuard.ValidateWritableOutputPath(filePath, rootDirectory);
            string? dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir))
            {
                if (!string.IsNullOrEmpty(rootDirectory))
                {
                    SafePathGuard.EnsureSafeDirectory(rootDirectory, dir, allowEqualToRoot: true);
                }
                else
                {
                    Directory.CreateDirectory(dir);
                }
            }
        }

        private static void TryDeleteFile(string path)
        {
            try
            {
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch
            {
            }
        }

        private static void TryDeleteDirectory(string dir)
        {
            try
            {
                if (Directory.Exists(dir))
                {
                    Directory.Delete(dir, recursive: true);
                }
            }
            catch
            {
            }
        }

        private sealed class SkipExportException : Exception
        {
            public string Code { get; }

            public SkipExportException(string code, string message) : base(message)
            {
                Code = code;
            }
        }
    }
}
