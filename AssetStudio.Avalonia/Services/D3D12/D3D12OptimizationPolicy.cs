#nullable enable
using System;
using System.Collections.Generic;
using System.Text;

namespace AssetStudio.Avalonia.Services;

internal enum D3D12OptimizationStatus
{
    Enabled = 0,
    Unavailable = 1,
    DisabledByPolicy = 2,
    ForcedOn = 3,
    ForcedOff = 4
}

internal sealed record D3D12OptimizationDecision(
    string Name,
    string EnvVar,
    D3D12OptimizationStatus Status,
    bool Active,
    string Reason);

internal sealed record D3D12OptimizationPolicyReport(
    string AdapterName,
    bool IsSoftware,
    int ShaderModel,
    int BindingTier,
    int HeapTier,
    bool DxcAvailable,
    IReadOnlyList<D3D12OptimizationDecision> Decisions)
{
    public string Summary => FormatDiagnosticSummary();

    internal D3D12OptimizationDecision GetDecision(string name)
    {
        for (int i = 0; i < Decisions.Count; i++)
        {
            if (string.Equals(Decisions[i].Name, name, StringComparison.Ordinal))
                return Decisions[i];
        }
        throw new KeyNotFoundException($"Unknown D3D12 optimization decision '{name}'.");
    }

    internal bool TryGetDecision(string name, out D3D12OptimizationDecision? decision)
    {
        for (int i = 0; i < Decisions.Count; i++)
        {
            if (string.Equals(Decisions[i].Name, name, StringComparison.Ordinal))
            {
                decision = Decisions[i];
                return true;
            }
        }
        decision = null;
        return false;
    }

    internal string FormatDiagnosticSummary()
    {
        var sb = new StringBuilder(512);
        sb.Append(AdapterName);
        sb.Append(" (");
        sb.Append(IsSoftware ? "WARP" : "HW");
        sb.Append(", SM ");
        sb.Append(ShaderModel >> 4);
        sb.Append('.');
        sb.Append(ShaderModel & 15);
        sb.Append(", BindTier ");
        sb.Append(BindingTier);
        sb.Append(", HeapTier ");
        sb.Append(HeapTier);
        sb.Append(", DXC=");
        sb.Append(DxcAvailable ? "yes" : "no");
        sb.Append("): ");
        for (int i = 0; i < Decisions.Count; i++)
        {
            if (i > 0) sb.Append("; ");
            var d = Decisions[i];
            sb.Append(d.Name);
            sb.Append('=');
            sb.Append(d.Status);
            if (d.Status is D3D12OptimizationStatus.Unavailable or D3D12OptimizationStatus.DisabledByPolicy)
            {
                sb.Append('(');
                sb.Append(d.Reason);
                sb.Append(')');
            }
        }
        return sb.ToString();
    }
}

internal sealed class D3D12OptimizationPolicy
{
    internal const string EnvStateCache = "ASSETSTUDIO_D3D12_STATE_CACHE";
    internal const string EnvPersistentSrvTables = "ASSETSTUDIO_D3D12_PERSISTENT_SRV";
    internal const string EnvPoolDynamic = "ASSETSTUDIO_D3D12_POOL_DYNAMIC";
    internal const string EnvTrimUploads = "ASSETSTUDIO_D3D12_TRIM_UPLOADS";
    internal const string EnvGpuClear = "ASSETSTUDIO_D3D12_GPU_CLEAR";
    internal const string EnvBarrierBatch = "ASSETSTUDIO_D3D12_BARRIER_BATCH";
    internal const string EnvEnhancedBarriers = "ASSETSTUDIO_D3D12_ENHANCED_BARRIERS";
    internal const string EnvRootCbv = "ASSETSTUDIO_D3D12_ROOT_CBV";
    internal const string EnvBindless = "ASSETSTUDIO_D3D12_BINDLESS";
    internal const string EnvMdi = "ASSETSTUDIO_D3D12_MDI";
    internal const string EnvGpuDriven = "ASSETSTUDIO_D3D12_GPU_DRIVEN";
    internal const string EnvHeapBytes = "ASSETSTUDIO_D3D12_HEAP_BYTES";
    internal const string EnvAliasing = "ASSETSTUDIO_D3D12_ALIASING";
    internal const string EnvPipelineLibrary = "ASSETSTUDIO_D3D12_PIPELINE_LIBRARY";
    internal const string EnvPresent = "ASSETSTUDIO_D3D12_PRESENT";
    internal const string EnvCopyQueue = "ASSETSTUDIO_D3D12_COPY_QUEUE";
    internal const string EnvAsyncCompute = "ASSETSTUDIO_D3D12_ASYNC_COMPUTE";
    internal const string EnvAsyncComputeCull = "ASSETSTUDIO_D3D12_ASYNC_COMPUTE_CULL";
    internal const string EnvParallelRecord = "ASSETSTUDIO_D3D12_PARALLEL_RECORD";
    internal const string EnvGpuUpload = "ASSETSTUDIO_D3D12_GPU_UPLOAD";
    internal const string EnvTightAlignment = "ASSETSTUDIO_D3D12_TIGHT_ALIGNMENT";

