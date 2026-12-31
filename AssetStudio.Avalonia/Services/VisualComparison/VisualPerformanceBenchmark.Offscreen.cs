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

internal sealed record OffscreenScenario(
    string Revision, string OutputDirectory, ShaderPreviewBackendKind Backend,
    int Width, int Height, int Warmup, int Frames, long? AdapterLuid = null,
    string? SourcePath = null, string? SceneFile = null, string? MetadataPath = null, string? CameraPath = null,
    int DrawCount = 2000, int MaterialVariants = 64, bool Capture = false, bool? GpuTiming = null,
    bool ForceSoftware = false, int HistoryCapacity = 0, float TimeStepSeconds = 0.016f,
    bool EnableShadows = true, bool EnableSkybox = true, bool? EnableFog = null,
    bool EnableGpuOcclusionCulling = false, ShaderTranslationPolicy Policy = ShaderTranslationPolicy.Compatibility,
    int? Direct3D12FrameContexts = null)
{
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
        if (GpuTiming == true && !Capture)
            throw new InvalidDataException("The GPU timing profiler requires direct readback. Request capture to measure it.");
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
                    request.Capture, out image, cancellationToken, run);
            }
            else
            {
                var options = new HighDrawSceneBenchmarkOptions(request.Width, request.Height, request.DrawCount,
                    request.MaterialVariants, EnableShadows: request.EnableShadows, ForceSoftware: request.ForceSoftware,
                    EnableGpuOcclusionCulling: request.EnableGpuOcclusionCulling, SteadyStateFrames: request.Frames);
                measurement = MeasureHighDrawCountSceneCore(request.Backend, options, request.Capture, out image, cancellationToken, run);
            }
            if (request.Capture)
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
        return new
        {
            count = samples.Count, p50 = ComputePercentileSorted(samples, 0.50),
            p95 = ComputePercentileSorted(samples, 0.95), p99 = ComputePercentileSorted(samples, 0.99),
            worst = samples[^1]
        };
    }

    private sealed class OffscreenRun : IDisposable
    {
        private readonly long _started = Stopwatch.GetTimestamp();
        private readonly Process _process;
        private readonly StreamWriter _csv;
        private readonly StreamWriter _frames;
        private readonly StreamWriter _contents;
        private readonly JsonSerializerOptions _compact = new(VisualComparisonReport.JsonOptions) { WriteIndented = false };
        private readonly HashSet<int> _expected = [];
        private readonly HashSet<int> _lastItems = [];
        private readonly List<double> _wall = [], _cpu = [], _gpu = [];
        private readonly Dictionary<string, object> _snapshots = [];
        private readonly Guid _session = Guid.NewGuid();
        private int _changes, _issues, _fallbacks, _incompleteFrames, _loadedFiles, _sceneItems;
        private long _peakRam, _peakTracked, _allocationStart, _processAllocationStart;
        private long? _peakDriver;
        private object? _device, _quality;
        private VisualCameraSettings? _camera;
        private double? _loadMs, _createMs, _preparationMs, _firstRenderMs, _firstVerifiedMs, _allIdsMs;
        private bool _finished;
        internal OffscreenScenario Request { get; }
        internal VisualCameraSettings[] CameraPath { get; private set; } = [];
        internal VisualReferenceMetadata? Metadata { get; private set; }

        internal OffscreenRun(OffscreenScenario request)
        {
            Request = request;
            string folder = request.OutputDirectory;
            Directory.CreateDirectory(folder);
            if (Directory.EnumerateFileSystemEntries(folder).Any())
                throw new IOException("The offscreen report directory must be empty to preserve previous measurements.");
            _process = Process.GetCurrentProcess();
            try
            {
                _csv = Open("frames.csv");
                _frames = Open("frames.jsonl");
                _contents = Open("contents.jsonl");
                _csv.WriteLine("phase,index,simulatedSeconds,wallMs,rendererCpuMs,gpuSampleMs,allocatedBytes,workingSet,deviceBytes,driverLocalBytes,eligible,reported,missing,coverageId,draws,pipelines,readbackBytes,glPrograms,glFbos,glVaos,glBufferReadBytes,glNativeDispatches,glCpuDispatches,glQueued,glCompleted,glSynchronousReads");
            }
            catch
            {
                _contents?.Dispose();
                _frames?.Dispose();
                _csv?.Dispose();
                _process.Dispose();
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
                ForceSoftware: Request.ForceSoftware, PreferredAdapterLuid: Request.AdapterLuid)),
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
                openGl = (device as OpenGlPreviewDevice)?.ContextCapabilities.Profile,
                vulkan = (device as VulkanPreviewDevice)?.ContextCapabilities
            };
            Request.VerifyDevice(device.BackendKind, luid, device.Capabilities.IsSoftwareRenderer);
            if (device is VulkanPreviewDevice vulkan) vulkan.ConfigureMemoryHistory(Request.HistoryCapacity);
            Snapshot(device, "empty");
        }

        private void Content<T>(T value) => _contents.WriteLine(JsonSerializer.Serialize(value, _compact));

        internal void Eligible(Scene3DRenderItem item) =>
            Content(new { kind = "eligible", item.Index, item.SourceFileName, item.GameObjectPathId,
                item.MeshPathId, item.MeshIndex, item.MaterialPathId, item.MaterialSourceFileName, item.IsShadowsOnly });

        internal void Prepared(int index, PreviewShaderIrFormat? source, bool approximate)
        {
            if (approximate) _fallbacks++;
            Content(new { kind = "prepared", index, source, approximate });
        }

        internal void Issue(string operation, int? index, string reason)
        {
            _issues++;
            Content(new { kind = "issue", operation, index, reason });
        }

        internal void Uploaded(IReadOnlyList<Scene3DShaderDraw> draws, double prepMs, Scene3DShaderRenderOptions options)
        {
            _preparationMs = prepMs;
            _quality = new { options.EnableShadows, options.EnableSkybox, options.EnableFog, options.EnableGpuOcclusionCulling };
            foreach (var draw in draws)
                if (!draw.ShadowPassOnly && !draw.PlanarPassOnly)
                    _expected.Add(draw.ItemIndex);
            Content(new { kind = "submitted", ids = _expected.Order() });
            if (_expected.Count == 0) throw new InvalidDataException("No color draw was prepared.");
        }

        internal void MoveCamera(int index, IReadOnlyList<Scene3DShaderDraw> draws, ref NumericsMatrix view,
            ref NumericsMatrix projection, ref NumericsVector eye, ref Scene3DEffectiveLighting lighting, ref float near, ref float far)
        {
            var camera = Scene3DVisualCaptureService.ResolveCaptureCamera(CameraPath[index], Request.Width, Request.Height,
                lighting.Camera is { } active ? [active] : null);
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

        internal long StartFrame()
        {
            _allocationStart = GC.GetAllocatedBytesForCurrentThread();
            _processAllocationStart = GC.GetTotalAllocatedBytes();
            return Stopwatch.GetTimestamp();
        }

        internal void Frame(IShaderPreviewDevice device, ShaderPreviewRenderer.SceneRenderer renderer,
            Scene3DShaderFrame frame, string phase, int index, float time, long start)
        {
            long end = Stopwatch.GetTimestamp();
            double elapsed = Stopwatch.GetElapsedTime(_started, end).TotalMilliseconds;
            double wall = Stopwatch.GetElapsedTime(start, end).TotalMilliseconds;
            long allocation = GC.GetAllocatedBytesForCurrentThread() - _allocationStart;
            long processAllocation = GC.GetTotalAllocatedBytes() - _processAllocationStart;
            _firstRenderMs ??= elapsed;
            bool validPixels = frame.Width == Request.Width && frame.Height == Request.Height &&
                frame.RgbaPixels.LongLength == (long)Request.Width * Request.Height * 4;
            if (Request.Capture && !validPixels) throw new InvalidDataException("Missing or incomplete offscreen readback.");
            if (validPixels) _firstVerifiedMs ??= elapsed;
            var reported = frame.RenderedItemIndices;
            int missing = 0;
            foreach (int item in _expected)
                if (!reported.Contains(item)) missing++;
            if (_changes == 0 || !_lastItems.SetEquals(reported))
            {
                _lastItems.Clear();
                _lastItems.UnionWith(reported);
                _changes++;
                Content(new { kind = "coverage", id = _changes, phase, index,
                    reported = _lastItems.Order(), missing = _expected.Except(_lastItems).Order(),
                    unexpected = _lastItems.Except(_expected).Order() });
            }
            if (missing != 0 || reported.Count == 0) _incompleteFrames++;
            else if (_issues == 0) _allIdsMs ??= elapsed;

            _process.Refresh();
            long ram = _process.WorkingSet64;
            long tracked = device.QueryAllocatedDeviceBytes();
            var budget = device.QueryMemoryBudget();
            long? driver = budget.BudgetQuerySupported ? budget.LocalUsageBytes : null;
            _peakRam = Math.Max(_peakRam, ram);
            _peakTracked = Math.Max(_peakTracked, tracked);
            if (driver.HasValue) _peakDriver = Math.Max(_peakDriver ?? 0, driver.Value);

            double cpu = renderer.LastFrameCpuMilliseconds;
            var gpu = renderer.LastFrameGpuMetrics;
            double? gpuMs = gpu is { HasFreshTimestamps: true } g ? g.DrawMilliseconds + g.PostProcessingMilliseconds + g.OutputMilliseconds : null;
            if (gpuMs.HasValue && (!double.IsFinite(gpuMs.Value) || gpuMs.Value < 0)) gpuMs = null;
            if (phase == "sample")
            {
                _wall.Add(wall);
                _cpu.Add(cpu);
                if (gpuMs.HasValue) _gpu.Add(gpuMs.Value);
            }
            var gl = device as OpenGlPreviewDevice;
            var activity = gl?.CaptureResourceActivity();
            var transfers = gl?.TransferMetrics;
            var row = new
            {
                session = _session, phase, index, simulatedSeconds = time, wallMs = wall, rendererCpuMs = cpu,
                renderer.LastFramePreparationMilliseconds, renderer.LastFrameDrawMilliseconds,
                renderer.LastFramePostProcessingMilliseconds, renderer.LastFrameFinalCopyMilliseconds,
                gpuSampleMs = gpuMs, gpu, allocatedThreadBytes = allocation, workingSet = ram,
                allocatedProcessBytes = processAllocation, gc0 = GC.CollectionCount(0), gc1 = GC.CollectionCount(1), gc2 = GC.CollectionCount(2),
                direct3D12 = device is D3D12PreviewDevice dx ? new
                {
                    dx.Generation, dx.LastSubmission, dx.PipelineCreations, dx.PipelineHits, dx.PipelineLibraryHits,
                    dx.PipelineCreationMilliseconds, dx.PipelineLibraryMilliseconds,
                    dx.DynamicUploadCreations, dx.DynamicUploadReuses, dx.ReturnedUploadBytes,
                    dx.PoolDynamicBuffers, dx.TrimUploadPages, dx.PressureReclaimedBytes, dx.GpuClearBytes,
                    dx.PassStateCalls, dx.PassStateReuses, dx.DescriptorReuses, dx.EnhancedBarrierCount, dx.EnhancedBarrierGroups,
                    dx.DescriptorWrites, dx.DescriptorHeapSwitches, dx.RootChanges
                } : null,
                deviceBytes = tracked, driverLocalBytes = driver, eligible = _expected.Count, reported = reported.Count,
                missing, coverageId = _changes, renderer.LastFrameDrawCallCount, renderer.LastFrameInstancedDrawCallCount,
                renderer.LastFrameInstancedInstanceCount, renderer.LastFrameCbRingMapCount, renderer.LastFrameMdiDrawCount,
                renderer.CompiledPipelineCount, renderer.LastUrpDepthPrepassRan, renderer.LastFrameSkippedHdrpDepthPrepass,
                renderer.LastFrameSsrActive, renderer.LastFrameVolumetricFogActive, renderer.LastFrameAdvancedPostFxPassCount,
                readbackBytes = frame.RgbaPixels.LongLength, openGlResources = activity, openGlTransfers = transfers,
                heaps = (device as VulkanPreviewDevice)?.QueryPerHeapBudgets()
            };
            _frames.WriteLine(JsonSerializer.Serialize(row, _compact));
            _csv.WriteLine(FormattableString.Invariant(
                $"{phase},{index},{time:R},{wall:R},{cpu:R},{gpuMs:R},{allocation},{ram},{tracked},{driver},{_expected.Count},{reported.Count},{missing},{_changes},{renderer.LastFrameDrawCallCount},{renderer.CompiledPipelineCount},{frame.RgbaPixels.LongLength},{activity?.ProgramsCompiled},{activity?.FboCreations},{activity?.VaoCreations},{activity?.BufferReadBytes},{activity?.NativeDispatches},{activity?.CpuDispatches},{transfers?.Queued},{transfers?.Completed},{transfers?.DirectReads}"));
            if (phase == "initial")
            {
                Snapshot(device, "initial");
                if (Request.Capture)
                    VisualPngCodec.SaveRgba8(Path.Combine(Request.OutputDirectory, "initial.png"),
                        new VisualImageBuffer(frame.Width, frame.Height, frame.RgbaPixels));
            }
        }

        internal void Snapshot(IShaderPreviewDevice device, string phase)
        {
            var vk = device as VulkanPreviewDevice;
            _snapshots[phase] = new
            {
                logical = PreviewMemoryMetrics.CaptureDetailed(device), budget = device.QueryMemoryBudget(),
                placement = device is D3D12PreviewDevice dx ? (GpuFragmentationMetrics?)dx.QueryFragmentationMetrics() : null,
                openGlResources = (device as OpenGlPreviewDevice)?.CaptureResourceActivity(),
                openGlTransfers = (device as OpenGlPreviewDevice)?.TransferMetrics,
                stats = vk?.Stats, heaps = vk?.QueryHeapMetrics(), events = vk?.CaptureMemoryHistory()
            };
        }

        internal void Finish(ExtendedVisualPerformanceMeasurement? measurement, Exception? error)
        {
            if (_finished) return;
            _finished = true;
            _csv.Flush();
            _frames.Flush();
            _contents.Flush();
            var routes = GraphicsRouting.Current.Executions.Snapshot();
            bool complete = error == null && _wall.Count == Request.Frames && _issues == 0 && _incompleteFrames == 0 &&
                _fallbacks == 0 && !routes.Any(static r => r.Rejected);
            var report = new
            {
                schemaVersion = 1, session = _session, generatedUtc = DateTimeOffset.UtcNow,
                request = Request, device = _device, operatingSystem = Environment.OSVersion.VersionString,
                transport = Request.Capture ? "offscreen-readback" : "offscreen-submit",
                presentationVerified = false, imageParityVerified = false,
                gpuTimingRequested = Request.GpuTiming ?? Request.Capture,
                status = error != null ? "failed" : complete ? "content-accounted" : "incomplete",
                reference = Metadata?.ReferenceId, camera = _camera, quality = _quality,
                loadedFiles = _loadedFiles, sceneItems = _sceneItems, preparedColorItems = _expected.Count,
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
                    firstCompleteReadbackMs = complete && Request.Capture ? _allIdsMs : null,
                    wallMs = FrameDistribution(_wall), rendererCpuMs = FrameDistribution(_cpu),
                    gpuSampleMs = FrameDistribution(_gpu), missingGpuSamples = _wall.Count - _gpu.Count
                },
                sampledPeakWorkingSet = _peakRam, sampledPeakDeviceBytes = _peakTracked,
                sampledPeakDriverLocalUsage = _peakDriver, snapshots = _snapshots,
                steadyCompilations = measurement?.Core.ShaderRecompilationsSteadyState,
                failure = error == null ? null : new
                {
                    type = error.GetType().Name, error.Message,
                    allocation = error is GpuMemoryAllocationException gpu ? new
                    {
                        gpu.NativeErrorCode, gpu.FailureKind, gpu.RequestedBytes, gpu.RecoveryAttempted, gpu.Data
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
            _process.Dispose();
        }
    }
}
