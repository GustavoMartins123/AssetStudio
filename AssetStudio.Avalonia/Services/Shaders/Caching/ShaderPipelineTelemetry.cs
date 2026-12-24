using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Diagnostics;
using System.Threading;

namespace AssetStudio.Avalonia.Services.Shaders.Caching;

internal enum ShaderPipelineStage
{
    Parsing,
    BytecodeExtraction,
    Reflection,
    VariantSelection,
    KeywordResolution,
    DxbcToSpirV,
    DxilToSpirV,
    DxbcToGlsl,
    ShaderCompilation,
    PipelineCreation,
    BindingResolution,
    MaterialPreparation
}

internal readonly record struct ShaderStageMetricSnapshot(
    long Count,
    double TotalMs,
    long CacheHits,
    long DiskHits,
    long InFlightCoalesced);

internal sealed record ShaderPipelineTelemetrySnapshot(
    IReadOnlyDictionary<ShaderPipelineStage, ShaderStageMetricSnapshot> Stages,
    long AsyncBackgroundCompiles,
    long SyncDrawTimeCompiles,
    long UiThreadSyncCompiles,
    long DiskInvalidations,
    long DiskCorruptions,
    long RecompileCount,
    double TimeToFirstFrameMs)
{
    internal ShaderStageMetricSnapshot GetStage(ShaderPipelineStage stage) =>
        Stages.TryGetValue(stage, out var metric) ? metric : default;
}

/// <summary>
/// Lock-free telemetry recorder capturing per-stage shader processing timings, cache hit ratios,
/// single-flight coalescing, disk health, and thread execution context counts.
/// </summary>
internal sealed class ShaderPipelineTelemetryRecorder
{
    private const long UnsetFirstFrameBits = -1L;
    private static readonly ShaderPipelineStage[] AllStages = Enum.GetValues<ShaderPipelineStage>();

    private readonly StageCounters[] _stages;
    private int _uiThreadId;
    private long _asyncBackgroundCompiles;
    private long _syncDrawTimeCompiles;
    private long _uiThreadSyncCompiles;
    private long _diskInvalidations;
    private long _diskCorruptions;
    private long _recompileCount;
    private long _firstFrameBits = UnsetFirstFrameBits;

    internal ShaderPipelineTelemetryRecorder()
    {
        _stages = new StageCounters[AllStages.Length];
    }

    internal void RegisterUiThread(int threadId) => Volatile.Write(ref _uiThreadId, threadId);

    internal void ClearUiThread() => Volatile.Write(ref _uiThreadId, 0);

    internal void RecordStage(
        ShaderPipelineStage stage,
        long elapsedTicks,
        bool cacheHit = false,
        bool diskHit = false,
        bool coalesced = false)
    {
        int index = (int)stage;
        if ((uint)index >= (uint)_stages.Length)
        {
            return;
        }

        ref StageCounters counters = ref _stages[index];
        Interlocked.Increment(ref counters.Count);
        if (elapsedTicks > 0L)
        {
            Interlocked.Add(ref counters.ElapsedTicks, elapsedTicks);
        }
        if (cacheHit)
        {
            Interlocked.Increment(ref counters.CacheHits);
        }
        if (diskHit)
        {
            Interlocked.Increment(ref counters.DiskHits);
        }
        if (coalesced)
        {
            Interlocked.Increment(ref counters.InFlightCoalesced);
        }
    }

    /// <summary>
    /// Records a synchronous shader/pipeline compile check when executing on the registered UI thread.
    /// </summary>
    internal void RecordUiThreadCheck()
    {
        int registeredUiThread = Volatile.Read(ref _uiThreadId);
        if (registeredUiThread > 0 && Environment.CurrentManagedThreadId == registeredUiThread)
        {
            Interlocked.Increment(ref _uiThreadSyncCompiles);
        }
    }

    internal void RecordAsyncCompile() => Interlocked.Increment(ref _asyncBackgroundCompiles);