    internal readonly record struct HardwareProfile(
        string AdapterName,
        string DriverVersion,
        bool IsSoftware,
        D3D12PreviewDevice.HardwareInfo Hardware,
        bool TightAlignmentSupported,
        int TightAlignmentTier,
        bool SupportsPipelineLibrary,
        bool DxcAvailable);

    internal readonly record struct RawOverrides(
        string? StateCache,
        string? PersistentSrvTables,
        string? PoolDynamic,
        string? TrimUploads,
        string? GpuClear,
        string? BarrierBatch,
        string? EnhancedBarriers,
        string? RootCbv,
        string? Bindless,
        string? Mdi,
        string? GpuDriven,
        string? HeapBytes,
        string? Aliasing,
        string? PipelineLibrary,
        string? Present,
        string? CopyQueue,
        string? AsyncCompute,
        string? AsyncComputeCull,
        string? ParallelRecord,
        string? GpuUpload,
        string? TightAlignment);

    internal bool StateCache { get; }
    internal bool PersistentSrvTables { get; }
    internal bool DynamicBufferPooling { get; }
    internal bool TrimUploadPages { get; }
    internal bool GpuUavClear { get; }
    internal bool BarrierBatching { get; }
    internal bool EnhancedBarriers { get; }
    internal bool RootConstantBufferViews { get; }
    internal bool ShaderModel66Bindless { get; }
    internal bool MultiDrawIndirect { get; }
    internal bool GpuDrivenCulling { get; }
    internal bool DynamicPlacedHeaps { get; }
    internal long PlacedHeapPageSizeBytes { get; }
    internal bool RenderGraphAliasing { get; }
    internal bool PipelineLibrary { get; }
    internal string? PipelineLibraryDirectory { get; }
    internal bool PipelineLibraryExplicitlyDisabled { get; }
    internal bool PipelineLibraryIsDefault { get; }
    internal bool AcceleratedPresentation { get; }
    internal D3D12PreviewDevice.PresentTransportMode PresentMode { get; }
    internal string? PresentFallbackReason { get; }
    internal bool DedicatedCopyQueue { get; }
    internal bool AsyncComputeQueue { get; }
    internal bool AsyncComputeCulling { get; }
    internal bool ParallelCommandRecording { get; }
    internal bool GpuUploadHeaps { get; }
    internal bool GpuUploadHeapsPreference { get; }
    internal bool TightAlignment { get; }
    internal bool TightAlignmentPreference { get; }
    internal D3D12OptimizationPolicyReport Report { get; }

    private D3D12OptimizationPolicy(
        bool stateCache,
        bool persistentSrvTables,
        bool dynamicBufferPooling,
        bool trimUploadPages,
        bool gpuUavClear,
        bool barrierBatching,
        bool enhancedBarriers,
        bool rootConstantBufferViews,
        bool shaderModel66Bindless,
        bool multiDrawIndirect,
        bool gpuDrivenCulling,
        bool dynamicPlacedHeaps,
        long placedHeapPageSizeBytes,
        bool renderGraphAliasing,
        bool pipelineLibrary,
        string? pipelineLibraryDirectory,
        bool pipelineLibraryExplicitlyDisabled,
        bool pipelineLibraryIsDefault,
        bool acceleratedPresentation,
        D3D12PreviewDevice.PresentTransportMode presentMode,
        string? presentFallbackReason,
        bool dedicatedCopyQueue,
        bool asyncComputeQueue,
        bool asyncComputeCulling,
        bool parallelCommandRecording,
        bool gpuUploadHeaps,
        bool gpuUploadHeapsPreference,
        bool tightAlignment,
        bool tightAlignmentPreference,
        D3D12OptimizationPolicyReport report)
    {
        StateCache = stateCache;
        PersistentSrvTables = persistentSrvTables;
        DynamicBufferPooling = dynamicBufferPooling;
        TrimUploadPages = trimUploadPages;
        GpuUavClear = gpuUavClear;
        BarrierBatching = barrierBatching;
        EnhancedBarriers = enhancedBarriers;
        RootConstantBufferViews = rootConstantBufferViews;
        ShaderModel66Bindless = shaderModel66Bindless;
        MultiDrawIndirect = multiDrawIndirect;
        GpuDrivenCulling = gpuDrivenCulling;
        DynamicPlacedHeaps = dynamicPlacedHeaps;
        PlacedHeapPageSizeBytes = placedHeapPageSizeBytes;
        RenderGraphAliasing = renderGraphAliasing;
        PipelineLibrary = pipelineLibrary;
        PipelineLibraryDirectory = pipelineLibraryDirectory;
        PipelineLibraryExplicitlyDisabled = pipelineLibraryExplicitlyDisabled;
        PipelineLibraryIsDefault = pipelineLibraryIsDefault;
        AcceleratedPresentation = acceleratedPresentation;
        PresentMode = presentMode;
        PresentFallbackReason = presentFallbackReason;
        DedicatedCopyQueue = dedicatedCopyQueue;
        AsyncComputeQueue = asyncComputeQueue;
        AsyncComputeCulling = asyncComputeCulling;
        ParallelCommandRecording = parallelCommandRecording;
        GpuUploadHeaps = gpuUploadHeaps;
        GpuUploadHeapsPreference = gpuUploadHeapsPreference;
        TightAlignment = tightAlignment;
        TightAlignmentPreference = tightAlignmentPreference;
        Report = report;
    }

