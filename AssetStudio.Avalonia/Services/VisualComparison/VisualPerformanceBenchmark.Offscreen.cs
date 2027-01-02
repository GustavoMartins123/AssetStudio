using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services.Scene3D;
using NumericsMatrix = System.Numerics.Matrix4x4;
using NumericsVector = System.Numerics.Vector3;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Avalonia.Services.OpenGl;

namespace AssetStudio.Avalonia.Services.VisualComparison;

public enum OffscreenInstrumentationMode
{
    Full = 0,
    Reduced = 1,
    Minimal = 2
}

public enum OffscreenCameraPattern
{
    Static = 0,
    Orbit = 1,
    WalkMode = 2,
    AnimatedInstances = 3,
    StreamingUpdates = 4
}

public enum OffscreenWorkloadPreset
{
    Balanced = 0,
    CpuDrawBound = 1,
    GpuFillBound = 2,
    BandwidthBound = 3,
    SubmitBound = 4,
    MaterialHeavy = 5,
    SyncBound = 6
}

internal sealed record OffscreenScenario(
    string Revision, string OutputDirectory, ShaderPreviewBackendKind Backend,
    int Width, int Height, int Warmup, int Frames, long? AdapterLuid = null,
    string? SourcePath = null, string? SceneFile = null, string? MetadataPath = null, string? CameraPath = null,
    int DrawCount = 2000, int MaterialVariants = 64, bool Capture = false, bool? GpuTiming = null,
    bool ForceSoftware = false, int HistoryCapacity = 0, float TimeStepSeconds = 0.016f,
    bool EnableShadows = true, bool EnableSkybox = true, bool? EnableFog = null,
    bool EnableGpuOcclusionCulling = false, ShaderTranslationPolicy Policy = ShaderTranslationPolicy.Compatibility,
    int? Direct3D12FrameContexts = null,
    OffscreenInstrumentationMode InstrumentationMode = OffscreenInstrumentationMode.Full,
    OffscreenWorkloadPreset? WorkloadPreset = null,
    int? GeometryVariants = null,
    float TransparentFraction = 0f,
    float OcclusionFraction = 0f,
    OffscreenCameraPattern CameraPattern = OffscreenCameraPattern.Static,
    bool DynamicUpdates = false,
    bool PerFrameClockCalibration = false)
{
    public int? VulkanFrameContexts { get; init; }
    public bool VulkanAsyncCulling { get; init; }
    public int VulkanSurfaceWorkers { get; init; }
    public bool VulkanRetainInlineState { get; init; }
    public bool VulkanClassicRenderPasses { get; init; }
    public bool VulkanSingleVertexBinding { get; init; }
    public bool RebuildVulkanMdiMaterialsOnTransform { get; init; }
    internal bool EffectiveCapture => Capture || WorkloadPreset == OffscreenWorkloadPreset.SyncBound;

    internal static OffscreenScenario Read(string path)
    {
        using var file = File.OpenRead(path);
        var options = new JsonSerializerOptions(VisualComparisonReport.JsonOptions)
        {
            UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
            RespectRequiredConstructorParameters = true
        };
        var request = JsonSerializer.Deserialize<OffscreenScenario>(file, options)
            ?? throw new InvalidDataException("Empty offscreen scenario.");
        var root = Path.GetDirectoryName(Path.GetFullPath(path))!;
        return request with
        {
            SourcePath = request.SourcePath == null ? null : Path.GetFullPath(request.SourcePath, root),
            CameraPath = request.CameraPath == null ? null : Path.GetFullPath(request.CameraPath, root),
            MetadataPath = request.MetadataPath == null ? null : Path.GetFullPath(request.MetadataPath, root),
            OutputDirectory = Path.GetFullPath(request.OutputDirectory, root)
        };
    }

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Revision);
        ArgumentException.ThrowIfNullOrWhiteSpace(OutputDirectory);
        if (Width <= 0 || Height <= 0 || Frames <= 0 || Warmup < 0 || HistoryCapacity < 0 ||
            !float.IsFinite(TimeStepSeconds) || TimeStepSeconds < 0 || !float.IsFinite(TimeStepSeconds * Frames))
            throw new InvalidDataException("Invalid offscreen resolution, sample count, warmup, history or simulation step.");
        if (SourcePath == null && (SceneFile != null || MetadataPath != null || DrawCount <= 0 || MaterialVariants <= 0))
            throw new InvalidDataException("A serialized scene or reference metadata requires a Unity source.");
        if (GeometryVariants is int geom && geom <= 0)
            throw new InvalidDataException("Geometry variant count must be positive.");
        if (!float.IsFinite(TransparentFraction) || TransparentFraction < 0f || TransparentFraction > 1f)
            throw new InvalidDataException("Transparent fraction must be between 0 and 1.");
        if (!float.IsFinite(OcclusionFraction) || OcclusionFraction < 0f || OcclusionFraction > 1f)
            throw new InvalidDataException("Occlusion fraction must be between 0 and 1.");
        if (!Enum.IsDefined(InstrumentationMode) || !Enum.IsDefined(CameraPattern) ||
            (WorkloadPreset.HasValue && !Enum.IsDefined(WorkloadPreset.Value)))
            throw new InvalidDataException("Invalid instrumentation mode, camera pattern or workload preset.");
        if (VulkanFrameContexts is int slots && (slots <= 0 || Backend != ShaderPreviewBackendKind.Vulkan))
            throw new InvalidDataException("A positive Vulkan frame context count requires the Vulkan backend.");
        if ((VulkanRetainInlineState || VulkanSingleVertexBinding || VulkanClassicRenderPasses) && Backend != ShaderPreviewBackendKind.Vulkan)
            throw new InvalidDataException("Vulkan graphics recording options require the Vulkan backend.");
        if (VulkanSurfaceWorkers != 0 && (VulkanSurfaceWorkers < 2 || Backend != ShaderPreviewBackendKind.Vulkan))
            throw new InvalidDataException("Parallel surface recording requires Vulkan and at least two workers.");
        if (VulkanAsyncCulling && (Backend != ShaderPreviewBackendKind.Vulkan || ForceSoftware))
            throw new InvalidDataException("Asynchronous Vulkan culling requires the hardware Vulkan backend.");
        if (RebuildVulkanMdiMaterialsOnTransform && Backend != ShaderPreviewBackendKind.Vulkan)
            throw new InvalidDataException("Rebuilding Vulkan MDI materials requires the Vulkan backend.");
        if (Direct3D12FrameContexts is int count && (count <= 0 || Backend != ShaderPreviewBackendKind.Direct3D12))
            throw new InvalidDataException("A positive D3D12 frame context count requires the Direct3D 12 backend.");
        if (AdapterLuid == 0 || !Enum.IsDefined(Policy))
            throw new InvalidDataException("Invalid graphics policy or adapter LUID.");
        if (Backend is not (ShaderPreviewBackendKind.Direct3D11 or ShaderPreviewBackendKind.Direct3D12 or ShaderPreviewBackendKind.OpenGL or ShaderPreviewBackendKind.Vulkan))
            throw new NotSupportedException($"No offscreen device is registered for {Backend}.");
    }

    internal void VerifyDevice(ShaderPreviewBackendKind actual, long actualLuid, bool software)
    {
        if (actual != Backend || ForceSoftware != software || AdapterLuid.HasValue && actualLuid != AdapterLuid)
            throw new InvalidOperationException(
                $"Requested {Backend} (adapter {AdapterLuid}, software={ForceSoftware}), received {actual} (adapter {actualLuid}, software={software}).");
    }
}