    /// <summary>
    /// Records a synchronous compile performed during draw execution.
    /// Call <see cref="RecordUiThreadCheck"/> separately when tracking UI-thread stalls.
    /// </summary>
    internal void RecordSyncDrawTimeCompile() => Interlocked.Increment(ref _syncDrawTimeCompiles);

    internal void RecordRecompile() => Interlocked.Increment(ref _recompileCount);

    internal void RecordDiskInvalidation() => Interlocked.Increment(ref _diskInvalidations);

    internal void RecordDiskCorruption() => Interlocked.Increment(ref _diskCorruptions);

    internal void MarkFirstFrameReady(double elapsedMs)
    {
        long bits = BitConverter.DoubleToInt64Bits(Math.Max(0.0, elapsedMs));
        Interlocked.CompareExchange(ref _firstFrameBits, bits, UnsetFirstFrameBits);
    }

    internal ShaderPipelineTelemetrySnapshot Snapshot()
    {
        double ticksToMs = 1000.0 / Stopwatch.Frequency;
        var builder = ImmutableDictionary.CreateBuilder<ShaderPipelineStage, ShaderStageMetricSnapshot>();
        for (int i = 0; i < AllStages.Length; i++)
        {
            ShaderPipelineStage stage = AllStages[i];
            ref StageCounters counters = ref _stages[(int)stage];
            long count = Interlocked.Read(ref counters.Count);
            long elapsedTicks = Interlocked.Read(ref counters.ElapsedTicks);
            long cacheHits = Interlocked.Read(ref counters.CacheHits);
            long diskHits = Interlocked.Read(ref counters.DiskHits);
            long coalesced = Interlocked.Read(ref counters.InFlightCoalesced);
            builder.Add(stage, new ShaderStageMetricSnapshot(count, elapsedTicks * ticksToMs, cacheHits, diskHits, coalesced));
        }

        long firstFrameBits = Interlocked.Read(ref _firstFrameBits);
        double firstFrameMs = firstFrameBits == UnsetFirstFrameBits
            ? 0.0
            : BitConverter.Int64BitsToDouble(firstFrameBits);

        return new ShaderPipelineTelemetrySnapshot(
            builder.ToImmutable(),
            Interlocked.Read(ref _asyncBackgroundCompiles),
            Interlocked.Read(ref _syncDrawTimeCompiles),
            Interlocked.Read(ref _uiThreadSyncCompiles),
            Interlocked.Read(ref _diskInvalidations),
            Interlocked.Read(ref _diskCorruptions),
            Interlocked.Read(ref _recompileCount),
            firstFrameMs);
    }

    internal void Reset()
    {
        for (int i = 0; i < _stages.Length; i++)
        {
            ref StageCounters counters = ref _stages[i];
            Interlocked.Exchange(ref counters.Count, 0L);
            Interlocked.Exchange(ref counters.ElapsedTicks, 0L);
            Interlocked.Exchange(ref counters.CacheHits, 0L);
            Interlocked.Exchange(ref counters.DiskHits, 0L);
            Interlocked.Exchange(ref counters.InFlightCoalesced, 0L);
        }

        Interlocked.Exchange(ref _asyncBackgroundCompiles, 0L);
        Interlocked.Exchange(ref _syncDrawTimeCompiles, 0L);
        Interlocked.Exchange(ref _uiThreadSyncCompiles, 0L);
        Interlocked.Exchange(ref _diskInvalidations, 0L);
        Interlocked.Exchange(ref _diskCorruptions, 0L);
        Interlocked.Exchange(ref _recompileCount, 0L);
        Interlocked.Exchange(ref _firstFrameBits, UnsetFirstFrameBits);
    }

    private struct StageCounters
    {
        internal long Count;
        internal long ElapsedTicks;
        internal long CacheHits;
        internal long DiskHits;
        internal long InFlightCoalesced;
    }
}