    internal static RawOverrides ReadRawOverrides(Func<string, string?>? getEnv = null)
    {
        var reader = getEnv ?? Environment.GetEnvironmentVariable;
        var raw = new RawOverrides(
            StateCache: reader(EnvStateCache),
            PersistentSrvTables: reader(EnvPersistentSrvTables),
            PoolDynamic: reader(EnvPoolDynamic),
            TrimUploads: reader(EnvTrimUploads),
            GpuClear: reader(EnvGpuClear),
            BarrierBatch: reader(EnvBarrierBatch),
            EnhancedBarriers: reader(EnvEnhancedBarriers),
            RootCbv: reader(EnvRootCbv),
            Bindless: reader(EnvBindless),
            Mdi: reader(EnvMdi),
            GpuDriven: reader(EnvGpuDriven),
            HeapBytes: reader(EnvHeapBytes),
            Aliasing: reader(EnvAliasing),
            PipelineLibrary: reader(EnvPipelineLibrary),
            Present: reader(EnvPresent),
            CopyQueue: reader(EnvCopyQueue),
            AsyncCompute: reader(EnvAsyncCompute),
            AsyncComputeCull: reader(EnvAsyncComputeCull),
            ParallelRecord: reader(EnvParallelRecord),
            GpuUpload: reader(EnvGpuUpload),
            TightAlignment: reader(EnvTightAlignment));
        ValidateRawOverrides(in raw);
        return raw;
    }

    internal static void ValidateRawOverrides(in RawOverrides raw)
    {
        _ = ParseOptionalBinarySwitch(EnvStateCache, raw.StateCache);
        _ = ParseOptionalBinarySwitch(EnvPersistentSrvTables, raw.PersistentSrvTables);
        _ = ParseOptionalBinarySwitch(EnvPoolDynamic, raw.PoolDynamic);
        _ = ParseOptionalBinarySwitch(EnvTrimUploads, raw.TrimUploads);
        _ = ParseOptionalBinarySwitch(EnvGpuClear, raw.GpuClear);
        _ = ParseOptionalBinarySwitch(EnvBarrierBatch, raw.BarrierBatch);
        _ = ParseOptionalBinarySwitch(EnvEnhancedBarriers, raw.EnhancedBarriers);
        _ = ParseOptionalBinarySwitch(EnvRootCbv, raw.RootCbv);
        _ = ParseOptionalBinarySwitch(EnvBindless, raw.Bindless);
        _ = ParseOptionalBinarySwitch(EnvMdi, raw.Mdi);
        _ = ParseOptionalBinarySwitch(EnvGpuDriven, raw.GpuDriven);
        _ = ParsePlacedHeapBytes(raw.HeapBytes);
        _ = ParseOptionalBinarySwitch(EnvAliasing, raw.Aliasing);
        _ = ParsePresentMode(raw.Present);
        _ = ParseOptionalBinarySwitch(EnvCopyQueue, raw.CopyQueue);
        _ = ParseOptionalBinarySwitch(EnvAsyncCompute, raw.AsyncCompute);
        _ = ParseOptionalBinarySwitch(EnvAsyncComputeCull, raw.AsyncComputeCull);
        _ = ParseOptionalBinarySwitch(EnvParallelRecord, raw.ParallelRecord);
        _ = ParseOptionalBinarySwitch(EnvGpuUpload, raw.GpuUpload);
        _ = ParseOptionalBinarySwitch(EnvTightAlignment, raw.TightAlignment);
    }

    internal static bool? ParseOptionalBinarySwitch(string envVar, string? raw) => raw switch
    {
        null => null,
        "0" => false,
        "1" => true,
        _ => throw new ArgumentException($"{envVar} must be 0 or 1.")
    };

    internal static long ParsePlacedHeapBytes(string? requested)
    {
        if (string.IsNullOrWhiteSpace(requested)) return -1;
        if (!long.TryParse(requested, out long size) || size < 0 || size % D3D12PreviewDevice.DefaultHeapAlignmentBytes != 0)
            throw new ArgumentException($"{EnvHeapBytes} must be 0 or a positive multiple of the placement alignment.");
        return size;
    }

    internal static D3D12PreviewDevice.PresentTransportMode ParsePresentMode(string? configured) => configured switch
    {
        null or "" or "auto" => D3D12PreviewDevice.PresentTransportMode.Auto,
        "dxgi" => D3D12PreviewDevice.PresentTransportMode.Dxgi,
        "readback" => D3D12PreviewDevice.PresentTransportMode.Readback,
        _ => throw new ArgumentException($"{EnvPresent} must be auto, readback or dxgi.")
    };

    internal static bool SelectEnhancedBarriers(string? setting, bool? supported, bool isSoftware = false) => setting switch
    {
        null => supported == true && !isSoftware,
        "0" => false,
        "1" when supported == true => true,
        "1" => throw new NotSupportedException("The selected D3D12 device did not report Enhanced Barriers support."),
        _ => throw new ArgumentException($"{EnvEnhancedBarriers} must be 0 or 1.")
    };

    internal static D3D12OptimizationPolicy Resolve(in HardwareProfile profile, Func<string, string?>? getEnv = null) =>
        Resolve(in profile, ReadRawOverrides(getEnv));

