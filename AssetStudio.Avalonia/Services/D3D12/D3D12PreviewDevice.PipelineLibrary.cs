using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Scheduling;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private const int RootSignatureSchemaVersion = 2;

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern nint GetModuleHandleW(string moduleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint GetModuleFileNameW(nint module, char* buffer, uint size);

    private static readonly Lazy<string> s_d3d12RuntimeVersion = new(QueryD3D12RuntimeVersion, LazyThreadSafetyMode.ExecutionAndPublication);

    private string? _resolvedLibraryDirectory;
    private bool _pipelineLibraryDisabled;
    private bool _pipelineLibraryIsDefault = true;
    private PipelineLibrary? _pipelineLibrary;
    private bool _pipelineLibraryAttempted;
    private readonly Lock _asyncPsoGate = new();
    private readonly Dictionary<ShaderContentDigest, AsyncPsoWorkItem> _inFlightAsyncPsos = [];
    private readonly Queue<AsyncPsoWorkItem> _asyncPsoQueue = new();
    private readonly List<Task> _activeAsyncPsoWorkers = [];
    private readonly Dictionary<ShaderContentDigest, PendingAsyncPso> _completedAsyncPsos = [];
    private readonly Lock _psoFailureGate = new();
    private readonly Dictionary<(ShaderContentDigest Key, long Revision), CachedPsoFailure> _psoFailureCache = [];
    private long _psoFailureCacheRevision;
    private long _psoFailureCacheHits;
    private long _psoFailureCacheStores;
    private long _syncAwaitedAsyncPsos;
    private int _asyncPsoStopped;

    private readonly record struct PendingAsyncPso(nint Pointer, bool WasLibraryHit, double ElapsedMs);

    private readonly record struct CachedPsoFailure(int HResult, string Message);

    private sealed class AsyncPsoWorkItem(
        nint device,
        nint rootSignature,
        PreviewGraphicsPipelineDesc description,
        AttachmentKey attachments,
        ShaderContentDigest key,
        int programId)
    {
        internal const int StateQueued = 0;
        internal const int StateRunningBackground = 1;
        internal const int StateClaimedSync = 2;
        internal const int StateCancelled = 3;

        internal readonly nint Device = device;
        internal readonly nint RootSignature = rootSignature;
        internal readonly PreviewGraphicsPipelineDesc Description = description;
        internal readonly AttachmentKey Attachments = attachments;
        internal readonly ShaderContentDigest Key = key;
        internal readonly int ProgramId = programId;
        internal readonly TaskCompletionSource<bool> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal int State;
    }

    internal long PipelineLibraryHits { get; private set; }
    internal long PipelineLibraryLoadFallbacks => Volatile.Read(ref _pipelineLibraryLoadFallbacks);
    private long _pipelineLibraryLoadFallbacks;
    internal string? PipelineLibraryDiagnostic { get; private set; }
    internal bool PipelineLibraryIsReadOnly => _pipelineLibrary?.IsReadOnly == true;
    internal bool PipelineLibraryActive => _pipelineLibrary != null;
    internal long AsyncPipelineCompilations => Volatile.Read(ref _asyncPipelineCompilations);
    internal long AsyncPipelineDeduplicatedRequests => Volatile.Read(ref _asyncPipelineDeduplicatedRequests);
    internal long AsyncPipelineCacheHits => Volatile.Read(ref _asyncPipelineCacheHits);
    internal long SyncAwaitedAsyncPsos => Volatile.Read(ref _syncAwaitedAsyncPsos);
    internal long PsoFailureCacheRevision => Volatile.Read(ref _psoFailureCacheRevision);
    internal long PsoFailureCacheHits => Volatile.Read(ref _psoFailureCacheHits);
    internal long PsoFailureCacheStores => Volatile.Read(ref _psoFailureCacheStores);
    internal Action<ShaderContentDigest>? TestBeforeBackgroundPsoCompile { get; set; }
    internal bool TestForcePipelineLibraryLoadFailure { get; set; }
    internal int? TestForcePsoCreationHResult { get; set; }
    private long _asyncPipelineCompilations;
    private long _asyncPipelineDeduplicatedRequests;
    private long _asyncPipelineCacheHits;

    internal long AdvancePsoFailureCacheRevision()
    {
        long next = Interlocked.Increment(ref _psoFailureCacheRevision);
        lock (_psoFailureGate) _psoFailureCache.Clear();
        return next;
    }

    private bool IsDeterministicPsoHResult(nint device, int hr)
    {
        if (hr >= 0 || _lost || device == 0) return false;
        uint code = unchecked((uint)hr);
        if (code is 0x8007000Eu or 0x887A0005u or 0x887A0006u or 0x887A0007u or 0x887A0020u)
            return false;
        int removedReason = ((delegate* unmanaged[Stdcall]<nint, int>)V(device)[37])(device);
        if (removedReason < 0) return false;
        return code is 0x80070057u or 0x887A0001u or 0x80004001u or 0x80004005u;
    }

    private void ThrowIfCachedPsoFailure(ShaderContentDigest key)
    {
        long rev = Volatile.Read(ref _psoFailureCacheRevision);
        CachedPsoFailure cached;
        lock (_psoFailureGate)
        {
            if (!_psoFailureCache.TryGetValue((key, rev), out cached)) return;
        }
        Interlocked.Increment(ref _psoFailureCacheHits);
        throw new COMException(cached.Message, cached.HResult);
    }

    private void RecordDeterministicPsoFailureIfApplicable(nint device, ShaderContentDigest key, int hr, string operation)
    {
        if (!IsDeterministicPsoHResult(device, hr)) return;
        long rev = Volatile.Read(ref _psoFailureCacheRevision);
        string message = $"D3D12 {operation} failed (0x{hr:X8}).";
        lock (_psoFailureGate)
        {
            if (_psoFailureCache.TryAdd((key, rev), new CachedPsoFailure(hr, message)))
                Interlocked.Increment(ref _psoFailureCacheStores);
        }
    }

    private static int ComputeAsyncPsoWorkerLimit()
    {
        int recommended = GlobalWorkloadCoordinator.Default.GetRecommendedDegreeOfParallelism(
            WorkloadKind.CpuBound,
            WorkloadPriority.Background,
            Environment.ProcessorCount);
        return Math.Max(1, recommended);
    }

    internal bool SupportsPipelineLibrary => (Optional(19, 1, 0).GetValueOrDefault() & 2) != 0;

    internal static string DefaultPipelineLibraryDirectory
    {
        get
        {
            string root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrWhiteSpace(root)) root = Path.GetTempPath();
            return Path.Combine(root, "AssetStudio", "Cache", "D3D12Pipelines");
        }
    }

    internal static string D3D12RuntimeVersion => s_d3d12RuntimeVersion.Value;

    private static string QueryD3D12RuntimeVersion()
    {
        if (!OperatingSystem.IsWindows()) return Environment.OSVersion.VersionString;
        try
        {
            nint module = GetModuleHandleW("D3D12Core.dll");
            if (module == 0) module = GetModuleHandleW("d3d12.dll");
            if (module != 0)
            {
                char* buffer = stackalloc char[512];
                uint written = GetModuleFileNameW(module, buffer, 512);
                if (written > 0 && written < 512)
                {
                    string path = new(buffer, 0, (int)written);
                    var info = FileVersionInfo.GetVersionInfo(path);
                    string version = !string.IsNullOrWhiteSpace(info.FileVersion)
                        ? info.FileVersion
                        : $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
                    return $"{Path.GetFileName(path)}:{version}/{Environment.OSVersion.Version}";
                }
            }
        }
        catch
        {
            // Fall back to OS version when module inspection is unavailable.
        }
        return Environment.OSVersion.Version.ToString();
    }

    internal static string? ResolvePipelineLibraryDirectory(string? configured, out bool explicitlyDisabled, out bool isDefault)
    {
        if (string.IsNullOrWhiteSpace(configured))
        {
            explicitlyDisabled = false;
            isDefault = true;
            return DefaultPipelineLibraryDirectory;
        }
        string trimmed = configured.Trim();
        if (trimmed.Equals("0", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("off", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            explicitlyDisabled = true;
            isDefault = false;
            return null;
        }
        explicitlyDisabled = false;
        isDefault = false;
        return trimmed;
    }

    internal static ShaderContentDigest LibraryIdentity(long luid, string driver, bool software, int shaderModel, int rootVersion)
        => ShaderContentDigest.ComputeUtf8(FormattableString.Invariant(
            $"D3D12-PSO-1/{RuntimeInformation.ProcessArchitecture}/{luid:X16}/{driver}/{software}/{shaderModel:X}/{rootVersion}"));

    internal static ShaderContentDigest LibraryIdentity(
        long luid,
        uint vendorId,
        uint deviceId,
        string driver,
        bool software,
        int shaderModel,
        int rootVersion,
        string d3d12RuntimeVersion,
        int rootSignatureSchemaVersion = RootSignatureSchemaVersion)
        => ShaderContentDigest.ComputeUtf8(FormattableString.Invariant(
            $"D3D12-PSO-2/{RuntimeInformation.ProcessArchitecture}/{luid:X16}/{vendorId:X4}:{deviceId:X4}/{driver}/{software}/{shaderModel:X}/{rootVersion}/{rootSignatureSchemaVersion}/{d3d12RuntimeVersion}"));

    private void ApplyPipelineLibraryPolicy(
        string? resolvedDirectory,
        bool explicitlyDisabled,
        bool isDefault)
    {
        _resolvedLibraryDirectory = resolvedDirectory;
        _pipelineLibraryDisabled = explicitlyDisabled;
        _pipelineLibraryIsDefault = isDefault;
    }

    private void EnsurePipelineLibrary()
    {
        if (_pipelineLibrary != null || _pipelineLibraryAttempted) return;
        _pipelineLibraryAttempted = true;
        string? directory = _resolvedLibraryDirectory;
        bool disabled = _pipelineLibraryDisabled;
        bool isDefault = _pipelineLibraryIsDefault;
        if (disabled || directory == null) return;
        if (!isDefault)
        {
            OpenPipelineLibrary(directory, allowReadOnlyFallback: false);
            return;
        }
        if (!SupportsPipelineLibrary || !Version.TryParse(DriverVersion, out _))
        {
            PipelineLibraryDiagnostic = !SupportsPipelineLibrary
                ? "D3D12_SHADER_CACHE_SUPPORT_LIBRARY is unavailable on this device."
                : "D3D12 pipeline library requires a verified driver version.";
            return;
        }
        try
        {
            OpenPipelineLibrary(directory, allowReadOnlyFallback: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            PipelineLibraryDiagnostic = $"D3D12 persistent pipeline library disabled for this session: {ex.Message}";
            OptimizationPolicy = D3D12OptimizationPolicy.WithUpdatedDecision(
                OptimizationPolicy,
                new D3D12OptimizationDecision(
                    "PipelineLibrary",
                    D3D12OptimizationPolicy.EnvPipelineLibrary,
                    D3D12OptimizationStatus.Unavailable,
                    false,
                    PipelineLibraryDiagnostic));
            Logger.Warning(PipelineLibraryDiagnostic);
        }
    }

    internal void OpenPipelineLibrary(string directory) =>
        OpenPipelineLibrary(directory, allowReadOnlyFallback: false, driverVersionOverride: null);

    internal void OpenPipelineLibrary(string directory, bool allowReadOnlyFallback, string? driverVersionOverride = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_pipelineLibrary != null || _pipelineStates.Count != 0)
            throw new InvalidOperationException("Select the D3D12 pipeline library before creating any PSOs.");
        if (!Path.IsPathFullyQualified(directory) || new Uri(Path.GetFullPath(directory)).IsUnc)
            throw new ArgumentException("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY requires an absolute local directory.");
        if (!SupportsPipelineLibrary)
            throw new NotSupportedException("D3D12_SHADER_CACHE_SUPPORT_LIBRARY is unavailable on this device.");
        string effectiveDriver = driverVersionOverride ?? DriverVersion;
        if (!Version.TryParse(effectiveDriver, out _))
            throw new NotSupportedException("D3D12 pipeline library requires a verified driver version.");
        var identity = LibraryIdentity(
            AdapterLuid,
            _description.Vendor,
            _description.DeviceId,
            effectiveDriver,
            IsSoftware,
            ShaderModel,
            RootSignatureVersion,
            D3D12RuntimeVersion,
            RootSignatureSchemaVersion);
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, identity.ToHexString() + ".pso");
        long start = Stopwatch.GetTimestamp();
        try { _pipelineLibrary = new PipelineLibrary(_device, path, identity, allowReadOnlyFallback); }
        finally { PipelineLibraryMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds; }
        _pipelineLibraryAttempted = true;
        PipelineLibraryDiagnostic = _pipelineLibrary.Diagnostic;
    }

    private void ClosePipelineLibrary(bool save)
    {
        DrainAsyncPsoPreparations();
        using var library = _pipelineLibrary;
        _pipelineLibrary = null;
        if (save) library?.Save();
    }

    private void DrainAsyncPsoPreparations()
    {
        Volatile.Write(ref _asyncPsoStopped, 1);
        Task[] workers;
        lock (_asyncPsoGate)
        {
            while (_asyncPsoQueue.Count > 0)
            {
                var queued = _asyncPsoQueue.Dequeue();
                if (Interlocked.CompareExchange(ref queued.State, AsyncPsoWorkItem.StateCancelled, AsyncPsoWorkItem.StateQueued) == AsyncPsoWorkItem.StateQueued)
                {
                    if (_inFlightAsyncPsos.TryGetValue(queued.Key, out var current) && ReferenceEquals(current, queued))
                        _inFlightAsyncPsos.Remove(queued.Key);
                    Release(queued.RootSignature);
                    Release(queued.Device);
                    queued.Completion.TrySetResult(false);
                }
            }
            workers = _activeAsyncPsoWorkers.Count == 0 ? [] : [.. _activeAsyncPsoWorkers];
        }
        if (workers.Length > 0)
        {
            try { Task.WaitAll(workers); }
            catch { /* Faults are observed by callers and never prevent clean teardown. */ }
        }
        lock (_asyncPsoGate)
        {
            foreach (var entry in _completedAsyncPsos.Values)
                Release(entry.Pointer);
            _completedAsyncPsos.Clear();
            _inFlightAsyncPsos.Clear();
            _asyncPsoQueue.Clear();
            _activeAsyncPsoWorkers.Clear();
        }
    }

    private void EnsureAsyncPsoWorkersLocked()
    {
        if (Volatile.Read(ref _asyncPsoStopped) != 0 || _asyncPsoQueue.Count == 0) return;
        for (int i = _activeAsyncPsoWorkers.Count - 1; i >= 0; i--)
        {
            if (_activeAsyncPsoWorkers[i].IsCompleted)
                _activeAsyncPsoWorkers.RemoveAt(i);
        }
        int limit = ComputeAsyncPsoWorkerLimit();
        while (_activeAsyncPsoWorkers.Count < limit && _activeAsyncPsoWorkers.Count < _asyncPsoQueue.Count)
        {
            _activeAsyncPsoWorkers.Add(Task.Run(RunAsyncPsoWorkerLoop));
        }
    }

    private void RunAsyncPsoWorkerLoop()
    {
        while (Volatile.Read(ref _asyncPsoStopped) == 0)
        {
            AsyncPsoWorkItem? item = null;
            lock (_asyncPsoGate)
            {
                while (_asyncPsoQueue.Count > 0)
                {
                    var candidate = _asyncPsoQueue.Dequeue();
                    if (Interlocked.CompareExchange(ref candidate.State, AsyncPsoWorkItem.StateRunningBackground, AsyncPsoWorkItem.StateQueued) == AsyncPsoWorkItem.StateQueued)
                    {
                        item = candidate;
                        break;
                    }
                }
                if (item == null) return;
            }
            ExecuteAsyncPsoWorkItem(item);
        }
    }

    private void ExecuteAsyncPsoWorkItem(AsyncPsoWorkItem item)
    {
        try
        {
            var library = Volatile.Read(ref _pipelineLibrary);
            bool ok = CompileGraphicsPsoBackground(item, library);
            item.Completion.TrySetResult(ok);
        }
        catch (Exception ex)
        {
            item.Completion.TrySetException(ex);
        }
    }

    internal Task<bool> PrepareGraphicsPipelineAsync(
        GpuGraphicsPipelineHandle pipeline,
        AttachmentKey attachments,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        cancellationToken.ThrowIfCancellationRequested();

        PreviewGraphicsPipelineDesc desc;
        nint rootSignature;
        ShaderContentDigest key;
        nint nativeDevice;

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_lost) throw Invalidated();
            if (Volatile.Read(ref _asyncPsoStopped) != 0) return Task.FromResult(false);
            if (!_graphicsPrograms.TryGetValue(pipeline.Id, out var program))
                throw new InvalidOperationException("Invalid or retired Direct3D 12 graphics pipeline.");

            if (program.Variants.ContainsKey(attachments))
            {
                Interlocked.Increment(ref _asyncPipelineCacheHits);
                return Task.FromResult(true);
            }

            key = GraphicsKey(program.Description, program.Layout.SignatureDigest, attachments);
            ThrowIfCachedPsoFailure(key);
            if (TryReferenceState(key, out var existing))
            {
                program.Variants[attachments] = existing;
                Interlocked.Increment(ref _asyncPipelineCacheHits);
                return Task.FromResult(true);
            }

            EnsurePipelineLibrary();
            desc = program.Description;
            rootSignature = program.Layout.Signature;
            nativeDevice = _device;

            PendingAsyncPso adopted = default;
            bool hasAdopted = false;
            Task<bool>? returnTask = null;
            lock (_asyncPsoGate)
            {
                if (Volatile.Read(ref _asyncPsoStopped) != 0)
                    return Task.FromResult(false);
                if (_completedAsyncPsos.Remove(key, out adopted))
                {
                    hasAdopted = true;
                }
                else if (_inFlightAsyncPsos.TryGetValue(key, out var existingItem))
                {
                    Interlocked.Increment(ref _asyncPipelineDeduplicatedRequests);
                    var existingTask = existingItem.Completion.Task;
                    returnTask = cancellationToken.CanBeCanceled ? existingTask.WaitAsync(cancellationToken) : existingTask;
                }
                else
                {
                    // Retain COM references for the duration of free-threaded compilation.
                    ((delegate* unmanaged[Stdcall]<nint, uint>)V(nativeDevice)[1])(nativeDevice);
                    ((delegate* unmanaged[Stdcall]<nint, uint>)V(rootSignature)[1])(rootSignature);

                    var item = new AsyncPsoWorkItem(nativeDevice, rootSignature, desc, attachments, key, pipeline.Id);
                    _inFlightAsyncPsos[key] = item;
                    _asyncPsoQueue.Enqueue(item);
                    EnsureAsyncPsoWorkersLocked();
                    var task = item.Completion.Task;
                    returnTask = cancellationToken.CanBeCanceled ? task.WaitAsync(cancellationToken) : task;
                }
            }

            if (hasAdopted)
            {
                AdoptPendingAsyncPsoLocked(program, attachments, key, adopted);
                Interlocked.Increment(ref _asyncPipelineCacheHits);
                return Task.FromResult(true);
            }
            return returnTask!;
        }
    }

    internal bool TryAdoptPreparedGraphicsPipeline(GpuGraphicsPipelineHandle pipeline, AttachmentKey attachments)
    {
        lock (_gate)
        {
            if (_disposed || _lost || !_graphicsPrograms.TryGetValue(pipeline.Id, out var program))
                return false;
            if (program.Variants.ContainsKey(attachments)) return true;
            var key = GraphicsKey(program.Description, program.Layout.SignatureDigest, attachments);
            if (TryReferenceState(key, out var existing))
            {
                program.Variants[attachments] = existing;
                return true;
            }
            return TryAdoptCompletedAsyncPsoLocked(program, attachments, key);
        }
    }

    private bool TryAdoptCompletedAsyncPsoLocked(GraphicsProgram program, AttachmentKey attachments, ShaderContentDigest key)
    {
        PendingAsyncPso ready;
        lock (_asyncPsoGate)
        {
            if (!_completedAsyncPsos.Remove(key, out ready)) return false;
        }
        AdoptPendingAsyncPsoLocked(program, attachments, key, ready);
        return true;
    }

    private bool TryResolveInFlightAsyncPsoLocked(
        GraphicsProgram program,
        AttachmentKey attachments,
        ShaderContentDigest key,
        out NativePso? resolved,
        out AsyncPsoWorkItem? claimedSyncItem)
    {
        resolved = null;
        claimedSyncItem = null;
        PendingAsyncPso ready = default;
        bool hasReady = false;
        AsyncPsoWorkItem? runningItem = null;

        lock (_asyncPsoGate)
        {
            if (_completedAsyncPsos.Remove(key, out ready))
            {
                hasReady = true;
            }
            else if (_inFlightAsyncPsos.TryGetValue(key, out var item))
            {
                if (Interlocked.CompareExchange(ref item.State, AsyncPsoWorkItem.StateClaimedSync, AsyncPsoWorkItem.StateQueued) == AsyncPsoWorkItem.StateQueued)
                {
                    // Claim before a background worker pops it to avoid head-of-line delay while still deduplicating.
                    Release(item.RootSignature);
                    Release(item.Device);
                    claimedSyncItem = item;
                }
                else
                {
                    runningItem = item;
                }
            }
        }

        if (hasReady)
        {
            AdoptPendingAsyncPsoLocked(program, attachments, key, ready);
            if (program.Variants.TryGetValue(attachments, out var adoptedState))
            {
                resolved = adoptedState;
                return true;
            }
            return false;
        }

        if (runningItem != null)
        {
            Interlocked.Increment(ref _asyncPipelineDeduplicatedRequests);
            Interlocked.Increment(ref _syncAwaitedAsyncPsos);
            try
            {
                _ = runningItem.Completion.Task.GetAwaiter().GetResult();
            }
            catch
            {
                ThrowIfCachedPsoFailure(key);
                throw;
            }

            if (program.Variants.TryGetValue(attachments, out var variantState))
            {
                PipelineHits++;
                resolved = variantState;
                return true;
            }
            if (TryAdoptCompletedAsyncPsoLocked(program, attachments, key) &&
                program.Variants.TryGetValue(attachments, out var adoptedAfterWait))
            {
                resolved = adoptedAfterWait;
                return true;
            }
            if (TryReferenceState(key, out var existingState))
            {
                program.Variants.Add(attachments, existingState);
                resolved = existingState;
                return true;
            }
        }

        return false;
    }

    private void CompleteClaimedSyncAsyncPso(AsyncPsoWorkItem item, Exception? error)
    {
        lock (_asyncPsoGate)
        {
            if (_inFlightAsyncPsos.TryGetValue(item.Key, out var current) && ReferenceEquals(current, item))
                _inFlightAsyncPsos.Remove(item.Key);
        }
        if (error != null) item.Completion.TrySetException(error);
        else item.Completion.TrySetResult(true);
    }

    private void AdoptPendingAsyncPsoLocked(GraphicsProgram program, AttachmentKey attachments, ShaderContentDigest key, PendingAsyncPso ready)
    {
        try
        {
            if (TryReferenceState(key, out var existing))
            {
                Release(ready.Pointer);
                program.Variants[attachments] = existing;
                return;
            }
            var state = new NativePso(key, ready.Pointer);
            _pipelineStates.Add(key, state);
            program.Variants[attachments] = state;
            if (ready.WasLibraryHit)
            {
                PipelineLibraryHits++;
                PipelineLibraryMilliseconds += ready.ElapsedMs;
            }
            else
            {
                PipelineCreations++;
                PipelineCreationMilliseconds += ready.ElapsedMs;
            }
        }
        catch
        {
            Release(ready.Pointer);
            throw;
        }
    }

    private bool CompileGraphicsPsoBackground(AsyncPsoWorkItem item, PipelineLibrary? library)
    {
        nint device = item.Device;
        nint rootSignature = item.RootSignature;
        var desc = item.Description;
        var attachments = item.Attachments;
        var key = item.Key;
        int programId = item.ProgramId;
        nint compiled = 0;
        bool wasLibraryHit = false;
        double elapsedMs = 0;
        try
        {
            if (Volatile.Read(ref _asyncPsoStopped) != 0) return false;
            TestBeforeBackgroundPsoCompile?.Invoke(key);
            if (Volatile.Read(ref _asyncPsoStopped) != 0) return false;
            ThrowIfCachedPsoFailure(key);

            var vs = desc.NativeVertex?.Bytecode ?? desc.Vertex.Bytecode;
            var ps = desc.NativeFragment?.Bytecode ?? desc.Fragment?.Bytecode;
            var hs = desc.NativeHull?.Bytecode ?? desc.Hull?.Bytecode;
            var ds = desc.NativeDomain?.Bytecode ?? desc.Domain?.Bytecode;
            var gs = desc.NativeGeometry?.Bytecode ?? desc.Geometry?.Bytecode;
            var elements = new InputElement[desc.VertexAttributes.Count];
            var native = GraphicsState(desc, attachments);
            native.Root = rootSignature;
            try
            {
                for (int i = 0; i < elements.Length; i++)
                {
                    var attr = desc.VertexAttributes[i];
                    elements[i] = new InputElement
                    {
                        Index = attr.SemanticIndex,
                        Format = AttributeFormat(attr),
                        Stream = attr.InputSlot,
                        Offset = attr.ByteOffset,
                        Classification = attr.InstanceStepRate > 0 ? 1 : 0,
                        StepRate = attr.InstanceStepRate,
                        Semantic = Marshal.StringToCoTaskMemUTF8(attr.SemanticName)
                    };
                }
                fixed (InputElement* layout = elements)
                fixed (byte* v = vs, p = ps, h = hs, d = ds, g = gs)
                {
                    native.Vertex = new(v, vs);
                    native.Pixel = new(p, ps);
                    native.Hull = new(h, hs);
                    native.Domain = new(d, ds);
                    native.Geometry = new(g, gs);
                    native.Layout = new() { Elements = layout, Count = elements.Length };

                    Guid iid = new("765a30f3-f624-4c6f-a828-ace948622445");
                    long start = Stopwatch.GetTimestamp();
                    bool cached = library?.Contains(key) == true;
                    int hr = cached
                        ? library!.Load(key, &native, compute: false, &iid, &compiled)
                        : ((delegate* unmanaged[Stdcall]<nint, void*, Guid*, nint*, int>)V(device)[10])
                            (device, &native, &iid, &compiled);
                    elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                    if (hr < 0)
                    {
                        if (cached)
                        {
                            // Retry via direct device creation if library load failed concurrently.
                            hr = ((delegate* unmanaged[Stdcall]<nint, void*, Guid*, nint*, int>)V(device)[10])
                                (device, &native, &iid, &compiled);
                            cached = false;
                            Interlocked.Increment(ref _pipelineLibraryLoadFallbacks);
                        }
                        if (hr < 0)
                            RecordDeterministicPsoFailureIfApplicable(device, key, hr, $"CreateGraphicsPipelineState {key}");
                        Check(hr, $"Async CreateGraphicsPipelineState {key}");
                    }
                    wasLibraryHit = cached;
                    if (!cached && library != null && !library.IsReadOnly && Volatile.Read(ref _asyncPsoStopped) == 0)
                    {
                        library.TryStore(key, compiled);
                    }
                }
            }
            finally
            {
                foreach (var element in elements) Marshal.FreeCoTaskMem(element.Semantic);
            }

            Interlocked.Increment(ref _asyncPipelineCompilations);

            // Opportunistically publish directly when the device gate is uncontended;
            // otherwise park in _completedAsyncPsos so teardown never deadlocks.
            if (Volatile.Read(ref _asyncPsoStopped) == 0 && _gate.TryEnter())
            {
                try
                {
                    if (!_disposed && !_lost)
                    {
                        if (!TryReferenceState(key, out var existing))
                        {
                            existing = new NativePso(key, compiled);
                            _pipelineStates.Add(key, existing);
                            compiled = 0;
                            if (wasLibraryHit)
                            {
                                PipelineLibraryHits++;
                                PipelineLibraryMilliseconds += elapsedMs;
                            }
                            else
                            {
                                PipelineCreations++;
                                PipelineCreationMilliseconds += elapsedMs;
                            }
                        }
                        else
                        {
                            Release(compiled);
                            compiled = 0;
                        }

                        if (_graphicsPrograms.TryGetValue(programId, out var liveProgram) &&
                            !liveProgram.Variants.ContainsKey(attachments))
                        {
                            liveProgram.Variants[attachments] = existing;
                            existing.References++;
                        }
                        DropState(existing);
                        return true;
                    }
                }
                finally { _gate.Exit(); }
            }

            lock (_asyncPsoGate)
            {
                // Atomically publish completed PSO and clear in-flight entry under one lock so
                // concurrent callers never observe a gap between _completedAsyncPsos and _inFlightAsyncPsos.
                if (_inFlightAsyncPsos.TryGetValue(key, out var current) && ReferenceEquals(current, item))
                    _inFlightAsyncPsos.Remove(key);
                if (Volatile.Read(ref _asyncPsoStopped) != 0 || _completedAsyncPsos.ContainsKey(key))
                {
                    Release(compiled);
                    compiled = 0;
                    return Volatile.Read(ref _asyncPsoStopped) == 0;
                }
                _completedAsyncPsos[key] = new PendingAsyncPso(compiled, wasLibraryHit, elapsedMs);
                compiled = 0;
                return true;
            }
        }
        finally
        {
            if (compiled != 0) Release(compiled);
            lock (_asyncPsoGate)
            {
                if (_inFlightAsyncPsos.TryGetValue(key, out var current) && ReferenceEquals(current, item))
                    _inFlightAsyncPsos.Remove(key);
            }
            Release(rootSignature);
            Release(device);
        }
    }

    // A single writer owns the index and native blob together. In read-only fallback mode,
    // a secondary process still consumes cached PSOs safely without racing on disk writes.
    private sealed class PipelineLibrary : IDisposable
    {
        private const int HeaderSize = 96;
        private readonly Lock _gate = new();
        private readonly FileStream? _lease;
        private readonly string _path;
        private readonly ShaderContentDigest _identity;
        private readonly HashSet<ShaderContentDigest> _keys = [];
        private byte* _blob;
        private nint _library;
        private bool _dirty;
        internal bool IsReadOnly => _lease == null;
        internal string? Diagnostic { get; private set; }

        internal PipelineLibrary(nint device, string path, ShaderContentDigest identity, bool allowReadOnlyFallback)
        {
            _path = path;
            _identity = identity;
            try
            {
                _lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException) when (allowReadOnlyFallback)
            {
                _lease = null;
                Diagnostic = "Opened D3D12 pipeline library in read-only mode while another process holds the writer lock.";
            }

            nint device1 = 0;
            try
            {
                Guid iid = new("77acce80-638e-4e65-8895-c1f23386863e");
                Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(device)[0])
                    (device, &iid, &device1), "ID3D12Device1");
                if (File.Exists(path))
                {
                    try { Read(device1); }
                    catch (Exception failure) when (failure is InvalidDataException ||
                        (IsReadOnly && failure is IOException or UnauthorizedAccessException))
                    {
                        ReleaseNative();
                        _keys.Clear();
                        Diagnostic = $"Rebuilding the D3D12 pipeline library. {failure.Message}";
                        Logger.Warning(Diagnostic);
                    }
                }
                if (_library == 0) Check(Create(device1, null, 0), "CreatePipelineLibrary");
            }
            catch { Dispose(); throw; }
            finally { Release(device1); }
        }

        private int Create(nint device, byte* data, nuint length)
        {
            Guid iid = new("c64226a8-9201-46af-b4cc-53fb9ff7414f");
            nint library = 0;
            int hr = ((delegate* unmanaged[Stdcall]<nint, byte*, nuint, Guid*, nint*, int>)V(device)[44])
                (device, data, length, &iid, &library);
            if (hr >= 0) _library = library;
            return hr;
        }

        private void Read(nint device)
        {
            using var stream = File.Open(_path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            Span<byte> header = stackalloc byte[HeaderSize];
            if (stream.Length < header.Length) throw new InvalidDataException("Truncated PSO header.");
            stream.ReadExactly(header);
            int count = BinaryPrimitives.ReadInt32LittleEndian(header[72..]);
            long length = BinaryPrimitives.ReadInt64LittleEndian(header[80..]);
            long offset = HeaderSize + (long)count * ShaderContentDigest.ByteSize;
            if (!header[32..40].SequenceEqual("ASPSO001"u8) || ShaderContentDigest.ReadFrom(header[40..]) != _identity ||
                count <= 0 || length <= 0 || offset > stream.Length || stream.Length - offset != length)
                throw new InvalidDataException("Incompatible or truncated PSO index or driver blob.");
            Span<byte> digest = stackalloc byte[ShaderContentDigest.ByteSize];
            stream.Position = digest.Length;
            SHA256.HashData(stream, digest);
            if (!digest.SequenceEqual(header[..digest.Length])) throw new InvalidDataException("PSO checksum mismatch.");
            stream.Position = HeaderSize;
            for (int i = 0; i < count; ++i)
            {
                stream.ReadExactly(digest);
                if (!_keys.Add(ShaderContentDigest.ReadFrom(digest)))
                    throw new InvalidDataException("Duplicate key in the PSO index.");
            }

            // Copy into unmanaged memory so CreatePipelineLibrary holds a stable address
            // without pinning an OS file handle across concurrent readers/writers or GC compaction.
            byte* blob = (byte*)NativeMemory.Alloc(checked((nuint)length));
            try
            {
                long remaining = length;
                long written = 0;
                while (remaining > 0)
                {
                    int chunk = (int)Math.Min(remaining, int.MaxValue);
                    stream.ReadExactly(new Span<byte>(blob + written, chunk));
                    written += chunk;
                    remaining -= chunk;
                }
            }
            catch
            {
                NativeMemory.Free(blob);
                throw;
            }
            _blob = blob;
            int result = Create(device, blob, checked((nuint)length));
            if ((uint)result is 0x80070057 or 0x887e0001 or 0x887e0002)
                throw new InvalidDataException($"Driver rejected the PSO library (0x{result:X8}).");
            Check(result, "CreatePipelineLibrary from disk");
        }

        internal bool Contains(ShaderContentDigest key)
        {
            lock (_gate) return _keys.Contains(key);
        }

        internal int Load(ShaderContentDigest key, void* desc, bool compute, Guid* iid, nint* state)
        {
            char* name = stackalloc char[ShaderContentDigest.HexCharLength + 1];
            key.WriteHex(new Span<char>(name, ShaderContentDigest.HexCharLength));
            name[ShaderContentDigest.HexCharLength] = '\0';
            lock (_gate)
            {
                if (_library == 0) return unchecked((int)0x80004005);
                return ((delegate* unmanaged[Stdcall]<nint, char*, void*, Guid*, nint*, int>)V(_library)[compute ? 10 : 9])
                    (_library, name, desc, iid, state);
            }
        }

        internal void Store(ShaderContentDigest key, nint state)
        {
            char* name = stackalloc char[ShaderContentDigest.HexCharLength + 1];
            key.WriteHex(new Span<char>(name, ShaderContentDigest.HexCharLength));
            name[ShaderContentDigest.HexCharLength] = '\0';
            lock (_gate)
            {
                if (_library == 0 || _keys.Contains(key)) return;
                Check(((delegate* unmanaged[Stdcall]<nint, char*, nint, int>)V(_library)[8])
                    (_library, name, state), "StorePipeline");
                _keys.Add(key);
                if (!IsReadOnly) _dirty = true;
            }
        }

        internal void TryStore(ShaderContentDigest key, nint state)
        {
            char* name = stackalloc char[ShaderContentDigest.HexCharLength + 1];
            key.WriteHex(new Span<char>(name, ShaderContentDigest.HexCharLength));
            name[ShaderContentDigest.HexCharLength] = '\0';
            lock (_gate)
            {
                if (_library == 0 || IsReadOnly || _keys.Contains(key)) return;
                int hr = ((delegate* unmanaged[Stdcall]<nint, char*, nint, int>)V(_library)[8])
                    (_library, name, state);
                if (hr >= 0)
                {
                    _keys.Add(key);
                    _dirty = true;
                }
            }
        }

        internal void Save()
        {
            lock (_gate)
            {
                if (!_dirty || IsReadOnly || _library == 0) return;
                long length = checked((long)((delegate* unmanaged[Stdcall]<nint, nuint>)V(_library)[11])(_library));
                if (length == 0) throw new InvalidDataException("D3D12 returned an empty serialized PSO library.");
                string temporary = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
                var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                try
                {
                    using (stream) Write(stream, length);
                    ReleaseNative();
                    bool moved = false;
                    for (int attempt = 0; attempt < 5; attempt++)
                    {
                        try
                        {
                            File.Move(temporary, _path, overwrite: true);
                            moved = true;
                            break;
                        }
                        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                        {
                            if (attempt == 4)
                            {
                                Diagnostic = $"Skipped updating D3D12 pipeline library while another reader held the file: {ex.Message}";
                                Logger.Warning(Diagnostic);
                                try { if (File.Exists(temporary)) File.Delete(temporary); }
                                catch { /* Best-effort cleanup of temp file. */ }
                                break;
                            }
                            Thread.Sleep(5);
                        }
                    }
                    if (moved) _dirty = false;
                }
                catch
                {
                    try { if (File.Exists(temporary)) File.Delete(temporary); }
                    catch { /* Best-effort cleanup of temp file. */ }
                    throw;
                }
            }
        }

        private void Write(FileStream stream, long length)
        {
            Span<byte> header = stackalloc byte[HeaderSize];
            header.Clear();
            "ASPSO001"u8.CopyTo(header[32..]);
            _identity.WriteTo(header[40..]);
            BinaryPrimitives.WriteInt32LittleEndian(header[72..], _keys.Count);
            BinaryPrimitives.WriteInt64LittleEndian(header[80..], length);
            stream.Write(header);
            Span<byte> digest = stackalloc byte[ShaderContentDigest.ByteSize];
            foreach (var key in _keys)
            {
                key.WriteTo(digest);
                stream.Write(digest);
            }

            byte* serialized = (byte*)NativeMemory.Alloc(checked((nuint)length));
            try
            {
                Check(((delegate* unmanaged[Stdcall]<nint, byte*, nuint, int>)V(_library)[12])
                    (_library, serialized, checked((nuint)length)), "SerializePipelineLibrary");
                long remaining = length;
                long written = 0;
                while (remaining > 0)
                {
                    int chunk = (int)Math.Min(remaining, int.MaxValue);
                    stream.Write(new ReadOnlySpan<byte>(serialized + written, chunk));
                    written += chunk;
                    remaining -= chunk;
                }
            }
            finally
            {
                NativeMemory.Free(serialized);
            }

            stream.Flush();
            stream.Position = digest.Length;
            SHA256.HashData(stream, digest);
            stream.Position = 0;
            stream.Write(digest);
            stream.Flush(flushToDisk: true);
        }

        private void ReleaseNative()
        {
            Release(_library);
            _library = 0;
            if (_blob != null)
            {
                NativeMemory.Free(_blob);
                _blob = null;
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                ReleaseNative();
                _lease?.Dispose();
            }
        }
    }
}