public static partial class VisualPerformanceBenchmark
{
    internal static void RunOffscreen(OffscreenScenario request, CancellationToken cancellationToken = default)
    {
        request.Validate();
        using var run = new OffscreenRun(request);
        using var scope = GraphicsRouting.Push(new GraphicsRoute(request.Backend, request.Policy, RequestedBackend: request.Backend));
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            run.ReadInputs();
            bool capture = request.EffectiveCapture;
            VisualImageBuffer? image;
            ExtendedVisualPerformanceMeasurement measurement;
            if (request.SourcePath != null)
            {
                var metadata = run.Metadata;
                var options = new UnitySceneBenchmarkOptions(request.Width, request.Height,
                    Camera: run.CameraPath.FirstOrDefault() ?? metadata?.CameraSettings,
                    EnableShadows: request.EnableShadows, EnableSkybox: request.EnableSkybox,
                    EnableFog: request.EnableFog ?? metadata?.VolumeSettings.FogEnabled ?? true,
                    EnableGpuOcclusionCulling: request.EnableGpuOcclusionCulling, ForceSoftware: request.ForceSoftware,
                    SteadyStateFrames: request.Frames, AnimationTimeSeconds: metadata?.AnimationTime.AnimationTimeSeconds ?? 0,
                    ColorSpaceOverride: metadata?.ColorSpace);
                measurement = MeasureUnitySceneFromPathCore(request.SourcePath, request.Backend, options,
                    capture, out image, cancellationToken, run);
            }
            else
            {
                var options = new HighDrawSceneBenchmarkOptions(request.Width, request.Height, request.DrawCount,
                    request.MaterialVariants, EnableShadows: request.EnableShadows, ForceSoftware: request.ForceSoftware,
                    EnableGpuOcclusionCulling: request.EnableGpuOcclusionCulling, SteadyStateFrames: request.Frames,
                    GeometryVariants: request.GeometryVariants ?? 1,
                    TransparentFraction: request.TransparentFraction,
                    OcclusionFraction: request.OcclusionFraction,
                    CameraPattern: request.CameraPattern,
                    WorkloadPreset: request.WorkloadPreset,
                    DynamicUpdates: request.DynamicUpdates);
                measurement = MeasureHighDrawCountSceneCore(request.Backend, options, capture, out image, cancellationToken, run);
            }
            if (capture)
                VisualPngCodec.SaveRgba8(Path.Combine(request.OutputDirectory, "final.png"),
                    image ?? throw new InvalidDataException("No complete RGBA image was returned for the requested readback."));
            run.Finish(measurement, null);
        }
        catch (Exception error)
        {
            run.Finish(null, error);
            throw;
        }
    }

    internal static object? FrameDistribution(List<double> samples)
    {
        if (samples.Count == 0) return null;
        samples.Sort();
        double sum = 0.0;
        for (int i = 0; i < samples.Count; i++) sum += samples[i];
        double mean = sum / samples.Count;
        double sumSq = 0.0;
        for (int i = 0; i < samples.Count; i++)
        {
            double d = samples[i] - mean;
            sumSq += d * d;
        }
        double stddev = Math.Sqrt(sumSq / samples.Count);
        return new
        {
            count = samples.Count,
            min = samples[0],
            mean,
            stddev,
            p50 = ComputePercentileSorted(samples, 0.50),
            p90 = ComputePercentileSorted(samples, 0.90),
            p95 = ComputePercentileSorted(samples, 0.95),
            p99 = ComputePercentileSorted(samples, 0.99),
            p999 = ComputePercentileSorted(samples, 0.999),
            worst = samples[^1]
        };
    }

    private sealed class OffscreenRun : IDisposable
    {
        private readonly record struct D3D12FrameCounters(
            Guid Generation, ulong LastSubmission, long PipelineCreations, long PipelineHits, long PipelineLibraryHits,
            double PipelineCreationMilliseconds, double PipelineLibraryMilliseconds,
            long DynamicUploadCreations, long DynamicUploadReuses, long ReturnedUploadBytes,
            bool PoolDynamicBuffers, bool TrimUploadPages, long PressureReclaimedBytes, long GpuClearBytes,
            long PassStateCalls, long PassStateReuses, long DescriptorReuses, long EnhancedBarrierCount, long EnhancedBarrierGroups,
            long DescriptorWrites, long DescriptorHeapSwitches, long RootChanges,
            long RootCbvCalls, long RootCbvReuses, long RootConstantCalls,
            long LegacyBarrierCount, long LegacyBarrierGroups, long TableCacheHits,
            long MultiDrawIndirectCalls, long MultiDrawIndirectCountCalls, long IndirectCommandsExecuted,
            int BindlessActiveViewSlots,
            long DescriptorsCreated = 0,
            long DescriptorsCreatedDelta = 0,
            long PersistentSrvTableHits = 0,
            long PersistentSrvTableHitsDelta = 0,
            long PersistentSrvTableMisses = 0,
            long PersistentSrvTableEvictions = 0,
            int PersistentSrvActiveTables = 0,
            long ParallelRecordPasses = 0,
            long ParallelRecordPassesDelta = 0,
            long ParallelDrawPacketsRecorded = 0,
            long ParallelDrawPacketsRecordedDelta = 0,
            long ParallelCommandListsSubmitted = 0,
            long ParallelWorkerListsDelta = 0,
            int ParallelActiveWorkers = 0,
            double ParallelCaptureMillisecondsDelta = 0.0,
            double ParallelRecordMillisecondsDelta = 0.0,
            double ParallelJoinMillisecondsDelta = 0.0);

        private struct BufferedFrameSample
        {
            public string Phase;
            public int Index;
            public long FrameId;
            public float SimulatedSeconds;
            public double WallMs;
            public double RendererCpuMs;
            public ShaderPreviewRenderer.SceneRenderer.PreparationStages? Preparation;
            public ulong? RecordingThreadCycles;
            public int FirstHostWait, HostWaitCount;
            public double PrepMs;
            public double MaterialPrepMs;
            public double SortBatchMs;
            public double? CullingMs;
            public double? InstancingMs;
            public double DrawMs;
            public double PostMs;
            public double FinalCopyMs;
            public double RecordMs;
            public double SubmitMs;
            public double WaitMs;
            public double PresentMs;
            public double CpuCopyMs;
            public long AllocatedThreadBytes;
            public long AllocatedProcessBytes;
            public int Gc0;
            public int Gc1;
            public int Gc2;
            public int Gc0Delta;
            public int Gc1Delta;
            public int Gc2Delta;
            public bool PsoCreated;
            public bool HeapSwitch;
            public bool DynamicUploadCreated;
            public long WorkingSet;
            public long DeviceBytes;
            public long? DriverLocalBytes;
            public int Reported;
            public int Missing;
            public int CoverageId;
            public int DrawCalls;
            public int InstancedDrawCalls;
            public int InstancedInstances;
            public int CbRingMaps;
            public int SurfaceMaps;
            public int PackedSurfaces;
            public int ReusedMdiMaterials;
            public long ReusedMdiTextureIndices;
            public double CullAndPackMs;
            public double BufferUploadMs;
            public int MdiDraws;
            public int CompiledPipelines;
            public bool UrpDepthPrepassRan;
            public bool SkippedHdrpDepthPrepass;
            public bool SsrActive;
            public bool VolumetricFogActive;
            public int AdvancedPostFxPasses;
            public long ReadbackBytes;
            public D3D12FrameCounters? D3D12;
            public object? OpenGlResources;
            public object? OpenGlTransfers;
            public object? Heaps;
            public long? GlPrograms;
            public long? GlFbos;
            public long? GlVaos;
            public long? GlBufferReadBytes;
            public long? GlNativeDispatches;
            public long? GlCpuDispatches;
            public long? GlQueued;
            public long? GlCompleted;
            public long? GlSynchronousReads;
            public bool HasGpuSample;
            public GpuFrameMetrics GpuSample;
            public double? GpuSampleMs;
        }

        private sealed record CoverageRecord(
            int Id, string Phase, int Index, int[] Reported, int[] Missing, int[] Unexpected);

        private readonly long _started = Stopwatch.GetTimestamp();
        private VulkanFrameCounters _vulkanStart;
        private readonly VulkanFrameCounters[]? _vulkanSamples;
        private VulkanSubmissionJournal? _submissionJournal;
        private int _submissionStart, _hostWaitStart;
        private (int First, int Count)[]? _submissionRanges;
        private long _memoryTicks, _budgetTicks, _serializationTicks, _writeTicks;
        private readonly StreamWriter _csv;
        private readonly StreamWriter _frames;
        private readonly StreamWriter _contents;
        private readonly JsonSerializerOptions _compact = new(VisualComparisonReport.JsonOptions) { WriteIndented = false };
        private readonly HashSet<int> _expected = [];
        private readonly HashSet<int> _lastItems = [];
        private readonly List<BufferedFrameSample> _bufferedSamples;
        private readonly List<CoverageRecord> _bufferedCoverage = [];
        private readonly Dictionary<long, int> _sampleIndexByFrameId = [];
        private readonly List<GpuFrameMetrics> _drainedGpuSamples = [];
        private readonly Dictionary<string, object> _snapshots = [];
        private readonly Guid _session = Guid.NewGuid();
        private int _changes, _issues, _fallbacks, _incompleteFrames, _loadedFiles, _sceneItems;
        private int _eligibleItems, _preparedItems, _emptySubMeshItems, _failedMeshItems;
        private int _gpuDuplicateFrameIds;
        private int _gc0Start, _gc1Start, _gc2Start;
        private long _d3d12PsoStart, _d3d12HeapSwitchStart, _d3d12DynUploadStart;
        private long _d3d12DescriptorsCreatedStart, _d3d12PersistentSrvHitsStart;
        private long _d3d12ParallelPassesStart, _d3d12ParallelPacketsStart, _d3d12ParallelListsStart, _d3d12ParallelWorkerSumStart;
        private double _d3d12ParallelCaptureMsStart, _d3d12ParallelRecordMsStart, _d3d12ParallelJoinMsStart;
        private long _peakRam, _peakTracked, _allocationStart, _processAllocationStart;
        private long? _peakDriver;
        private long _sampleLoopStartTicks, _sampleLoopEndTicks;
        private object? _device, _quality;
        private VisualCameraSettings? _camera;
        private double? _loadMs, _createMs, _preparationMs, _firstRenderMs, _firstVerifiedMs, _allIdsMs;
        private double? _firstRecordMs, _firstSubmitMs, _firstWaitMs;
        private bool _finished;
        internal OffscreenScenario Request { get; }
        internal OffscreenInstrumentationMode Mode => Request.InstrumentationMode;
        internal bool EffectiveCapture => Request.EffectiveCapture;
        internal bool GpuTimingEnabled => Request.GpuTiming ?? Request.EffectiveCapture;
        internal IReadOnlyList<GpuFrameMetrics> DrainedSampleGpuMetrics => _drainedGpuSamples;
        internal VisualCameraSettings[] CameraPath { get; private set; } = [];
        internal VisualReferenceMetadata? Metadata { get; private set; }

        internal OffscreenRun(OffscreenScenario request)
        {
            Request = request;
            string folder = request.OutputDirectory;
            Directory.CreateDirectory(folder);
            if (Directory.EnumerateFileSystemEntries(folder).Any())
                throw new IOException("The offscreen report directory must be empty to preserve previous measurements.");
            _bufferedSamples = new List<BufferedFrameSample>(checked(request.Frames + request.Warmup + 1));
            if (request.Backend == ShaderPreviewBackendKind.Vulkan && Mode != OffscreenInstrumentationMode.Minimal)
                _vulkanSamples = new VulkanFrameCounters[_bufferedSamples.Capacity];
            try
            {
                _csv = Open("frames.csv");
                _frames = Open("frames.jsonl");
                _contents = Open("contents.jsonl");
                _csv.WriteLine("phase,index,simulatedSeconds,wallMs,rendererCpuMs,gpuSampleMs,allocatedBytes,workingSet,deviceBytes,driverLocalBytes,eligible,reported,missing,coverageId,draws,pipelines,readbackBytes,glPrograms,glFbos,glVaos,glBufferReadBytes,glNativeDispatches,glCpuDispatches,glQueued,glCompleted,glSynchronousReads,frameId,matPrepMs,sortBatchMs,cullingMs,instancingMs,recordMs,submitMs,waitMs,presentMs,gpuSourceFrameId,gpuSourceSubmission");
            }
            catch
            {
                _contents?.Dispose();
                _frames?.Dispose();
                _csv?.Dispose();
                throw;
            }

            StreamWriter Open(string name) => new(File.Open(Path.Combine(folder, name), FileMode.CreateNew, FileAccess.Write, FileShare.Read));
        }

        internal void ReadInputs()
        {
            if (Request.MetadataPath != null)
            {
                using var input = File.OpenRead(Request.MetadataPath);
                Metadata = JsonSerializer.Deserialize<VisualReferenceMetadata>(input, VisualComparisonReport.JsonOptions)
                    ?? throw new InvalidDataException("Empty visual reference metadata.");
            }
            if (Request.CameraPath != null)
            {
                using var input = File.OpenRead(Request.CameraPath);
                CameraPath = JsonSerializer.Deserialize<VisualCameraSettings[]>(input, VisualComparisonReport.JsonOptions)
                    ?? throw new InvalidDataException("Empty camera trajectory.");
                if (CameraPath.Length != 1 && CameraPath.Length != Request.Frames)
                    throw new InvalidDataException("Supply one static camera or one camera per measured frame.");
                foreach (var camera in CameraPath)
                    if (camera == null || camera.Position is not { Length: 3 } || camera.Forward is not { Length: 3 } ||
                        camera.Up is not { Length: 3 } || camera.CullingMask != CameraPath[0].CullingMask ||
                        camera.Name != CameraPath[0].Name || camera.AllowHdr != CameraPath[0].AllowHdr ||
                        camera.AllowMsaa != CameraPath[0].AllowMsaa || camera.ClearFlags != CameraPath[0].ClearFlags)
                        throw new InvalidDataException("Each camera sample must retain the same lens identity, mask and render settings.");
            }
        }

        internal IReadOnlyList<SerializedFile> SelectScene(List<SerializedFile> files)
        {
            if (Request.SceneFile == null) return files;
            var match = files.Where(file => string.Equals(file.fileName, Request.SceneFile, StringComparison.OrdinalIgnoreCase)).ToArray();
            if (match.Length != 1)
                throw new InvalidDataException($"Expected exactly one serialized scene file named '{Request.SceneFile}', found {match.Length}.");
            return match;
        }

        internal void SceneLoaded(Scene3DPreviewSnapshot snapshot, int fileCount)
        {
            _loadedFiles = fileCount;
            _sceneItems = snapshot.Items.Count;
            _loadMs = Stopwatch.GetElapsedTime(_started).TotalMilliseconds;
        }

        internal void SetCamera(VisualCameraSettings camera) => _camera = camera;

        internal IShaderPreviewDevice CreateDevice() => Request.Backend switch
        {
            ShaderPreviewBackendKind.Direct3D11 when OperatingSystem.IsWindows() =>
                new D3D11PreviewDevice(Request.AdapterLuid, singleThreaded: false, forceSoftware: Request.ForceSoftware),
            ShaderPreviewBackendKind.Direct3D12 => Request.Direct3D12FrameContexts is int count
                ? new D3D12PreviewDevice(Request.AdapterLuid, Request.ForceSoftware, count)
                : new D3D12PreviewDevice(Request.AdapterLuid, Request.ForceSoftware),
            ShaderPreviewBackendKind.Vulkan => new VulkanPreviewDevice(new VulkanContextOptions(
                ForceSoftware: Request.ForceSoftware, PreferredAdapterLuid: Request.AdapterLuid)
                {
                    FrameContexts = Request.VulkanFrameContexts,
                    AsyncCulling = Request.VulkanAsyncCulling,
                    UseClassicRenderPasses = Request.VulkanClassicRenderPasses
                })
                {
                    RetainInlineGraphicsState = Request.VulkanRetainInlineState,
                    SpecializeSingleVertexBinding = Request.VulkanSingleVertexBinding
                },
            _ => Scene3DVisualCaptureService.CreateHeadlessDevice(Request.Backend, Request.ForceSoftware)
        };

        internal void Verify(IShaderPreviewDevice device, long start)
        {
            _createMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            var budget = device.QueryMemoryBudget();
            long luid = device switch
            {
                D3D11PreviewDevice d3d => d3d.AdapterLuid,
                D3D12PreviewDevice dx12 => dx12.AdapterLuid,
                VulkanPreviewDevice vk when vk.ZeroCopyCapabilities.DeviceLuidValid => vk.ZeroCopyCapabilities.DeviceLuid,
                OpenGlPreviewDevice gl => gl.ContextCapabilities.AdapterLuid,
                _ => budget.AdapterLuid
            };
            _device = new
            {
                device.BackendKind, device.BackendName, budget.AdapterName, adapterLuid = luid,
                device.Capabilities.IsSoftwareRenderer, budget.Architecture, budget.BudgetSource,
                dxgiDriverVersion = device is D3D12PreviewDevice dx ? (object)dx.DriverVersion : (device as D3D11PreviewDevice)?.QueryDriverVersion(),
                direct3D12 = (device as D3D12PreviewDevice)?.Hardware,
                direct3D12OptimizationPolicy = (device as D3D12PreviewDevice)?.OptimizationPolicy,
                openGl = (device as OpenGlPreviewDevice)?.ContextCapabilities.Profile,
                vulkanFrameContexts = (device as VulkanPreviewDevice)?.ProfilingContext.CommandSlotCount,
                vulkanAsyncCulling = (device as VulkanPreviewDevice)?.AsyncCullingEnabled,
                vulkan = (device as VulkanPreviewDevice)?.ContextCapabilities
            };
            Request.VerifyDevice(device.BackendKind, luid, device.Capabilities.IsSoftwareRenderer);
            if (device is VulkanPreviewDevice vulkan)
            {
                vulkan.ConfigureMemoryHistory(Request.HistoryCapacity);
                vulkan.MeasureDrawStages = Mode == OffscreenInstrumentationMode.Full;
                if (vulkan.MeasureDrawStages)
                {
                    _submissionRanges = new (int, int)[_bufferedSamples.Capacity];
                    _submissionJournal = new VulkanSubmissionJournal(_bufferedSamples.Capacity);
                    vulkan.ProfilingContext.SubmissionJournal = _submissionJournal;
                }
            }
            Snapshot(device, "empty");
        }

        private void Content<T>(T value) => _contents.WriteLine(JsonSerializer.Serialize(value, _compact));

        internal void Eligible(Scene3DRenderItem item)
        {
            _eligibleItems++;
            Content(new { kind = "eligible", item.Index, item.SourceFileName, item.GameObjectPathId,
                item.MeshPathId, item.MeshIndex, item.MaterialPathId, item.MaterialSourceFileName, item.IsShadowsOnly });
        }

        internal void EmptySubMesh(Scene3DRenderItem item, Scene3DUniqueMesh mesh)
        {
            _emptySubMeshItems++;
            Content(new { kind = "emptySubMesh", item.Index, item.MeshIndex, mesh.MeshSourceFileName, mesh.MeshPathId,
                mesh.FirstSubMesh, mesh.SubMeshCount, topology = "triangles", indexCount = 0, vertexCount = 0 });
        }

        internal void Prepared(int index, PreviewShaderIrFormat? source, bool approximate)
        {
            _preparedItems++;
            if (approximate) _fallbacks++;
            Content(new { kind = "prepared", index, source, approximate });
        }

        internal void Issue(string operation, int? index, string reason)
        {
            if (operation == "Mesh") _failedMeshItems++;
            _issues++;
            Content(new { kind = "issue", operation, index, reason });
        }

        internal void Uploaded(IReadOnlyList<Scene3DShaderDraw> draws, double prepMs, Scene3DShaderRenderOptions options)
        {
            _preparationMs = prepMs;
            if (Request.SourcePath == null)
            {
                // Generated draws include auxiliary geometry as well as the
                // requested instances. Unity items are counted during loading.
                _eligibleItems = draws.Count;
                _preparedItems = draws.Count;
            }
            _quality = new { options.EnableShadows, options.EnableSkybox, options.EnableFog, options.EnableGpuOcclusionCulling };
            foreach (var draw in draws)
                if (!draw.ShadowPassOnly && !draw.PlanarPassOnly)
                    _expected.Add(draw.ItemIndex);
            Content(new { kind = "submitted", ids = _expected.Order() });
            if (_expected.Count == 0) throw new InvalidDataException("No color draw was prepared.");
        }

        internal void ConfigureRenderer(ShaderPreviewRenderer.SceneRenderer renderer)
        {
            renderer.MeasurePreparationStages = Mode == OffscreenInstrumentationMode.Full;
            renderer.SurfaceRecordingWorkers = Request.VulkanSurfaceWorkers;
            renderer.RebuildVulkanMdiMaterialsOnTransform = Request.RebuildVulkanMdiMaterialsOnTransform;
            if (GpuTimingEnabled)
            {
                renderer.SetRetainCompletedGpuSamples(true);
                renderer.SetGpuPerFrameCalibration(Request.PerFrameClockCalibration);
            }
        }

        internal void BeginSampleLoop(ShaderPreviewRenderer.SceneRenderer renderer)
        {
            if (GpuTimingEnabled)
            {
                _drainedGpuSamples.Clear();
                renderer.DrainCompletedGpuSamples(_drainedGpuSamples, waitPending: true);
                _drainedGpuSamples.Clear();
                renderer.ClearCompletedGpuSamples();
            }
            _sampleLoopStartTicks = Stopwatch.GetTimestamp();
        }

        internal void EndSampleLoop(ShaderPreviewRenderer.SceneRenderer renderer)
        {
            _sampleLoopEndTicks = Stopwatch.GetTimestamp();
            if (GpuTimingEnabled)
            {
                _drainedGpuSamples.Clear();
                renderer.DrainCompletedGpuSamples(_drainedGpuSamples, waitPending: true);
                AttachDrainedGpuSamples();
            }
        }

        private void AttachDrainedGpuSamples()
        {
            for (int i = 0; i < _drainedGpuSamples.Count; i++)
            {
                var gm = _drainedGpuSamples[i];
                if (!gm.HasFreshTimestamps || gm.SourceFrameId == 0)
                {
                    continue;
                }
                if (!_sampleIndexByFrameId.TryGetValue(unchecked((long)gm.SourceFrameId), out int sampleIdx))
                {
                    continue;
                }
                ref var sample = ref System.Runtime.InteropServices.CollectionsMarshal.AsSpan(_bufferedSamples)[sampleIdx];
                if (sample.HasGpuSample)
                {
                    _gpuDuplicateFrameIds++;
                    continue;
                }
                double totalGpuMs = gm.DrawMilliseconds + gm.PostProcessingMilliseconds + gm.OutputMilliseconds;
                sample.HasGpuSample = true;
                sample.GpuSample = gm;
                sample.GpuSampleMs = double.IsFinite(totalGpuMs) && totalGpuMs >= 0.0 ? totalGpuMs : null;
            }
        }

        internal void MoveCamera(int index, IReadOnlyList<Scene3DShaderDraw> draws, ref NumericsMatrix view,
            ref NumericsMatrix projection, ref NumericsVector eye, ref Scene3DEffectiveLighting lighting, ref float near, ref float far)
        {
            var camera = Scene3DVisualCaptureService.ResolveCaptureCamera(CameraPath[index], Request.Width, Request.Height,
                lighting.Camera is { } active ? [active] : null);
            camera = Scene3DVisualCaptureService.ApplyInspectionGrading(camera, lighting.Environment);
            (view, projection, eye) = ShaderPreviewRenderer.ConvertSceneCamera(camera.View,
                camera.Projection(Request.Width, Request.Height), camera.PositionRH);
            lighting = lighting with { Camera = camera };
            near = camera.NearClip;
            far = camera.FarClip;
            var forward = NumericsVector.Normalize(new NumericsVector(-camera.ForwardRH.X, camera.ForwardRH.Y, camera.ForwardRH.Z));
            var mutable = (IList<Scene3DShaderDraw>)draws;
            for (int i = 0; i < mutable.Count; i++)
            {
                var draw = mutable[i];
                mutable[i] = draw with { ViewDepth = NumericsVector.Dot(draw.WorldCenterUnity - eye, forward) };
            }
        }

        private ulong? _recordingThreadStart;

        [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true)]
        private static extern nint GetCurrentThread();

        [System.Runtime.InteropServices.DllImport("kernel32.dll", ExactSpelling = true, SetLastError = true)]
        private static extern int QueryThreadCycleTime(nint thread, out ulong cycles);

        private static ulong ReadRecordingThreadCycles()
        {
            if (QueryThreadCycleTime(GetCurrentThread(), out ulong cycles) == 0)
                throw new System.ComponentModel.Win32Exception(System.Runtime.InteropServices.Marshal.GetLastPInvokeError());
            return cycles;
        }

        internal long StartFrame(IShaderPreviewDevice device)
        {
            if (Mode != OffscreenInstrumentationMode.Minimal)
            {
                _allocationStart = GC.GetAllocatedBytesForCurrentThread();
                _processAllocationStart = GC.GetTotalAllocatedBytes();
                _gc0Start = GC.CollectionCount(0);
                _gc1Start = GC.CollectionCount(1);
                _gc2Start = GC.CollectionCount(2);
                if (device is VulkanPreviewDevice vk)
                {
                    _submissionStart = _submissionJournal?.Count ?? 0;
                    _hostWaitStart = _submissionJournal?.HostWaitCount ?? 0;
                    _vulkanStart = vk.CaptureFrameCounters();
                }
                if (device is D3D12PreviewDevice dx)
                {
                    _d3d12PsoStart = dx.PipelineCreations;
                    _d3d12HeapSwitchStart = dx.DescriptorHeapSwitches;
                    _d3d12DynUploadStart = dx.DynamicUploadCreations;
                    _d3d12DescriptorsCreatedStart = dx.DescriptorsCreated;
                    _d3d12PersistentSrvHitsStart = dx.PersistentSrvTableHits;
                    _d3d12ParallelPassesStart = dx.ParallelRecordPasses;
                    _d3d12ParallelPacketsStart = dx.ParallelDrawPacketsRecorded;
                    _d3d12ParallelListsStart = dx.ParallelCommandListsSubmitted;
                    _d3d12ParallelWorkerSumStart = dx.ParallelActiveWorkerSum;
                    _d3d12ParallelCaptureMsStart = dx.ParallelCaptureMilliseconds;
                    _d3d12ParallelRecordMsStart = dx.ParallelRecordMilliseconds;
                    _d3d12ParallelJoinMsStart = dx.ParallelJoinMilliseconds;
                }
            }
            if (Mode == OffscreenInstrumentationMode.Full && OperatingSystem.IsWindows())
                _recordingThreadStart = ReadRecordingThreadCycles();
            return Stopwatch.GetTimestamp();
        }

        internal void Frame(IShaderPreviewDevice device, ShaderPreviewRenderer.SceneRenderer renderer,
            Scene3DShaderFrame frame, string phase, int index, float time, long start)
        {
            long end = Stopwatch.GetTimestamp();
            double wall = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
            bool isMinimal = Mode == OffscreenInstrumentationMode.Minimal;
            bool isFull = Mode == OffscreenInstrumentationMode.Full;
            bool isSample = phase == "sample";
            bool capture = EffectiveCapture;

            if (capture && (frame.Width != Request.Width || frame.Height != Request.Height ||
                frame.RgbaPixels.LongLength != (long)Request.Width * Request.Height * 4))
            {
                throw new InvalidDataException("Missing or incomplete offscreen readback.");
            }

            if (phase == "initial")
            {
                double elapsed = Stopwatch.GetElapsedTime(_started, end).TotalMilliseconds;
                _firstRenderMs ??= elapsed;
                _firstRecordMs = renderer.LastFrameRecordMilliseconds;
                _firstSubmitMs = renderer.LastFrameSubmitMilliseconds;
                _firstWaitMs = renderer.LastFrameWaitMilliseconds;
                if (capture) _firstVerifiedMs ??= elapsed;
            }

            BufferedFrameSample sample = default;
            sample.Phase = phase;
            sample.Index = index;
            sample.FrameId = renderer.LastFrameId;
            sample.SimulatedSeconds = time;
            sample.WallMs = wall;
            sample.RendererCpuMs = renderer.LastFrameCpuMilliseconds;
            if (isFull)
            {
                sample.Preparation = renderer.LastPreparationStages;
                if (_recordingThreadStart is ulong initialCycles)
                    sample.RecordingThreadCycles = ReadRecordingThreadCycles() - initialCycles;
            }

            if (!isMinimal)
            {
                double elapsed = Stopwatch.GetElapsedTime(_started, end).TotalMilliseconds;
                sample.AllocatedThreadBytes = GC.GetAllocatedBytesForCurrentThread() - _allocationStart;
                sample.AllocatedProcessBytes = GC.GetTotalAllocatedBytes() - _processAllocationStart;
                int gc0Now = GC.CollectionCount(0);
                int gc1Now = GC.CollectionCount(1);
                int gc2Now = GC.CollectionCount(2);
                sample.Gc0 = gc0Now;
                sample.Gc1 = gc1Now;
                sample.Gc2 = gc2Now;
                sample.Gc0Delta = Math.Max(0, gc0Now - _gc0Start);
                sample.Gc1Delta = Math.Max(0, gc1Now - _gc1Start);
                sample.Gc2Delta = Math.Max(0, gc2Now - _gc2Start);

                var reported = frame.RenderedItemIndices;
                int missing = 0;
                foreach (int item in _expected)
                    if (!reported.Contains(item)) missing++;
                if (_changes == 0 || !_lastItems.SetEquals(reported))
                {
                    _lastItems.Clear();
                    _lastItems.UnionWith(reported);
                    _changes++;
                    _bufferedCoverage.Add(new CoverageRecord(
                        _changes, phase, index,
                        _lastItems.Order().ToArray(),
                        _expected.Except(_lastItems).Order().ToArray(),
                        _lastItems.Except(_expected).Order().ToArray()));
                }
                if (missing != 0 || reported.Count == 0) _incompleteFrames++;
                else if (_issues == 0) _allIdsMs ??= elapsed;

                sample.Reported = reported.Count;
                sample.Missing = missing;
                sample.CoverageId = _changes;
                sample.PrepMs = renderer.LastFramePreparationMilliseconds;
                sample.MaterialPrepMs = renderer.LastFrameMaterialPrepMilliseconds;
                sample.SortBatchMs = renderer.LastFrameSortAndBatchMilliseconds;
                sample.CullingMs = renderer.LastFrameCullingMilliseconds;
                sample.InstancingMs = renderer.LastFrameInstancingMilliseconds;
                sample.DrawMs = renderer.LastFrameDrawMilliseconds;
                sample.PostMs = renderer.LastFramePostProcessingMilliseconds;
                sample.FinalCopyMs = renderer.LastFrameFinalCopyMilliseconds;
                sample.RecordMs = renderer.LastFrameRecordMilliseconds;
                sample.SubmitMs = renderer.LastFrameSubmitMilliseconds;
                sample.WaitMs = renderer.LastFrameWaitMilliseconds;
                sample.PresentMs = renderer.LastFramePresentMilliseconds;
                sample.CpuCopyMs = renderer.LastFrameCpuCopyMilliseconds;
                sample.DrawCalls = renderer.LastFrameDrawCallCount;
                sample.InstancedDrawCalls = renderer.LastFrameInstancedDrawCallCount;
                sample.InstancedInstances = renderer.LastFrameInstancedInstanceCount;
                sample.CbRingMaps = renderer.LastFrameCbRingMapCount;
                sample.SurfaceMaps = renderer.LastFrameSurfaceMaps;
                sample.PackedSurfaces = renderer.LastFramePackedSurfaces;
                sample.ReusedMdiMaterials = renderer.LastFrameReusedMdiMaterials;
                sample.ReusedMdiTextureIndices = renderer.LastFrameReusedMdiTextureIndices;
                sample.CullAndPackMs = renderer.LastFrameCullAndPackMilliseconds;
                sample.BufferUploadMs = renderer.LastFrameBufferUploadMilliseconds;
                sample.MdiDraws = renderer.LastFrameMdiDrawCount;
                sample.CompiledPipelines = renderer.CompiledPipelineCount;
                sample.UrpDepthPrepassRan = renderer.LastUrpDepthPrepassRan;
                sample.SkippedHdrpDepthPrepass = renderer.LastFrameSkippedHdrpDepthPrepass;
                sample.SsrActive = renderer.LastFrameSsrActive;
                sample.VolumetricFogActive = renderer.LastFrameVolumetricFogActive;
                sample.AdvancedPostFxPasses = renderer.LastFrameAdvancedPostFxPassCount;
                sample.ReadbackBytes = frame.RgbaPixels.LongLength;
                if (device is VulkanPreviewDevice vulkan)
                {
                    var delta = vulkan.CaptureFrameCounters(in _vulkanStart);
                    if (_submissionJournal != null)
                    {
                        _submissionRanges![_bufferedSamples.Count] = (_submissionStart, _submissionJournal.Count - _submissionStart);
                        sample.FirstHostWait = _hostWaitStart;
                        sample.HostWaitCount = _submissionJournal.HostWaitCount - _hostWaitStart;
                    }
                    _vulkanSamples![_bufferedSamples.Count] = delta with
                    {
                        MdiGroups = renderer.LastFrameMdiCallCount,
                        MdiCommands = renderer.LastFrameMdiCommandCount,
                        IndirectCountActive = renderer.LastFrameMdiCountActive,
                        BindlessActive = renderer.LastFrameBindlessActive,
                        PersistentSceneHit = renderer.LastFramePersistentSceneHit,
                        IncrementalUpdate = renderer.LastFramePersistentSceneIncrementalUpdate,
                        PersistentSceneFullBytes = renderer.LastFramePersistentSceneFullBytes,
                        PersistentSceneUploadBytes = renderer.LastFramePersistentSceneUploadBytes,
                        DirtyDraws = renderer.LastFramePersistentSceneDirtyDraws,
                        DirtyRanges = renderer.LastFramePersistentSceneDirtyRanges,
                        CompactionDispatches = renderer.LastFrameGpuCompactionDispatches,
                        OcclusionBypassed = renderer.LastFrameGpuOcclusionAdaptiveBypassed,
                        HiZRecordMs = renderer.LastFrameHiZBuildMilliseconds,
                        CullRecordMs = renderer.LastFrameGpuCullMilliseconds,
                        CompactionRecordMs = renderer.LastFrameGpuCompactionMilliseconds
                    };
                    sample.PsoCreated = delta.GraphicsPipelinesCreated != 0 || delta.ComputePipelinesCreated != 0;
                    sample.DynamicUploadCreated = delta.BackingCreates != 0 || delta.UploadRingChunks > _vulkanStart.UploadRingChunks;
                }

                if (device is D3D12PreviewDevice dx)
                {
                    sample.PsoCreated = dx.PipelineCreations > _d3d12PsoStart;
                    sample.HeapSwitch = dx.DescriptorHeapSwitches > _d3d12HeapSwitchStart;
                    sample.DynamicUploadCreated = dx.DynamicUploadCreations > _d3d12DynUploadStart;
                    long parallelPassesDelta = Math.Max(0L, dx.ParallelRecordPasses - _d3d12ParallelPassesStart);
                    long parallelPacketsDelta = Math.Max(0L, dx.ParallelDrawPacketsRecorded - _d3d12ParallelPacketsStart);
                    long parallelListsDelta = Math.Max(0L, dx.ParallelCommandListsSubmitted - _d3d12ParallelListsStart);
                    long parallelWorkerSumDelta = Math.Max(0L, dx.ParallelActiveWorkerSum - _d3d12ParallelWorkerSumStart);
                    int parallelActiveWorkers = parallelPassesDelta > 0
                        ? Math.Max(dx.PeakParallelActiveWorkersInSubmission, (int)Math.Round((double)parallelWorkerSumDelta / parallelPassesDelta))
                        : 0;
                    double parallelCaptureMsDelta = Math.Max(0.0, dx.ParallelCaptureMilliseconds - _d3d12ParallelCaptureMsStart);
                    double parallelRecordMsDelta = Math.Max(0.0, dx.ParallelRecordMilliseconds - _d3d12ParallelRecordMsStart);
                    double parallelJoinMsDelta = Math.Max(0.0, dx.ParallelJoinMilliseconds - _d3d12ParallelJoinMsStart);
                    long descriptorsCreatedDelta = Math.Max(0L, dx.DescriptorsCreated - _d3d12DescriptorsCreatedStart);
                    long persistentSrvHitsDelta = Math.Max(0L, dx.PersistentSrvTableHits - _d3d12PersistentSrvHitsStart);
                    sample.D3D12 = new D3D12FrameCounters(
                        dx.Generation, dx.LastSubmission, dx.PipelineCreations, dx.PipelineHits, dx.PipelineLibraryHits,
                        dx.PipelineCreationMilliseconds, dx.PipelineLibraryMilliseconds,
                        dx.DynamicUploadCreations, dx.DynamicUploadReuses, dx.ReturnedUploadBytes,
                        dx.PoolDynamicBuffers, dx.TrimUploadPages, dx.PressureReclaimedBytes, dx.GpuClearBytes,
                        dx.PassStateCalls, dx.PassStateReuses, dx.DescriptorReuses, dx.EnhancedBarrierCount, dx.EnhancedBarrierGroups,
                        dx.DescriptorWrites, dx.DescriptorHeapSwitches, dx.RootChanges,
                        dx.RootCbvCalls, dx.RootCbvReuses, dx.RootConstantCalls,
                        dx.LegacyBarrierCount, dx.LegacyBarrierGroups, dx.TableCacheHits,
                        dx.MultiDrawIndirectCalls, dx.MultiDrawIndirectCountCalls, dx.IndirectCommandsExecuted,
                        dx.BindlessActiveViewSlots,
                        DescriptorsCreated: dx.DescriptorsCreated,
                        DescriptorsCreatedDelta: descriptorsCreatedDelta,
                        PersistentSrvTableHits: dx.PersistentSrvTableHits,
                        PersistentSrvTableHitsDelta: persistentSrvHitsDelta,
                        PersistentSrvTableMisses: dx.PersistentSrvTableMisses,
                        PersistentSrvTableEvictions: dx.PersistentSrvTableEvictions,
                        PersistentSrvActiveTables: dx.PersistentSrvActiveTables,
                        ParallelRecordPasses: dx.ParallelRecordPasses,
                        ParallelRecordPassesDelta: parallelPassesDelta,
                        ParallelDrawPacketsRecorded: dx.ParallelDrawPacketsRecorded,
                        ParallelDrawPacketsRecordedDelta: parallelPacketsDelta,
                        ParallelCommandListsSubmitted: dx.ParallelCommandListsSubmitted,
                        ParallelWorkerListsDelta: parallelListsDelta,
                        ParallelActiveWorkers: parallelActiveWorkers,
                        ParallelCaptureMillisecondsDelta: parallelCaptureMsDelta,
                        ParallelRecordMillisecondsDelta: parallelRecordMsDelta,
                        ParallelJoinMillisecondsDelta: parallelJoinMsDelta);
                }

                if (isFull)
                {
                    long memoryStart = Stopwatch.GetTimestamp();
                    long ram = Environment.WorkingSet;
                    long tracked = device.QueryAllocatedDeviceBytes();
                    long budgetStart = Stopwatch.GetTimestamp();
                    _memoryTicks += budgetStart - memoryStart;
                    var budget = device.QueryMemoryBudget();
                    _budgetTicks += Stopwatch.GetTimestamp() - budgetStart;
                    long? driver = budget.BudgetQuerySupported ? budget.LocalUsageBytes : null;
                    _peakRam = Math.Max(_peakRam, ram);
                    _peakTracked = Math.Max(_peakTracked, tracked);
                    if (driver.HasValue) _peakDriver = Math.Max(_peakDriver ?? 0, driver.Value);
                    sample.WorkingSet = ram;
                    sample.DeviceBytes = tracked;
                    sample.DriverLocalBytes = driver;

                    if (device is OpenGlPreviewDevice gl)
                    {
                        var activity = gl.CaptureResourceActivity();
                        var transfers = gl.TransferMetrics;
                        sample.OpenGlResources = activity;
                        sample.OpenGlTransfers = transfers;
                        sample.GlPrograms = activity.ProgramsCompiled;
                        sample.GlFbos = activity.FboCreations;
                        sample.GlVaos = activity.VaoCreations;
                        sample.GlBufferReadBytes = activity.BufferReadBytes;
                        sample.GlNativeDispatches = activity.NativeDispatches;
                        sample.GlCpuDispatches = activity.CpuDispatches;
                        sample.GlQueued = transfers.Queued;
                        sample.GlCompleted = transfers.Completed;
                        sample.GlSynchronousReads = transfers.DirectReads;
                    }
                    if (device is VulkanPreviewDevice vk)
                    {
                        budgetStart = Stopwatch.GetTimestamp();
                        sample.Heaps = vk.QueryPerHeapBudgets();
                        _budgetTicks += Stopwatch.GetTimestamp() - budgetStart;
                    }
                }
            }

            if (isSample && sample.FrameId > 0)
            {
                _sampleIndexByFrameId[sample.FrameId] = _bufferedSamples.Count;
            }
            if (isSample && !GpuTimingEnabled && renderer.LastFrameGpuMetrics is { HasFreshTimestamps: true } fallbackGpu)
            {
                double totalGpuMs = fallbackGpu.DrawMilliseconds + fallbackGpu.PostProcessingMilliseconds + fallbackGpu.OutputMilliseconds;
                sample.HasGpuSample = true;
                sample.GpuSample = fallbackGpu;
                sample.GpuSampleMs = double.IsFinite(totalGpuMs) && totalGpuMs >= 0.0 ? totalGpuMs : null;
            }
            _bufferedSamples.Add(sample);

            if (phase == "initial")
            {
                Snapshot(device, "initial");
                if (capture)
                    VisualPngCodec.SaveRgba8(Path.Combine(Request.OutputDirectory, "initial.png"),
                        new VisualImageBuffer(frame.Width, frame.Height, frame.RgbaPixels));
            }
        }

        internal void Snapshot(IShaderPreviewDevice device, string phase)
        {
            var vk = device as VulkanPreviewDevice;
            var budget = device.QueryMemoryBudget();
            long tracked = device.QueryAllocatedDeviceBytes();
            long ram = Environment.WorkingSet;
            _peakRam = Math.Max(_peakRam, ram);
            _peakTracked = Math.Max(_peakTracked, tracked);
            if (budget.BudgetQuerySupported) _peakDriver = Math.Max(_peakDriver ?? 0, budget.LocalUsageBytes);
            _snapshots[phase] = new
            {
                logical = PreviewMemoryMetrics.CaptureDetailed(device), budget,
                placement = device is D3D12PreviewDevice dx ? (GpuFragmentationMetrics?)dx.QueryFragmentationMetrics() : null,
                openGlResources = (device as OpenGlPreviewDevice)?.CaptureResourceActivity(),
                openGlTransfers = (device as OpenGlPreviewDevice)?.TransferMetrics,
                stats = vk?.Stats, heaps = vk?.QueryHeapMetrics(), events = vk?.CaptureMemoryHistory()
            };
        }

        private void FlushBufferedOutputs()
        {
            for (int i = 0; i < _bufferedCoverage.Count; i++)
            {
                var c = _bufferedCoverage[i];
                Content(new { kind = "coverage", id = c.Id, phase = c.Phase, index = c.Index,
                    reported = c.Reported, missing = c.Missing, unexpected = c.Unexpected });
            }

            for (int i = 0; i < _bufferedSamples.Count; i++)
            {
                var s = _bufferedSamples[i];
                GpuFrameMetrics? gpu = s.HasGpuSample ? s.GpuSample : null;
                var range = _submissionRanges?[i] ?? default;
                var row = new
                {
                    session = _session, phase = s.Phase, index = s.Index, frameId = s.FrameId,
                    simulatedSeconds = s.SimulatedSeconds, wallMs = s.WallMs, rendererCpuMs = s.RendererCpuMs,
                    LastFramePreparationMilliseconds = s.PrepMs,
                    preparationStages = s.Preparation, recordingThreadCycles = s.RecordingThreadCycles,
                    LastFrameMaterialPrepMilliseconds = s.MaterialPrepMs,
                    LastFrameSortAndBatchMilliseconds = s.SortBatchMs,
                    LastFrameCullingMilliseconds = s.CullingMs,
                    LastFrameInstancingMilliseconds = s.InstancingMs,
                    LastFrameDrawMilliseconds = s.DrawMs,
                    LastFramePostProcessingMilliseconds = s.PostMs,
                    LastFrameFinalCopyMilliseconds = s.FinalCopyMs,
                    LastFrameRecordMilliseconds = s.RecordMs,
                    LastFrameSubmitMilliseconds = s.SubmitMs,
                    LastFrameWaitMilliseconds = s.WaitMs,
                    LastFramePresentMilliseconds = s.PresentMs,
                    LastFrameCpuCopyMilliseconds = s.CpuCopyMs,
                    gpuSampleMs = s.GpuSampleMs, gpu,
                    allocatedThreadBytes = s.AllocatedThreadBytes, workingSet = s.WorkingSet,
                    allocatedProcessBytes = s.AllocatedProcessBytes, gc0 = s.Gc0, gc1 = s.Gc1, gc2 = s.Gc2,
                    direct3D12 = s.D3D12,
                    vulkan = _vulkanSamples?[i],
                    vulkanSubmissions = _submissionJournal?.Slice(range.First, range.Count),
                    vulkanHostWaits = _submissionJournal?.HostWaits(s.FirstHostWait, s.HostWaitCount),
                    deviceBytes = s.DeviceBytes, driverLocalBytes = s.DriverLocalBytes,
                    eligible = _expected.Count, reported = s.Reported, missing = s.Missing, coverageId = s.CoverageId,
                    LastFrameDrawCallCount = s.DrawCalls, LastFrameInstancedDrawCallCount = s.InstancedDrawCalls,
                    LastFrameInstancedInstanceCount = s.InstancedInstances, LastFrameCbRingMapCount = s.CbRingMaps,
                    LastFrameSurfaceMaps = s.SurfaceMaps, LastFramePackedSurfaces = s.PackedSurfaces,
                    LastFrameReusedMdiMaterials = s.ReusedMdiMaterials, LastFrameReusedMdiTextureIndices = s.ReusedMdiTextureIndices,
                    LastFrameCullAndPackMilliseconds = s.CullAndPackMs, LastFrameBufferUploadMilliseconds = s.BufferUploadMs,
                    LastFrameMdiDrawCount = s.MdiDraws, CompiledPipelineCount = s.CompiledPipelines,
                    LastUrpDepthPrepassRan = s.UrpDepthPrepassRan, LastFrameSkippedHdrpDepthPrepass = s.SkippedHdrpDepthPrepass,
                    LastFrameSsrActive = s.SsrActive, LastFrameVolumetricFogActive = s.VolumetricFogActive,
                    LastFrameAdvancedPostFxPassCount = s.AdvancedPostFxPasses,
                    readbackBytes = s.ReadbackBytes, openGlResources = s.OpenGlResources, openGlTransfers = s.OpenGlTransfers,
                    heaps = s.Heaps
                };
                long serializationStart = Stopwatch.GetTimestamp();
                string json = JsonSerializer.Serialize(row, _compact);
                long writeStart = Stopwatch.GetTimestamp();
                _serializationTicks += writeStart - serializationStart;
                _frames.WriteLine(json);
                _csv.WriteLine(FormattableString.Invariant(
                    $"{s.Phase},{s.Index},{s.SimulatedSeconds:R},{s.WallMs:R},{s.RendererCpuMs:R},{s.GpuSampleMs:R},{s.AllocatedThreadBytes},{s.WorkingSet},{s.DeviceBytes},{s.DriverLocalBytes},{_expected.Count},{s.Reported},{s.Missing},{s.CoverageId},{s.DrawCalls},{s.CompiledPipelines},{s.ReadbackBytes},{s.GlPrograms},{s.GlFbos},{s.GlVaos},{s.GlBufferReadBytes},{s.GlNativeDispatches},{s.GlCpuDispatches},{s.GlQueued},{s.GlCompleted},{s.GlSynchronousReads},{s.FrameId},{s.MaterialPrepMs:R},{s.SortBatchMs:R},{s.CullingMs:R},{s.InstancingMs:R},{s.RecordMs:R},{s.SubmitMs:R},{s.WaitMs:R},{s.PresentMs:R},{gpu?.SourceFrameId},{gpu?.SourceSubmission}"));
            }
        }

        private sealed record TailCorrelationEntry(
            int SamplePos, double WallMs, bool Gc0, bool Gc1, bool Gc2, long AllocatedThreadBytes,
            bool PsoCreated, bool HeapSwitch, bool DynamicUploadCreated, double WaitMs, long UploadBytes);

        private static object[] BuildTailAnalysis(List<BufferedFrameSample> allSamples)
        {
            var entries = new List<TailCorrelationEntry>(allSamples.Count);
            for (int i = 0; i < allSamples.Count; i++)
            {
                var s = allSamples[i];
                if (s.Phase != "sample") continue;
                long uploadBytes = s.HasGpuSample ? s.GpuSample.UploadBytes : 0L;
                entries.Add(new TailCorrelationEntry(
                    i, s.WallMs, s.Gc0Delta > 0, s.Gc1Delta > 0, s.Gc2Delta > 0, s.AllocatedThreadBytes,
                    s.PsoCreated, s.HeapSwitch, s.DynamicUploadCreated, s.WaitMs, uploadBytes));
            }

            if (entries.Count == 0) return [];
            entries.Sort(static (a, b) => b.WallMs.CompareTo(a.WallMs));
            (string Name, double Fraction)[] slices =
            [
                ("slowest50", 0.50),
                ("slowest10", 0.10),
                ("slowest5", 0.05),
                ("slowest1", 0.01),
                ("slowest0_1", 0.001)
            ];
            var result = new object[slices.Length];
            for (int si = 0; si < slices.Length; si++)
            {
                var (name, fraction) = slices[si];
                int take = Math.Max(1, (int)Math.Ceiling(entries.Count * fraction));
                double sumWall = 0.0, maxWall = 0.0, totalWait = 0.0, maxWait = 0.0;
                long sumAlloc = 0L, maxAlloc = 0L, totalUpload = 0L;
                int cGc0 = 0, cGc1 = 0, cGc2 = 0, cPso = 0, cHeap = 0, cDyn = 0, cWait = 0, cUp = 0;
                for (int k = 0; k < take; k++)
                {
                    var e = entries[k];
                    sumWall += e.WallMs;
                    if (e.WallMs > maxWall) maxWall = e.WallMs;
                    sumAlloc += e.AllocatedThreadBytes;
                    if (e.AllocatedThreadBytes > maxAlloc) maxAlloc = e.AllocatedThreadBytes;
                    if (e.Gc0) cGc0++;
                    if (e.Gc1) cGc1++;
                    if (e.Gc2) cGc2++;
                    if (e.PsoCreated) cPso++;
                    if (e.HeapSwitch) cHeap++;
                    if (e.DynamicUploadCreated) cDyn++;
                    if (e.WaitMs > 0.0)
                    {
                        cWait++;
                        totalWait += e.WaitMs;
                        if (e.WaitMs > maxWait) maxWait = e.WaitMs;
                    }
                    if (e.UploadBytes > 0)
                    {
                        cUp++;
                        totalUpload += e.UploadBytes;
                    }
                }
                result[si] = new
                {
                    slice = name,
                    frameCount = take,
                    thresholdMs = entries[take - 1].WallMs,
                    meanWallMs = sumWall / take,
                    maxWallMs = maxWall,
                    framesWithGc0 = cGc0,
                    framesWithGc1 = cGc1,
                    framesWithGc2 = cGc2,
                    meanAllocatedThreadBytes = (double)sumAlloc / take,
                    maxAllocatedThreadBytes = maxAlloc,
                    framesWithPsoCreation = cPso,
                    framesWithHeapSwitch = cHeap,
                    framesWithDynamicUploadCreation = cDyn,
                    framesWithWait = cWait,
                    totalWaitMs = totalWait,
                    maxWaitMs = maxWait,
                    framesWithUpload = cUp,
                    totalUploadBytes = totalUpload
                };
            }
            return result;
        }

        internal void Finish(ExtendedVisualPerformanceMeasurement? measurement, Exception? error)
        {
            if (_finished) return;
            _finished = true;
            long outputStart = Stopwatch.GetTimestamp();
            FlushBufferedOutputs();
            _csv.Flush();
            _frames.Flush();
            _contents.Flush();
            _writeTicks = Stopwatch.GetTimestamp() - outputStart - _serializationTicks;

            List<double> wall = [], cpu = [], gpu = [];
            List<double> prep = [], matPrep = [], sortBatch = [], culling = [], instancing = [];
            List<double> draw = [], post = [], finalCopy = [], record = [], submit = [], wait = [], present = [], cpuCopy = [];
            List<double> gpuDraw = [], gpuPost = [], gpuOutput = [], gpuTransfer = [], gpuWait = [];
            List<double> parallelCapture = [], parallelRecord = [], parallelJoin = [];
            long totalParallelPasses = 0, totalParallelPackets = 0, totalParallelWorkerLists = 0;
            int maxParallelActiveWorkers = 0;
            for (int i = 0; i < _bufferedSamples.Count; i++)
            {
                var s = _bufferedSamples[i];
                if (s.Phase != "sample") continue;
                wall.Add(s.WallMs);
                cpu.Add(s.RendererCpuMs);
                if (Mode != OffscreenInstrumentationMode.Minimal)
                {
                    prep.Add(s.PrepMs);
                    matPrep.Add(s.MaterialPrepMs);
                    sortBatch.Add(s.SortBatchMs);
                    if (s.CullingMs.HasValue) culling.Add(s.CullingMs.Value);
                    if (s.InstancingMs.HasValue) instancing.Add(s.InstancingMs.Value);
                    draw.Add(s.DrawMs);
                    post.Add(s.PostMs);
                    finalCopy.Add(s.FinalCopyMs);
                    record.Add(s.RecordMs);
                    submit.Add(s.SubmitMs);
                    wait.Add(s.WaitMs);
                    present.Add(s.PresentMs);
                    cpuCopy.Add(s.CpuCopyMs);
                    if (s.D3D12 is { } d12)
                    {
                        totalParallelPasses += d12.ParallelRecordPassesDelta;
                        totalParallelPackets += d12.ParallelDrawPacketsRecordedDelta;
                        totalParallelWorkerLists += d12.ParallelWorkerListsDelta;
                        if (d12.ParallelActiveWorkers > maxParallelActiveWorkers)
                            maxParallelActiveWorkers = d12.ParallelActiveWorkers;
                        if (d12.ParallelRecordPassesDelta > 0)
                        {
                            parallelCapture.Add(d12.ParallelCaptureMillisecondsDelta);
                            parallelRecord.Add(d12.ParallelRecordMillisecondsDelta);
                            parallelJoin.Add(d12.ParallelJoinMillisecondsDelta);
                        }
                    }
                }
                if (s.GpuSampleMs.HasValue)
                {
                    gpu.Add(s.GpuSampleMs.Value);
                    gpuDraw.Add(s.GpuSample.DrawMilliseconds);
                    gpuPost.Add(s.GpuSample.PostProcessingMilliseconds);
                    gpuOutput.Add(s.GpuSample.OutputMilliseconds);
                    gpuTransfer.Add(s.GpuSample.TransferMilliseconds);
                    gpuWait.Add(s.GpuSample.WaitMilliseconds);
                }
            }

            double? throughputMs = (_sampleLoopStartTicks != 0 && _sampleLoopEndTicks >= _sampleLoopStartTicks)
                ? Stopwatch.GetElapsedTime(_sampleLoopStartTicks, _sampleLoopEndTicks).TotalMilliseconds
                : null;
            double? throughputFps = throughputMs is > 0 && wall.Count > 0 ? wall.Count * 1000.0 / throughputMs.Value : null;
            double? cadenceMs = throughputMs.HasValue && wall.Count > 0 ? throughputMs.Value / wall.Count : null;

            bool coverageSampled = Mode != OffscreenInstrumentationMode.Minimal;
            bool capture = EffectiveCapture;
            var routes = GraphicsRouting.Current.Executions.Snapshot();
            bool complete = error == null && wall.Count == Request.Frames && _issues == 0 &&
                _eligibleItems == _preparedItems + _emptySubMeshItems + _failedMeshItems &&
                (!coverageSampled || _incompleteFrames == 0) &&
                _fallbacks == 0 && !routes.Any(static r => r.Rejected);
            var report = new
            {
                schemaVersion = 2, session = _session, generatedUtc = DateTimeOffset.UtcNow,
                request = Request, device = _device, operatingSystem = Environment.OSVersion.VersionString,
                transport = capture ? "offscreen-readback" : "offscreen-submit",
                instrumentationMode = Mode,
                instrumentationCosts = new
                {
                    processAndMemoryMs = _memoryTicks * (1000.0 / Stopwatch.Frequency),
                    budgetsMs = _budgetTicks * (1000.0 / Stopwatch.Frequency),
                    frameJsonSerializationMs = _serializationTicks * (1000.0 / Stopwatch.Frequency),
                    csvCoverageAndOutputMs = _writeTicks * (1000.0 / Stopwatch.Frequency)
                },
                coverageSampled,
                presentationVerified = false, imageParityVerified = false,
                gpuTimingRequested = GpuTimingEnabled,
                status = error != null ? "failed" : complete ? (coverageSampled ? "content-accounted" : "timing-completed") : "incomplete",
                reference = Metadata?.ReferenceId, camera = _camera, quality = _quality,
                loadedFiles = _loadedFiles, sceneItems = _sceneItems, preparedColorItems = _expected.Count,
                eligibleItems = _eligibleItems, preparedItems = _preparedItems,
                emptySubMeshItems = _emptySubMeshItems, failedMeshItems = _failedMeshItems,
                approximateItems = _fallbacks, issues = _issues, incompleteFrames = _incompleteFrames,
                changes = _changes, routes, submittedSourceFormats = measurement?.ShaderRoutes == null ? null : new
                {
                    spirV = measurement.ShaderRoutes.NativeSpirVDrawCount, dxbc = measurement.ShaderRoutes.TranslatedDxbcDrawCount,
                    dxil = measurement.ShaderRoutes.TranslatedDxilDrawCount, pbr = measurement.ShaderRoutes.FallbackPbrDrawCount,
                    measurement.ShaderRoutes.SkippedOrFailedMaterialCount, measurement.ShaderRoutes.SkippedOrFailedDrawCount
                },
                timings = new
                {
                    assetLoadAndSnapshotMs = _loadMs, createDeviceMs = _createMs, prepareAndUploadMs = _preparationMs,
                    firstRenderReturnedMs = _firstRenderMs, firstRgbaReadbackMs = _firstVerifiedMs,
                    firstAllReportedIdsMs = _allIdsMs,
                    firstCompleteReadbackMs = complete && capture ? _allIdsMs : null,
                    firstFrameLatencyMs = new
                    {
                        assetLoadMs = _loadMs,
                        deviceCreateMs = _createMs,
                        prepareAndUploadMs = _preparationMs,
                        firstRecordMs = _firstRecordMs,
                        firstSubmitMs = _firstSubmitMs,
                        firstWaitMs = _firstWaitMs,
                        firstRenderReturnedMs = _firstRenderMs,
                        firstRgbaReadbackMs = _firstVerifiedMs
                    },
                    windowPresentLatencyMs = (object?)null,
                    continuousThroughputMs = throughputMs,
                    continuousThroughputFps = throughputFps,
                    frameCadenceMs = cadenceMs,
                    wallMs = FrameDistribution(wall), rendererCpuMs = FrameDistribution(cpu),
                    preparationMs = FrameDistribution(prep),
                    materialPrepMs = FrameDistribution(matPrep),
                    sortAndBatchMs = FrameDistribution(sortBatch),
                    cullingMs = FrameDistribution(culling),
                    instancingMs = FrameDistribution(instancing),
                    drawMs = FrameDistribution(draw),
                    postProcessingMs = FrameDistribution(post),
                    finalCopyMs = FrameDistribution(finalCopy),
                    recordMs = FrameDistribution(record),
                    submitMs = FrameDistribution(submit),
                    waitMs = FrameDistribution(wait),
                    presentMs = FrameDistribution(present),
                    cpuCopyMs = FrameDistribution(cpuCopy),
                    gpuSampleMs = FrameDistribution(gpu),
                    gpuDrawMs = FrameDistribution(gpuDraw),
                    gpuPostProcessingMs = FrameDistribution(gpuPost),
                    gpuOutputMs = FrameDistribution(gpuOutput),
                    gpuTransferMs = FrameDistribution(gpuTransfer),
                    gpuWaitMs = FrameDistribution(gpuWait),
                    gpuMatchedSamples = gpu.Count,
                    gpuDuplicateFrameIds = _gpuDuplicateFrameIds,
                    missingGpuSamples = wall.Count - gpu.Count,
                    parallelRecording = Request.Backend == ShaderPreviewBackendKind.Direct3D12 ? new
                    {
                        totalPasses = totalParallelPasses,
                        totalDrawPackets = totalParallelPackets,
                        totalWorkerLists = totalParallelWorkerLists,
                        maxActiveWorkers = maxParallelActiveWorkers,
                        captureMs = FrameDistribution(parallelCapture),
                        recordMs = FrameDistribution(parallelRecord),
                        joinMs = FrameDistribution(parallelJoin)
                    } : null
                },
                tailAnalysis = BuildTailAnalysis(_bufferedSamples),
                sampledPeakWorkingSet = _peakRam, sampledPeakDeviceBytes = _peakTracked,
                sampledPeakDriverLocalUsage = _peakDriver, snapshots = _snapshots,
                steadyCompilations = measurement?.Core.ShaderRecompilationsSteadyState,
                failure = error == null ? null : new
                {
                    type = error.GetType().Name, error.Message,
                    allocation = error is GpuMemoryAllocationException gpuErr ? new
                    {
                        gpuErr.NativeErrorCode, gpuErr.FailureKind, gpuErr.RequestedBytes, gpuErr.RecoveryAttempted, gpuErr.Data
                    } : null
                }
            };
            using var file = File.Open(Path.Combine(Request.OutputDirectory, "report.json"), FileMode.CreateNew, FileAccess.Write);
            JsonSerializer.Serialize(file, report, VisualComparisonReport.JsonOptions);
        }

        public void Dispose()
        {
            _contents.Dispose();
            _frames.Dispose();
            _csv.Dispose();
        }
    }
}