    internal static D3D12OptimizationPolicy Resolve(in HardwareProfile profile, in RawOverrides raw)
    {
        ValidateRawOverrides(in raw);
        var decisions = new List<D3D12OptimizationDecision>(21);

        bool stateCache = ResolveAlwaysSupportedSwitch(
            "StateCache", EnvStateCache, raw.StateCache, defaultValue: true,
            enabledReason: "Redundant pass, pipeline, root, and descriptor state deduplication enabled automatically.",
            disabledPolicyReason: "Disabled by default policy.",
            decisions);

        bool persistentSrvTables = ResolvePersistentSrvTables(stateCache, raw.PersistentSrvTables, decisions);

        bool poolDynamic = ResolveAlwaysSupportedSwitch(
            "DynamicBufferPooling", EnvPoolDynamic, raw.PoolDynamic, defaultValue: true,
            enabledReason: "Per-frame dynamic upload buffer pooling enabled automatically.",
            disabledPolicyReason: "Disabled by default policy.",
            decisions);

        bool trimUploads = ResolveAlwaysSupportedSwitch(
            "TrimUploadPages", EnvTrimUploads, raw.TrimUploads, defaultValue: false,
            enabledReason: "Per-submit upload page trimming enabled.",
            disabledPolicyReason: "Pressure-driven upload trimming preferred over per-submit page churn.",
            decisions);

        bool gpuClear = ResolveAlwaysSupportedSwitch(
            "GpuUavClear", EnvGpuClear, raw.GpuClear, defaultValue: true,
            enabledReason: "GPU-side ClearUnorderedAccessViewUint enabled automatically.",
            disabledPolicyReason: "Disabled by default policy.",
            decisions);

        bool barrierBatch = ResolveAlwaysSupportedSwitch(
            "BarrierBatching", EnvBarrierBatch, raw.BarrierBatch, defaultValue: true,
            enabledReason: "Barrier batching and coalescing enabled automatically.",
            disabledPolicyReason: "Disabled by default policy.",
            decisions);

        bool enhancedBarriers = ResolveEnhancedBarriers(in profile, raw.EnhancedBarriers, decisions);

        bool rootCbv = ResolveAlwaysSupportedSwitch(
            "RootConstantBufferViews", EnvRootCbv, raw.RootCbv, defaultValue: true,
            enabledReason: "Inline root CBV descriptors enabled automatically.",
            disabledPolicyReason: "Disabled by default policy.",
            decisions);

        bool bindless = ResolveBindless(in profile, raw.Bindless, decisions);

        bool mdi = ResolveAlwaysSupportedSwitch(
            "MultiDrawIndirect", EnvMdi, raw.Mdi, defaultValue: true,
            enabledReason: "ExecuteIndirect multi-draw indirect enabled automatically.",
            disabledPolicyReason: "Disabled by default policy.",
            decisions);

        bool gpuDriven = ResolveGpuDriven(in profile, raw.GpuDriven, decisions);

        long heapPageBytes = ParsePlacedHeapBytes(raw.HeapBytes);
        bool dynamicPlacedHeaps = heapPageBytes != 0;
        if (heapPageBytes == 0)
        {
            decisions.Add(new("DynamicPlacedHeaps", EnvHeapBytes, D3D12OptimizationStatus.ForcedOff, false,
                $"Disabled via {EnvHeapBytes}=0 (committed allocations)."));
        }
        else if (heapPageBytes > 0)
        {
            decisions.Add(new("DynamicPlacedHeaps", EnvHeapBytes, D3D12OptimizationStatus.ForcedOn, true,
                $"Explicit fixed placed-heap slab size {heapPageBytes} bytes via {EnvHeapBytes}."));
        }
        else
        {
            decisions.Add(new("DynamicPlacedHeaps", EnvHeapBytes, D3D12OptimizationStatus.Enabled, true,
                $"Dynamic placed heaps enabled (4 MiB initial slab, geometric growth bounded by DXGI budget)."));
        }

        bool aliasing = ResolveAlwaysSupportedSwitch(
            "RenderGraphAliasing", EnvAliasing, raw.Aliasing, defaultValue: true,
            enabledReason: "Render graph transient resource heap aliasing enabled automatically.",
            disabledPolicyReason: "Disabled by default policy.",
            decisions);

        string? libraryDir = D3D12PreviewDevice.ResolvePipelineLibraryDirectory(
            raw.PipelineLibrary, out bool libraryDisabled, out bool libraryIsDefault);
        bool pipelineLibraryActive = ResolvePipelineLibrary(in profile, libraryDir, libraryDisabled, libraryIsDefault, decisions);

        var presentMode = ParsePresentMode(raw.Present);
        bool acceleratedPresent = ResolvePresentation(in profile, presentMode, out string? presentFallbackReason, decisions);

        bool copyQueue = ResolveHardwarePreferredSwitch(
            "DedicatedCopyQueue", EnvCopyQueue, raw.CopyQueue, profile.IsSoftware,
            hardwareReason: "Dedicated COPY queue enabled automatically on hardware adapter.",
            softwareReason: "Software WARP adapter disables dedicated COPY queue by default (no hardware async DMA).",
            decisions);

        bool asyncCompute = ResolveHardwarePreferredSwitch(
            "AsyncComputeQueue", EnvAsyncCompute, raw.AsyncCompute, profile.IsSoftware,
            hardwareReason: "Dedicated ASYNC COMPUTE queue enabled automatically on hardware adapter.",
            softwareReason: "Software WARP adapter disables dedicated ASYNC COMPUTE queue by default.",
            decisions);

        bool asyncComputeCull = ResolveAsyncComputeCulling(in profile, asyncCompute, raw.AsyncComputeCull, decisions);

        bool parallelRecord = ResolveAlwaysSupportedSwitch(
            "ParallelCommandRecording", EnvParallelRecord, raw.ParallelRecord, defaultValue: true,
            enabledReason: $"Adaptive deferred multi-list parallel command recording enabled automatically (activates on compatible heterogeneous opaque runs >= {D3D12PreviewDevice.ParallelRecordingMinDraws} draws; bypasses small/MDI/stencil/transparent passes).",
            disabledPolicyReason: "Disabled by default policy.",
            decisions);

        bool gpuUploadActive = ResolveGpuUploadHeaps(in profile, raw.GpuUpload, out bool gpuUploadPref, decisions);
        bool tightAlignmentActive = ResolveTightAlignment(in profile, raw.TightAlignment, out bool tightAlignmentPref, decisions);

        var report = new D3D12OptimizationPolicyReport(
            AdapterName: profile.AdapterName,
            IsSoftware: profile.IsSoftware,
            ShaderModel: profile.Hardware.ShaderModel,
            BindingTier: profile.Hardware.BindingTier,
            HeapTier: profile.Hardware.HeapTier,
            DxcAvailable: profile.DxcAvailable,
            Decisions: decisions);

        return new D3D12OptimizationPolicy(
            stateCache: stateCache,
            persistentSrvTables: persistentSrvTables,
            dynamicBufferPooling: poolDynamic,
            trimUploadPages: trimUploads,
            gpuUavClear: gpuClear,
            barrierBatching: barrierBatch,
            enhancedBarriers: enhancedBarriers,
            rootConstantBufferViews: rootCbv,
            shaderModel66Bindless: bindless,
            multiDrawIndirect: mdi,
            gpuDrivenCulling: gpuDriven,
            dynamicPlacedHeaps: dynamicPlacedHeaps,
            placedHeapPageSizeBytes: heapPageBytes,
            renderGraphAliasing: aliasing,
            pipelineLibrary: pipelineLibraryActive,
            pipelineLibraryDirectory: libraryDir,
            pipelineLibraryExplicitlyDisabled: libraryDisabled,
            pipelineLibraryIsDefault: libraryIsDefault,
            acceleratedPresentation: acceleratedPresent,
            presentMode: presentMode,
            presentFallbackReason: presentFallbackReason,
            dedicatedCopyQueue: copyQueue,
            asyncComputeQueue: asyncCompute,
            asyncComputeCulling: asyncComputeCull,
            parallelCommandRecording: parallelRecord,
            gpuUploadHeaps: gpuUploadActive,
            gpuUploadHeapsPreference: gpuUploadPref,
            tightAlignment: tightAlignmentActive,
            tightAlignmentPreference: tightAlignmentPref,
            report: report);
    }

    internal static D3D12OptimizationPolicyReport WithUpdatedDecision(
        D3D12OptimizationPolicyReport current,
        D3D12OptimizationDecision updated)
    {
        var copy = new D3D12OptimizationDecision[current.Decisions.Count];
        bool replaced = false;
        for (int i = 0; i < current.Decisions.Count; i++)
        {
            if (string.Equals(current.Decisions[i].Name, updated.Name, StringComparison.Ordinal))
            {
                copy[i] = updated;
                replaced = true;
            }
            else
            {
                copy[i] = current.Decisions[i];
            }
        }
        if (!replaced) throw new KeyNotFoundException($"Unknown D3D12 optimization decision '{updated.Name}'.");
        return current with { Decisions = copy };
    }

    private static bool ResolvePersistentSrvTables(
        bool stateCacheEnabled,
        string? raw,
        List<D3D12OptimizationDecision> decisions)
    {
        bool? parsed = ParseOptionalBinarySwitch(EnvPersistentSrvTables, raw);
        if (parsed == false)
        {
            decisions.Add(new("PersistentSrvTables", EnvPersistentSrvTables, D3D12OptimizationStatus.ForcedOff, false,
                $"Disabled via {EnvPersistentSrvTables}=0 (per-frame transient SRV tables)."));
            return false;
        }
        if (!stateCacheEnabled)
        {
            decisions.Add(new("PersistentSrvTables", EnvPersistentSrvTables, D3D12OptimizationStatus.DisabledByPolicy, false,
                $"Requires StateCache enabled ({EnvStateCache}=0 disables descriptor table caching)."));
            return false;
        }
        if (parsed == true)
        {
            decisions.Add(new("PersistentSrvTables", EnvPersistentSrvTables, D3D12OptimizationStatus.ForcedOn, true,
                $"Forced on via {EnvPersistentSrvTables}=1 (persistent cross-frame material SRV tables)."));
            return true;
        }
        decisions.Add(new("PersistentSrvTables", EnvPersistentSrvTables, D3D12OptimizationStatus.Enabled, true,
            "Persistent cross-frame material SRV descriptor tables enabled automatically with fence-guarded retirement."));
        return true;
    }

    private static bool ResolveAlwaysSupportedSwitch(
        string name,
        string envVar,
        string? raw,
        bool defaultValue,
        string enabledReason,
        string disabledPolicyReason,
        List<D3D12OptimizationDecision> decisions)
    {
        bool? parsed = ParseOptionalBinarySwitch(envVar, raw);
        if (parsed.HasValue)
        {
            bool active = parsed.Value;
            decisions.Add(new(name, envVar,
                active ? D3D12OptimizationStatus.ForcedOn : D3D12OptimizationStatus.ForcedOff,
                active,
                active ? $"Forced on via {envVar}=1." : $"Disabled via {envVar}=0."));
            return active;
        }
        decisions.Add(new(name, envVar,
            defaultValue ? D3D12OptimizationStatus.Enabled : D3D12OptimizationStatus.DisabledByPolicy,
            defaultValue,
            defaultValue ? enabledReason : disabledPolicyReason));
        return defaultValue;
    }

    private static bool ResolveHardwarePreferredSwitch(
        string name,
        string envVar,
        string? raw,
        bool isSoftware,
        string hardwareReason,
        string softwareReason,
        List<D3D12OptimizationDecision> decisions)
    {
        bool? parsed = ParseOptionalBinarySwitch(envVar, raw);
        if (parsed.HasValue)
        {
            bool active = parsed.Value;
            decisions.Add(new(name, envVar,
                active ? D3D12OptimizationStatus.ForcedOn : D3D12OptimizationStatus.ForcedOff,
                active,
                active ? $"Forced on via {envVar}=1." : $"Disabled via {envVar}=0."));
            return active;
        }
        bool activeDefault = !isSoftware;
        decisions.Add(new(name, envVar,
            activeDefault ? D3D12OptimizationStatus.Enabled : D3D12OptimizationStatus.DisabledByPolicy,
            activeDefault,
            activeDefault ? hardwareReason : softwareReason));
        return activeDefault;
    }

    private static bool ResolveEnhancedBarriers(
        in HardwareProfile profile,
        string? raw,
        List<D3D12OptimizationDecision> decisions)
    {
        bool active = SelectEnhancedBarriers(raw, profile.Hardware.EnhancedBarriers, profile.IsSoftware);
        if (raw == "1")
        {
            decisions.Add(new("EnhancedBarriers", EnvEnhancedBarriers, D3D12OptimizationStatus.ForcedOn, true,
                $"Forced on via {EnvEnhancedBarriers}=1."));
            return true;
        }
        if (raw == "0")
        {
            decisions.Add(new("EnhancedBarriers", EnvEnhancedBarriers, D3D12OptimizationStatus.ForcedOff, false,
                $"Disabled via {EnvEnhancedBarriers}=0 (legacy resource barriers)."));
            return false;
        }
        if (active)
        {
            decisions.Add(new("EnhancedBarriers", EnvEnhancedBarriers, D3D12OptimizationStatus.Enabled, true,
                "Hardware adapter supports D3D12 Enhanced Barriers."));
            return true;
        }
        if (profile.Hardware.EnhancedBarriers != true)
        {
            decisions.Add(new("EnhancedBarriers", EnvEnhancedBarriers, D3D12OptimizationStatus.Unavailable, false,
                "Adapter or D3D12 runtime did not report Enhanced Barriers support."));
            return false;
        }
        decisions.Add(new("EnhancedBarriers", EnvEnhancedBarriers, D3D12OptimizationStatus.DisabledByPolicy, false,
            "Software WARP adapter defaults to legacy resource barriers."));
        return false;
    }

    private static bool ResolveBindless(
        in HardwareProfile profile,
        string? raw,
        List<D3D12OptimizationDecision> decisions)
    {
        bool hardwareSupported = profile.Hardware.ShaderModel >= 0x66 && profile.Hardware.BindingTier >= 3;
        bool? parsed = ParseOptionalBinarySwitch(EnvBindless, raw);
        if (parsed == false)
        {
            decisions.Add(new("ShaderModel66Bindless", EnvBindless, D3D12OptimizationStatus.ForcedOff, false,
                $"Disabled via {EnvBindless}=0."));
            return false;
        }
        if (parsed == true)
        {
            _ = D3D12PreviewDevice.SelectBindless("1", hardwareSupported);
            decisions.Add(new("ShaderModel66Bindless", EnvBindless, D3D12OptimizationStatus.ForcedOn, true,
                $"Forced on via {EnvBindless}=1."));
            return true;
        }
        if (!hardwareSupported)
        {
            decisions.Add(new("ShaderModel66Bindless", EnvBindless, D3D12OptimizationStatus.Unavailable, false,
                "Requires Shader Model 6.6+ and Resource Binding Tier 3."));
            return false;
        }
        if (!profile.DxcAvailable)
        {
            decisions.Add(new("ShaderModel66Bindless", EnvBindless, D3D12OptimizationStatus.Unavailable, false,
                "DXC shader compiler is unavailable for Shader Model 6.6 bindless shaders."));
            return false;
        }
        decisions.Add(new("ShaderModel66Bindless", EnvBindless, D3D12OptimizationStatus.Enabled, true,
            "Adapter supports Shader Model 6.6+, Resource Binding Tier 3, and DXC compilation."));
        return true;
    }

    private static bool ResolveGpuDriven(
        in HardwareProfile profile,
        string? raw,
        List<D3D12OptimizationDecision> decisions)
    {
        bool canCompile = profile.Hardware.ShaderModel >= 0x60 && profile.DxcAvailable;
        bool? parsed = ParseOptionalBinarySwitch(EnvGpuDriven, raw);
        if (parsed == false)
        {
            decisions.Add(new("GpuDrivenCulling", EnvGpuDriven, D3D12OptimizationStatus.ForcedOff, false,
                $"Disabled via {EnvGpuDriven}=0."));
            return false;
        }
        if (!canCompile)
        {
            string reason = profile.Hardware.ShaderModel < 0x60
                ? "Requires Shader Model 6.0 or higher."
                : "DXC shader compiler is unavailable for GPU-driven culling shaders.";
            decisions.Add(new("GpuDrivenCulling", EnvGpuDriven, D3D12OptimizationStatus.Unavailable, false, reason));
            return false;
        }
        if (parsed == true)
        {
            decisions.Add(new("GpuDrivenCulling", EnvGpuDriven, D3D12OptimizationStatus.ForcedOn, true,
                $"Forced on via {EnvGpuDriven}=1."));
            return true;
        }
        decisions.Add(new("GpuDrivenCulling", EnvGpuDriven, D3D12OptimizationStatus.Enabled, true,
            "Adapter supports Shader Model 6.0+ and DXC compilation for GPU-driven culling."));
        return true;
    }

    private static bool ResolvePipelineLibrary(
        in HardwareProfile profile,
        string? directory,
        bool explicitlyDisabled,
        bool isDefault,
        List<D3D12OptimizationDecision> decisions)
    {
        if (explicitlyDisabled || directory == null)
        {
            decisions.Add(new("PipelineLibrary", EnvPipelineLibrary, D3D12OptimizationStatus.ForcedOff, false,
                $"Disabled via {EnvPipelineLibrary}=0/off/none."));
            return false;
        }
        bool driverValid = Version.TryParse(profile.DriverVersion, out _);
        if (!isDefault)
        {
            if (!profile.SupportsPipelineLibrary)
            {
                decisions.Add(new("PipelineLibrary", EnvPipelineLibrary, D3D12OptimizationStatus.Unavailable, false,
                    "D3D12_SHADER_CACHE_SUPPORT_LIBRARY is unavailable on this adapter."));
                return false;
            }
            if (!driverValid)
            {
                decisions.Add(new("PipelineLibrary", EnvPipelineLibrary, D3D12OptimizationStatus.Unavailable, false,
                    "Persistent pipeline library requires a verified driver version."));
                return false;
            }
            decisions.Add(new("PipelineLibrary", EnvPipelineLibrary, D3D12OptimizationStatus.ForcedOn, true,
                $"Using explicit pipeline library cache directory via {EnvPipelineLibrary}."));
            return true;
        }
        if (!profile.SupportsPipelineLibrary)
        {
            decisions.Add(new("PipelineLibrary", EnvPipelineLibrary, D3D12OptimizationStatus.Unavailable, false,
                "D3D12_SHADER_CACHE_SUPPORT_LIBRARY is unavailable on this adapter."));
            return false;
        }
        if (!driverValid)
        {
            decisions.Add(new("PipelineLibrary", EnvPipelineLibrary, D3D12OptimizationStatus.Unavailable, false,
                "Persistent pipeline library requires a verified driver version."));
            return false;
        }
        decisions.Add(new("PipelineLibrary", EnvPipelineLibrary, D3D12OptimizationStatus.Enabled, true,
            "Persistent disk ID3D12PipelineLibrary enabled automatically in local application cache."));
        return true;
    }

    private static bool ResolvePresentation(
        in HardwareProfile profile,
        D3D12PreviewDevice.PresentTransportMode mode,
        out string? fallbackReason,
        List<D3D12OptimizationDecision> decisions)
    {
        fallbackReason = null;
        if (mode == D3D12PreviewDevice.PresentTransportMode.Readback)
        {
            fallbackReason = $"Explicitly configured for CPU readback via {EnvPresent}=readback.";
            decisions.Add(new("AcceleratedPresentation", EnvPresent, D3D12OptimizationStatus.ForcedOff, false, fallbackReason));
            return false;
        }
        if (mode == D3D12PreviewDevice.PresentTransportMode.Dxgi)
        {
            if (profile.IsSoftware)
            {
                fallbackReason = "Software WARP adapter does not support accelerated DXGI composition.";
                decisions.Add(new("AcceleratedPresentation", EnvPresent, D3D12OptimizationStatus.Unavailable, false, fallbackReason));
                return false;
            }
            decisions.Add(new("AcceleratedPresentation", EnvPresent, D3D12OptimizationStatus.ForcedOn, true,
                $"Forced DXGI composition via {EnvPresent}=dxgi."));
            return true;
        }
        if (profile.IsSoftware)
        {
            fallbackReason = "Software WARP adapter uses CPU readback transport.";
            decisions.Add(new("AcceleratedPresentation", EnvPresent, D3D12OptimizationStatus.DisabledByPolicy, false, fallbackReason));
            return false;
        }
        decisions.Add(new("AcceleratedPresentation", EnvPresent, D3D12OptimizationStatus.Enabled, true,
            "Accelerated DXGI composition enabled automatically on hardware with safe readback fallback."));
        return true;
    }

    private static bool ResolveAsyncComputeCulling(
        in HardwareProfile profile,
        bool asyncComputeQueueEnabled,
        string? raw,
        List<D3D12OptimizationDecision> decisions)
    {
        bool? parsed = ParseOptionalBinarySwitch(EnvAsyncComputeCull, raw);
        if (parsed == false)
        {
            decisions.Add(new("AsyncComputeCulling", EnvAsyncComputeCull, D3D12OptimizationStatus.ForcedOff, false,
                $"Disabled via {EnvAsyncComputeCull}=0."));
            return false;
        }
        if (parsed == true)
        {
            if (asyncComputeQueueEnabled && !profile.IsSoftware)
            {
                decisions.Add(new("AsyncComputeCulling", EnvAsyncComputeCull, D3D12OptimizationStatus.ForcedOn, true,
                    $"Opted into async compute culling via {EnvAsyncComputeCull}=1."));
                return true;
            }
            decisions.Add(new("AsyncComputeCulling", EnvAsyncComputeCull, D3D12OptimizationStatus.Unavailable, false,
                "Async compute culling requires hardware AsyncComputeQueue enabled."));
            return false;
        }
        if (!asyncComputeQueueEnabled || profile.IsSoftware)
        {
            decisions.Add(new("AsyncComputeCulling", EnvAsyncComputeCull, D3D12OptimizationStatus.DisabledByPolicy, false,
                "Requires hardware dedicated ASYNC COMPUTE queue; serial DIRECT culling used."));
            return false;
        }
        decisions.Add(new("AsyncComputeCulling", EnvAsyncComputeCull, D3D12OptimizationStatus.DisabledByPolicy, false,
            "Serial DIRECT culling preferred by default to avoid cross-queue fence latency on tightly coupled frames."));
        return false;
    }

    private static bool ResolveGpuUploadHeaps(
        in HardwareProfile profile,
        string? raw,
        out bool preferenceEnabled,
        List<D3D12OptimizationDecision> decisions)
    {
        bool? parsed = ParseOptionalBinarySwitch(EnvGpuUpload, raw);
        bool hardwareSupported = profile.Hardware.GpuUpload == true && !profile.IsSoftware;
        if (parsed == false)
        {
            preferenceEnabled = false;
            decisions.Add(new("GpuUploadHeaps", EnvGpuUpload, D3D12OptimizationStatus.ForcedOff, false,
                $"Disabled via {EnvGpuUpload}=0."));
            return false;
        }
        preferenceEnabled = true;
        if (profile.IsSoftware)
        {
            decisions.Add(new("GpuUploadHeaps", EnvGpuUpload, D3D12OptimizationStatus.Unavailable, false,
                "Software WARP adapter does not support GPU Upload Heaps (ReBAR)."));
            return false;
        }
        if (!hardwareSupported)
        {
            decisions.Add(new("GpuUploadHeaps", EnvGpuUpload, D3D12OptimizationStatus.Unavailable, false,
                "D3D12 runtime or adapter reported GPUUploadHeapSupported=false (requires ReBAR and supporting D3D12 runtime)."));
            return false;
        }
        if (profile.Hardware.Uma)
        {
            decisions.Add(new("GpuUploadHeaps", EnvGpuUpload, D3D12OptimizationStatus.DisabledByPolicy, false,
                "Unified memory adapter uses standard UPLOAD heaps directly."));
            return false;
        }
        decisions.Add(new("GpuUploadHeaps", EnvGpuUpload,
            parsed == true ? D3D12OptimizationStatus.ForcedOn : D3D12OptimizationStatus.Enabled,
            true,
            parsed == true
                ? $"Forced on via {EnvGpuUpload}=1 on supported ReBAR hardware."
                : "Discrete adapter and D3D12 runtime support GPU Upload Heaps (ReBAR)."));
        return true;
    }

    private static bool ResolveTightAlignment(
        in HardwareProfile profile,
        string? raw,
        out bool preferenceEnabled,
        List<D3D12OptimizationDecision> decisions)
    {
        bool? parsed = ParseOptionalBinarySwitch(EnvTightAlignment, raw);
        if (parsed == false)
        {
            preferenceEnabled = false;
            decisions.Add(new("TightAlignment", EnvTightAlignment, D3D12OptimizationStatus.ForcedOff, false,
                $"Disabled via {EnvTightAlignment}=0."));
            return false;
        }
        preferenceEnabled = true;
        if (!profile.TightAlignmentSupported)
        {
            decisions.Add(new("TightAlignment", EnvTightAlignment, D3D12OptimizationStatus.Unavailable, false,
                "D3D12 runtime or adapter reported TightAlignmentSupported=false (unavailable on current inbox D3D12 runtime)."));
            return false;
        }
        decisions.Add(new("TightAlignment", EnvTightAlignment,
            parsed == true ? D3D12OptimizationStatus.ForcedOn : D3D12OptimizationStatus.Enabled,
            true,
            parsed == true
                ? $"Forced on via {EnvTightAlignment}=1 (Tier {profile.TightAlignmentTier})."
                : $"Adapter and runtime support Tight Alignment Tier {profile.TightAlignmentTier}."));
        return true;
    }
}
