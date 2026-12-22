#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio.Avalonia.Services;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Avalonia.Services.Preview.Pipeline
{
    public readonly record struct SharedPreviewDeviceKey(
        ShaderPreviewBackendKind? PreferredBackend = null,
        long? AdapterLuid = null,
        bool SingleThreaded = false)
    {
        public static SharedPreviewDeviceKey Default => new(null, null, false);
    }

    public sealed class SharedPreviewDevicePool : IDisposable
    {
        private sealed class PooledDeviceEntry
        {
            public PooledDeviceEntry(long instanceId, SharedPreviewDeviceKey key, IShaderPreviewDevice device)
            {
                InstanceId = instanceId;
                Key = key;
                Device = device;
            }

            public long InstanceId { get; }
            public SharedPreviewDeviceKey Key { get; }
            public IShaderPreviewDevice Device { get; }
        }

        private readonly object _poolLock = new();
        private readonly Dictionary<SharedPreviewDeviceKey, Stack<PooledDeviceEntry>> _idleDevices = new();
        private readonly Func<SharedPreviewDeviceKey, IShaderPreviewDevice> _deviceFactory;
        private readonly Func<bool> _isAvailableProbe;
        private readonly Func<ShaderPreviewBackendKind?> _preferredBackendProbe;
        private readonly Func<string?> _preferredBackendNameProbe;

        private long _nextDeviceInstanceId;
        private long _deviceCreationCount;
        private long _leaseAcquireCount;
        private long _leaseReuseCount;
        private long _deviceDiscardCount;
        private int _activeLeaseCount;
        private int _disposed;

        public SharedPreviewDevicePool()
            : this(
                CreateDefaultDevice,
                static () => ShaderPreviewRendererFactory.Default.IsAvailable,
                static () => ShaderPreviewRendererFactory.Default.PreferredBackend,
                static () => ShaderPreviewRendererFactory.Default.PreferredBackendName)
        {
        }

        internal SharedPreviewDevicePool(Func<IShaderPreviewDevice> deviceFactory)
            : this(
                _ => deviceFactory(),
                static () => true,
                static () => null,
                static () => null)
        {
            ArgumentNullException.ThrowIfNull(deviceFactory);
        }

        internal SharedPreviewDevicePool(
            Func<SharedPreviewDeviceKey, IShaderPreviewDevice> deviceFactory,
            Func<bool>? isAvailableProbe = null,
            Func<ShaderPreviewBackendKind?>? preferredBackendProbe = null,
            Func<string?>? preferredBackendNameProbe = null)
        {
            _deviceFactory = deviceFactory ?? throw new ArgumentNullException(nameof(deviceFactory));
            _isAvailableProbe = isAvailableProbe ?? (static () => true);
            _preferredBackendProbe = preferredBackendProbe ?? (static () => null);
            _preferredBackendNameProbe = preferredBackendNameProbe ?? (static () => null);
        }

        public long DeviceCreationCount => Interlocked.Read(ref _deviceCreationCount);
        public long LeaseAcquireCount => Interlocked.Read(ref _leaseAcquireCount);
        public long LeaseReuseCount => Interlocked.Read(ref _leaseReuseCount);
        public long DeviceDiscardCount => Interlocked.Read(ref _deviceDiscardCount);
        public int ActiveLeaseCount => Volatile.Read(ref _activeLeaseCount);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        public int PooledDeviceCount
        {
            get
            {
                lock (_poolLock)
                {
                    int total = 0;
                    foreach (var stack in _idleDevices.Values)
                    {
                        total += stack.Count;
                    }

                    return total;
                }
            }
        }

        internal bool IsAvailable => !IsDisposed && _isAvailableProbe();
        internal ShaderPreviewBackendKind? PreferredBackend => _preferredBackendProbe();
        internal string? PreferredBackendName => _preferredBackendNameProbe();

        public SharedPreviewDeviceLease AcquireLease(SharedPreviewDeviceKey key = default)
        {
            ObjectDisposedException.ThrowIf(IsDisposed, this);

            PooledDeviceEntry? reused = null;
            lock (_poolLock)
            {
                ObjectDisposedException.ThrowIf(IsDisposed, this);
                if (_idleDevices.TryGetValue(key, out var stack) && stack.Count > 0)
                {
                    reused = stack.Pop();
                }
            }

            if (reused != null)
            {
                Interlocked.Increment(ref _leaseAcquireCount);
                Interlocked.Increment(ref _leaseReuseCount);
                Interlocked.Increment(ref _activeLeaseCount);
                return new SharedPreviewDeviceLease(this, reused.InstanceId, reused.Key, reused.Device);
            }

            var createdDevice = _deviceFactory(key)
                ?? throw new InvalidOperationException("SharedPreviewDevicePool device factory returned null.");
            var instanceId = Interlocked.Increment(ref _nextDeviceInstanceId);
            Interlocked.Increment(ref _deviceCreationCount);
            Interlocked.Increment(ref _leaseAcquireCount);
            Interlocked.Increment(ref _activeLeaseCount);

            return new SharedPreviewDeviceLease(this, instanceId, key, createdDevice);
        }

        internal IShaderPreviewRendererFactory CreateRendererFactory(SharedPreviewDeviceKey defaultKey = default) =>
            new PooledShaderPreviewRendererFactory(this, defaultKey);

        public void InvalidateAll()
        {
            List<PooledDeviceEntry> toDispose;
            lock (_poolLock)
            {
                toDispose = DrainAllIdleLocked();
            }

            for (int i = 0; i < toDispose.Count; i++)
            {
                Interlocked.Increment(ref _deviceDiscardCount);
                DisposeDeviceSafely(toDispose[i].Device);
            }
        }

        public void InvalidateBackend(ShaderPreviewBackendKind backendKind)
        {
            var toDispose = new List<PooledDeviceEntry>();
            lock (_poolLock)
            {
                var remainingKeys = new List<SharedPreviewDeviceKey>();
                foreach (var kvp in _idleDevices)
                {
                    var retained = new Stack<PooledDeviceEntry>();
                    while (kvp.Value.Count > 0)
                    {
                        var entry = kvp.Value.Pop();
                        if (entry.Device.BackendKind == backendKind)
                        {
                            toDispose.Add(entry);
                        }
                        else
                        {
                            retained.Push(entry);
                        }
                    }

                    while (retained.Count > 0)
                    {
                        kvp.Value.Push(retained.Pop());
                    }

                    if (kvp.Value.Count == 0)
                    {
                        remainingKeys.Add(kvp.Key);
                    }
                }

                for (int i = 0; i < remainingKeys.Count; i++)
                {
                    _idleDevices.Remove(remainingKeys[i]);
                }
            }

            for (int i = 0; i < toDispose.Count; i++)
            {
                Interlocked.Increment(ref _deviceDiscardCount);
                DisposeDeviceSafely(toDispose[i].Device);
            }
        }

        internal void ReturnOrDiscard(
            long instanceId,
            SharedPreviewDeviceKey key,
            IShaderPreviewDevice device,
            bool faulted)
        {
            Interlocked.Decrement(ref _activeLeaseCount);

            if (faulted || IsDisposed)
            {
                Interlocked.Increment(ref _deviceDiscardCount);
                DisposeDeviceSafely(device);
                return;
            }

            bool disposeNow = false;
            lock (_poolLock)
            {
                if (IsDisposed)
                {
                    disposeNow = true;
                }
                else
                {
                    if (!_idleDevices.TryGetValue(key, out var stack))
                    {
                        stack = new Stack<PooledDeviceEntry>();
                        _idleDevices[key] = stack;
                    }

                    stack.Push(new PooledDeviceEntry(instanceId, key, device));
                }
            }

            if (disposeNow)
            {
                Interlocked.Increment(ref _deviceDiscardCount);
                DisposeDeviceSafely(device);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            List<PooledDeviceEntry> toDispose;
            lock (_poolLock)
            {
                toDispose = DrainAllIdleLocked();
            }

            for (int i = 0; i < toDispose.Count; i++)
            {
                DisposeDeviceSafely(toDispose[i].Device);
            }
        }

        private List<PooledDeviceEntry> DrainAllIdleLocked()
        {
            var result = new List<PooledDeviceEntry>();
            foreach (var stack in _idleDevices.Values)
            {
                while (stack.Count > 0)
                {
                    result.Add(stack.Pop());
                }
            }

            _idleDevices.Clear();
            return result;
        }

        private static IShaderPreviewDevice CreateDefaultDevice(SharedPreviewDeviceKey key)
        {
            if (key.PreferredBackend == ShaderPreviewBackendKind.Vulkan)
            {
                var requested = Environment.GetEnvironmentVariable(ShaderPreviewRendererFactory.BackendOverrideEnvVar)?.Trim();
                var backend = ShaderPreviewRendererFactory.GetRegisteredBackends()
                    .SingleOrDefault(b => b.Kind == ShaderPreviewBackendKind.Vulkan);
                if (backend == null)
                {
                    throw new PlatformNotSupportedException("Native SPIR-V requires an available Vulkan device.");
                }

                var support = backend.Probe();
                if (support == ShaderPreviewBackendSupport.Unavailable)
                {
                    throw new PlatformNotSupportedException("Native SPIR-V requires an available Vulkan device.");
                }

                if (string.IsNullOrEmpty(requested) && support == ShaderPreviewBackendSupport.Software)
                {
                    throw new PlatformNotSupportedException("Native SPIR-V requires a Vulkan GPU or an explicit Vulkan selection for software rendering.");
                }

                return backend.CreateDevice();
            }

            if (key.PreferredBackend.HasValue)
            {
                var explicitBackend = ShaderPreviewRendererFactory.GetRegisteredBackends()
                    .FirstOrDefault(b => b.Kind == key.PreferredBackend.Value);
                if (explicitBackend != null)
                {
                    if (key.PreferredBackend.Value == ShaderPreviewBackendKind.Direct3D11
                        && (key.AdapterLuid.HasValue || key.SingleThreaded))
                    {
                        return new D3D11PreviewDevice(key.AdapterLuid, key.SingleThreaded);
                    }

                    return explicitBackend.CreateDevice();
                }
            }

            return ShaderPreviewRendererFactory.Default.CreateDevice(key.AdapterLuid, key.SingleThreaded);
        }

        private static void DisposeDeviceSafely(IShaderPreviewDevice device)
        {
            try
            {
                device.Dispose();
            }
            catch
            {
            }
        }

        private sealed class PooledShaderPreviewRendererFactory : IShaderPreviewRendererFactory
        {
            private readonly SharedPreviewDevicePool _pool;
            private readonly SharedPreviewDeviceKey _defaultKey;

            public PooledShaderPreviewRendererFactory(SharedPreviewDevicePool pool, SharedPreviewDeviceKey defaultKey)
            {
                _pool = pool;
                _defaultKey = defaultKey;
            }

            public bool IsAvailable => _pool.IsAvailable;
            public ShaderPreviewBackendKind? PreferredBackend => _pool.PreferredBackend;
            public string? PreferredBackendName => _pool.PreferredBackendName;

            public IShaderPreviewRenderer Create(ShaderPreviewScene scene)
            {
                ArgumentNullException.ThrowIfNull(scene);

                if (scene.HdrpLitPreview is { } hdrpPreview)
                {
                    var hdrpLease = _pool.AcquireLease(_defaultKey);
                    try
                    {
                        return new HdrpLitPreviewRenderer(hdrpPreview, hdrpLease.Device);
                    }
                    catch
                    {
                        hdrpLease.Dispose();
                        throw;
                    }
                }

                bool hasSpirV = scene.Operations
                    .OfType<ShaderPreviewProgramOperation>()
                    .SelectMany(static operation => operation.Stages)
                    .Any(static stage => stage.Bytecode.AsSpan().StartsWith("\x03\x02#\x07"u8));

                var leaseKey = _defaultKey;
                if (hasSpirV)
                {
                    if (_defaultKey.PreferredBackend.HasValue
                        && _defaultKey.PreferredBackend.Value != ShaderPreviewBackendKind.Vulkan)
                    {
                        throw new NotSupportedException(
                            $"Native SPIR-V conflicts with explicitly configured backend '{_defaultKey.PreferredBackend.Value}'.");
                    }

                    var requested = Environment.GetEnvironmentVariable(ShaderPreviewRendererFactory.BackendOverrideEnvVar)?.Trim();
                    if (!string.IsNullOrEmpty(requested)
                        && ParseBackendOverride(requested) != ShaderPreviewBackendKind.Vulkan)
                    {
                        throw new NotSupportedException(
                            $"Native SPIR-V conflicts with {ShaderPreviewRendererFactory.BackendOverrideEnvVar}={requested}.");
                    }

                    leaseKey = _defaultKey with { PreferredBackend = ShaderPreviewBackendKind.Vulkan };
                }

                var lease = _pool.AcquireLease(leaseKey);
                try
                {
                    return new ShaderPreviewRenderer(scene, lease.Device);
                }
                catch
                {
                    lease.Dispose();
                    throw;
                }
            }

            private static ShaderPreviewBackendKind? ParseBackendOverride(string value)
            {
                if (string.IsNullOrWhiteSpace(value))
                {
                    return null;
                }

                if (value.Equals("d3d11", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("direct3d11", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("dx11", StringComparison.OrdinalIgnoreCase))
                {
                    return ShaderPreviewBackendKind.Direct3D11;
                }

                if (value.Equals("opengl", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("gl", StringComparison.OrdinalIgnoreCase))
                {
                    return ShaderPreviewBackendKind.OpenGL;
                }

                if (value.Equals("vulkan", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("vk", StringComparison.OrdinalIgnoreCase))
                {
                    return ShaderPreviewBackendKind.Vulkan;
                }

                if (value.Equals("d3d12", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("direct3d12", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("dx12", StringComparison.OrdinalIgnoreCase))
                {
                    return ShaderPreviewBackendKind.Direct3D12;
                }

                if (value.Equals("metal", StringComparison.OrdinalIgnoreCase)
                    || value.Equals("mtl", StringComparison.OrdinalIgnoreCase))
                {
                    return ShaderPreviewBackendKind.Metal;
                }

                return null;
            }
        }
    }

    public sealed class SharedPreviewDeviceLease : IDisposable
    {
        private readonly SharedPreviewDevicePool _pool;
        private readonly IShaderPreviewDevice _underlyingDevice;
        private readonly LeasedShaderPreviewDeviceProxy _proxy;
        private int _faulted;
        private int _disposed;
        private string? _faultReason;

        internal SharedPreviewDeviceLease(
            SharedPreviewDevicePool pool,
            long deviceInstanceId,
            SharedPreviewDeviceKey key,
            IShaderPreviewDevice underlyingDevice)
        {
            _pool = pool ?? throw new ArgumentNullException(nameof(pool));
            DeviceInstanceId = deviceInstanceId;
            Key = key;
            _underlyingDevice = underlyingDevice ?? throw new ArgumentNullException(nameof(underlyingDevice));
            _proxy = new LeasedShaderPreviewDeviceProxy(this, underlyingDevice);
        }

        public long DeviceInstanceId { get; }
        public SharedPreviewDeviceKey Key { get; }
        public ShaderPreviewBackendKind BackendKind => _underlyingDevice.BackendKind;
        public string BackendName => _underlyingDevice.BackendName;
        public bool IsFaulted => Volatile.Read(ref _faulted) != 0;
        public string? FaultReason => Volatile.Read(ref _faultReason);
        public bool IsDisposed => Volatile.Read(ref _disposed) != 0;

        internal IShaderPreviewDevice Device => _proxy;
        internal IShaderPreviewDevice UnderlyingDevice => _underlyingDevice;

        public void MarkDeviceLost(string? reason = null)
        {
            Volatile.Write(ref _faulted, 1);
            if (!string.IsNullOrWhiteSpace(reason))
            {
                Volatile.Write(ref _faultReason, reason);
            }
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            bool faulted = IsFaulted;
            if (!faulted)
            {
                try
                {
                    _proxy.ReleaseTrackedResources();
                }
                catch (Exception ex)
                {
                    MarkDeviceLost(ex.Message);
                    faulted = true;
                }
            }

            _pool.ReturnOrDiscard(DeviceInstanceId, Key, _underlyingDevice, faulted);
        }

        internal static bool IsDeviceLostException(Exception ex)
        {
            if (ex is COMException comEx)
            {
                // DXGI_ERROR_DEVICE_REMOVED (0x887A0005), DXGI_ERROR_DEVICE_HUNG (0x887A0006),
                // DXGI_ERROR_DEVICE_RESET (0x887A0007), DXGI_ERROR_DRIVER_INTERNAL_ERROR (0x887A0020)
                int hr = comEx.ErrorCode;
                if (hr is unchecked((int)0x887A0005)
                    or unchecked((int)0x887A0006)
                    or unchecked((int)0x887A0007)
                    or unchecked((int)0x887A0020))
                {
                    return true;
                }
            }

            var message = ex.Message;
            return !string.IsNullOrEmpty(message)
                && (message.Contains("DEVICE_LOST", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("device lost", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("device removed", StringComparison.OrdinalIgnoreCase)
                    || message.Contains("device reset", StringComparison.OrdinalIgnoreCase));
        }

        private sealed class LeasedShaderPreviewDeviceProxy : IShaderPreviewDevice
        {
            private readonly object _trackLock = new();
            private readonly SharedPreviewDeviceLease _lease;
            private readonly IShaderPreviewDevice _inner;
            private readonly HashSet<GpuBufferHandle> _buffers = new();
            private readonly HashSet<GpuComputeBufferHandle> _computeBuffers = new();
            private readonly HashSet<GpuAppendBufferHandle> _appendBuffers = new();
            private readonly HashSet<GpuIndirectBufferHandle> _indirectBuffers = new();
            private readonly HashSet<GpuTextureHandle> _textures = new();
            private readonly HashSet<GpuSamplerHandle> _samplers = new();
            private readonly HashSet<GpuGraphicsPipelineHandle> _graphicsPipelines = new();
            private readonly HashSet<GpuComputePipelineHandle> _computePipelines = new();

            public LeasedShaderPreviewDeviceProxy(SharedPreviewDeviceLease lease, IShaderPreviewDevice inner)
            {
                _lease = lease;
                _inner = inner;
            }

            public string BackendName => _inner.BackendName;
            public ShaderPreviewBackendKind BackendKind => _inner.BackendKind;
            public PreviewDeviceCapabilities Capabilities => _inner.Capabilities;

            public IDisposable EnterContextScope()
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return _inner.EnterContextScope();
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuBufferHandle CreateBuffer(
                ReadOnlySpan<byte> initialData,
                PreviewBufferKind kind,
                bool mutable = false,
                int structureStride = 0)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateBuffer(initialData, kind, mutable, structureStride);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _buffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuBufferHandle CreateGpuWritableConstantBuffer(int byteSize)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateGpuWritableConstantBuffer(byteSize);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _buffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.UpdateBuffer(buffer, data);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyBuffer(GpuBufferHandle buffer)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (buffer.IsValid)
                {
                    lock (_trackLock)
                    {
                        _buffers.Remove(buffer);
                    }
                }

                try
                {
                    _inner.DestroyBuffer(buffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public nint MapDynamicBuffer(GpuBufferHandle buffer, bool noOverwrite = false)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return _inner.MapDynamicBuffer(buffer, noOverwrite);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void UnmapDynamicBuffer(GpuBufferHandle buffer)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.UnmapDynamicBuffer(buffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateComputeBuffer(elementCount, elementStride);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _computeBuffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyComputeBuffer(GpuComputeBufferHandle buffer)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (buffer.IsValid)
                {
                    lock (_trackLock)
                    {
                        _computeBuffers.Remove(buffer);
                    }
                }

                try
                {
                    _inner.DestroyComputeBuffer(buffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateAppendBuffer(capacity, elementStride);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _appendBuffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyAppendBuffer(GpuAppendBufferHandle buffer)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (buffer.IsValid)
                {
                    lock (_trackLock)
                    {
                        _appendBuffers.Remove(buffer);
                    }
                }

                try
                {
                    _inner.DestroyAppendBuffer(buffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateIndirectArgumentsBuffer(drawCount);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _indirectBuffers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.UpdateIndirectArgumentsBuffer(argsBuffer, data);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyIndirectArgumentsBuffer(GpuIndirectBufferHandle handle)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (handle.IsValid)
                {
                    lock (_trackLock)
                    {
                        _indirectBuffers.Remove(handle);
                    }
                }

                try
                {
                    _inner.DestroyIndirectArgumentsBuffer(handle);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuTextureHandle CreateTexture(
                PreviewTextureDesc desc,
                ReadOnlySpan<byte> initialData = default,
                ReadOnlySpan<PreviewTextureSubresource> subresources = default)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateTexture(desc, initialData, subresources);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _textures.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.UpdateTexture2D(texture, pixels, rowPitch, arraySlice, mipLevel);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void GenerateTextureMips(GpuTextureHandle texture)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.GenerateTextureMips(texture);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyTexture(GpuTextureHandle texture)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (texture.IsValid)
                {
                    lock (_trackLock)
                    {
                        _textures.Remove(texture);
                    }
                }

                try
                {
                    _inner.DestroyTexture(texture);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateSampler(desc);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _samplers.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroySampler(GpuSamplerHandle sampler)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (sampler.IsValid)
                {
                    lock (_trackLock)
                    {
                        _samplers.Remove(sampler);
                    }
                }

                try
                {
                    _inner.DestroySampler(sampler);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateGraphicsPipeline(desc);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _graphicsPipelines.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyGraphicsPipeline(GpuGraphicsPipelineHandle pipeline)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (pipeline.IsValid)
                {
                    lock (_trackLock)
                    {
                        _graphicsPipelines.Remove(pipeline);
                    }
                }

                try
                {
                    _inner.DestroyGraphicsPipeline(pipeline);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    var handle = _inner.CreateComputePipeline(desc);
                    if (handle.IsValid)
                    {
                        lock (_trackLock)
                        {
                            _computePipelines.Add(handle);
                        }
                    }

                    return handle;
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void DestroyComputePipeline(GpuComputePipelineHandle pipeline)
            {
                if (_lease.IsDisposed)
                {
                    return;
                }

                if (pipeline.IsValid)
                {
                    lock (_trackLock)
                    {
                        _computePipelines.Remove(pipeline);
                    }
                }

                try
                {
                    _inner.DestroyComputePipeline(pipeline);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void ClearBindings() => Forward(() => _inner.ClearBindings());
            public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) =>
                Forward(() => _inner.ClearFrame(colorTarget, depthTarget, size, showBackgroundPattern, background, depthValue));
            public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) =>
                Forward(() => _inner.ClearColor(colorTarget, color));
            public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color, int arraySlice, int mipLevel = 0) =>
                Forward(() => _inner.ClearColor(colorTarget, color, arraySlice, mipLevel));
            public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) =>
                Forward(() => _inner.ClearDepth(depthTarget, value, clearStencil));
            public void ClearComputeOutput(GpuComputeBufferHandle buffer) =>
                Forward(() => _inner.ClearComputeOutput(buffer));
            public void ClearComputeOutput(GpuTextureHandle texture) =>
                Forward(() => _inner.ClearComputeOutput(texture));

            public nint GetTextureSharedHandle(GpuTextureHandle handle) =>
                Forward(() => _inner.GetTextureSharedHandle(handle));
            public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100) =>
                Forward(() => _inner.AcquireSharedTexture(handle, timeoutMs));
            public void ReleaseSharedTexture(GpuTextureHandle handle) =>
                Forward(() => _inner.ReleaseSharedTexture(handle));
            public bool TryExportTextureZeroCopy(GpuTextureHandle handle, out PreviewZeroCopyExportInfo exportInfo)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return _inner.TryExportTextureZeroCopy(handle, out exportInfo);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void PrepareSharedTextureForPresent(GpuTextureHandle handle) =>
                Forward(() => _inner.PrepareSharedTextureForPresent(handle));
            public void CompleteSharedTexturePresent(GpuTextureHandle handle) =>
                Forward(() => _inner.CompleteSharedTexturePresent(handle));
            public void CompleteSharedTexturePresent(GpuTextureHandle handle, bool consumerSignaledExternalSemaphore) =>
                Forward(() => _inner.CompleteSharedTexturePresent(handle, consumerSignaledExternalSemaphore));
            public void FlushSharedTextureForFenceConsumer(GpuTextureHandle handle) =>
                Forward(() => _inner.FlushSharedTextureForFenceConsumer(handle));
            public void Flush() => Forward(() => _inner.Flush());

            public void SetRenderPass(PreviewRenderPassDesc pass) =>
                Forward(() => _inner.SetRenderPass(pass));
            public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) =>
                Forward(() => _inner.SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology));
            public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology, int indexByteOffset) =>
                Forward(() => _inner.SetGeometry(vertexBuffer, indexBuffer, vertexStride, topology, indexByteOffset));
            public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SetVertexStreams(streams, indexBuffer);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void SetVertexStreams(ReadOnlySpan<GpuVertexStreamBinding> streams, GpuBufferHandle indexBuffer, int indexByteOffset)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SetVertexStreams(streams, indexBuffer, indexByteOffset);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void SetTopology(PreviewPrimitiveTopology topology) =>
                Forward(() => _inner.SetTopology(topology));
            public void BindComputePipeline(GpuComputePipelineHandle pipeline) =>
                Forward(() => _inner.BindComputePipeline(pipeline));

            public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
                Forward(() => _inner.SetConstantBuffer(stage, slot, buffer));
            public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize) =>
                Forward(() => _inner.SetConstantBufferRange(stage, slot, buffer, byteOffset, byteSize));
            public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) =>
                Forward(() => _inner.SetTexture(stage, slot, texture));
            public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel) =>
                Forward(() => _inner.SetTextureMip(stage, slot, texture, mipLevel));
            public void SetTextures(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuTextureHandle> textures)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SetTextures(stage, startSlot, textures);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) =>
                Forward(() => _inner.SetSampler(stage, slot, sampler));
            public void SetSamplers(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuSamplerHandle> samplers)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SetSamplers(stage, startSlot, samplers);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }
            public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
                Forward(() => _inner.SetStructuredBuffer(stage, slot, buffer));
            public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) =>
                Forward(() => _inner.SetStructuredBuffer(stage, slot, buffer));
            public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) =>
                Forward(() => _inner.SetStructuredBuffer(stage, slot, buffer));
            public void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer) =>
                Forward(() => _inner.SetIndirectArgumentsBuffer(stage, slot, argsBuffer));
            public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) =>
                Forward(() => _inner.SetComputeOutput(slot, buffer));
            public void SetComputeOutput(int slot, GpuTextureHandle texture) =>
                Forward(() => _inner.SetComputeOutput(slot, texture));
            public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel) =>
                Forward(() => _inner.SetComputeOutputMip(slot, texture, mipLevel));
            public void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer) =>
                Forward(() => _inner.SetComputeOutputIndirect(slot, argsBuffer));
            public void SetComputeOutputWithCounter(int slot, GpuComputeBufferHandle buffer, int initialCounterValue = -1) =>
                Forward(() => _inner.SetComputeOutputWithCounter(slot, buffer, initialCounterValue));
            public void SetComputeOutputAppend(int slot, GpuAppendBufferHandle buffer, int initialCounterValue = -1) =>
                Forward(() => _inner.SetComputeOutputAppend(slot, buffer, initialCounterValue));

            public void DrawIndexed(int indexCount, int startIndex = 0) =>
                Forward(() => _inner.DrawIndexed(indexCount, startIndex));
            public void DrawIndexedInstanced(int indexCount, int instanceCount, int startIndex = 0, int baseVertex = 0, int startInstance = 0) =>
                Forward(() => _inner.DrawIndexedInstanced(indexCount, instanceCount, startIndex, baseVertex, startInstance));
            public void MultiDrawIndexedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount) =>
                Forward(() => _inner.MultiDrawIndexedIndirect(argsBuffer, byteOffset, drawCount));
            public void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset) =>
                Forward(() => _inner.DrawIndexedInstancedIndirect(argsBuffer, byteOffset));
            public void DrawVertices(int vertexCount) =>
                Forward(() => _inner.DrawVertices(vertexCount));
            public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) =>
                Forward(() => _inner.DrawAppendPoints(appendBuffer));
            public void MultiDrawIndexedIndirectCount(GpuIndirectBufferHandle argsBuffer, int byteOffset, GpuComputeBufferHandle counter, int counterOffset, int maxDrawCount) =>
                Forward(() => _inner.MultiDrawIndexedIndirectCount(argsBuffer, byteOffset, counter, counterOffset, maxDrawCount));
            public void DrawIndexedIndirectParallel(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount, int workers) =>
                Forward(() => _inner.DrawIndexedIndirectParallel(argsBuffer, byteOffset, drawCount, workers));
            public void DispatchAsync(uint groupsX, uint groupsY, uint groupsZ) =>
                Forward(() => _inner.DispatchAsync(groupsX, groupsY, groupsZ));
            public void WaitForCompute() =>
                Forward(() => _inner.WaitForCompute());
            public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) =>
                Forward(() => _inner.Dispatch(groupsX, groupsY, groupsZ));
            public void DispatchIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset = 0) =>
                Forward(() => _inner.DispatchIndirect(argsBuffer, byteOffset));
            public void CopyStructureCount(GpuAppendBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
                Forward(() => _inner.CopyStructureCount(source, destination, destinationByteOffset));
            public void CopyStructureCount(GpuComputeBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
                Forward(() => _inner.CopyStructureCount(source, destination, destinationByteOffset));
            public void SubmitPipelineBarriers(ReadOnlySpan<GpuBarrierTransition> transitions)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.SubmitPipelineBarriers(transitions);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) =>
                Forward(() => _inner.CopyColor(source, destination, resolveMultisample));
            public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) =>
                Forward(() => _inner.CopySubresource(source, sourceMip, sourceSlice, destination, destinationMip, destinationSlice));
            public void CopyBufferRegion(GpuComputeBufferHandle srcBuffer, int srcByteOffset, GpuBufferHandle dstBuffer, int dstByteOffset, int byteCount) =>
                Forward(() => _inner.CopyBufferRegion(srcBuffer, srcByteOffset, dstBuffer, dstByteOffset, byteCount));

            public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) =>
                Forward(() => _inner.RequireMultisampling(format, sampleCount));
            public void RequireVertexRenderTargetArrayIndex() =>
                Forward(() => _inner.RequireVertexRenderTargetArrayIndex());

            private void Forward(Action action)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    action();
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            private T Forward<T>(Func<T> action)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return action();
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    return _inner.ReadPixels(source, width, height, format);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void ReadPixelsInto(GpuTextureHandle source, int width, int height, PreviewTextureFormat format, Span<byte> destination)
            {
                ThrowIfLeaseDisposed();
                try
                {
                    _inner.ReadPixelsInto(source, width, height, format, destination);
                }
                catch (Exception ex)
                {
                    ObserveException(ex);
                    throw;
                }
            }

            public void Dispose()
            {
                _lease.Dispose();
            }

            internal void ReleaseTrackedResources()
            {
                GpuGraphicsPipelineHandle[] pipelines;
                GpuComputePipelineHandle[] computePipelines;
                GpuSamplerHandle[] samplers;
                GpuTextureHandle[] textures;
                GpuIndirectBufferHandle[] indirects;
                GpuAppendBufferHandle[] appendBuffers;
                GpuComputeBufferHandle[] computes;
                GpuBufferHandle[] buffers;

                lock (_trackLock)
                {
                    pipelines = _graphicsPipelines.Count > 0 ? _graphicsPipelines.ToArray() : Array.Empty<GpuGraphicsPipelineHandle>();
                    computePipelines = _computePipelines.Count > 0 ? _computePipelines.ToArray() : Array.Empty<GpuComputePipelineHandle>();
                    samplers = _samplers.Count > 0 ? _samplers.ToArray() : Array.Empty<GpuSamplerHandle>();
                    textures = _textures.Count > 0 ? _textures.ToArray() : Array.Empty<GpuTextureHandle>();
                    indirects = _indirectBuffers.Count > 0 ? _indirectBuffers.ToArray() : Array.Empty<GpuIndirectBufferHandle>();
                    appendBuffers = _appendBuffers.Count > 0 ? _appendBuffers.ToArray() : Array.Empty<GpuAppendBufferHandle>();
                    computes = _computeBuffers.Count > 0 ? _computeBuffers.ToArray() : Array.Empty<GpuComputeBufferHandle>();
                    buffers = _buffers.Count > 0 ? _buffers.ToArray() : Array.Empty<GpuBufferHandle>();

                    _graphicsPipelines.Clear();
                    _computePipelines.Clear();
                    _samplers.Clear();
                    _textures.Clear();
                    _indirectBuffers.Clear();
                    _appendBuffers.Clear();
                    _computeBuffers.Clear();
                    _buffers.Clear();
                }

                using (_inner.EnterContextScope())
                {
                    _inner.ClearBindings();

                    for (int i = 0; i < pipelines.Length; i++)
                    {
                        _inner.DestroyGraphicsPipeline(pipelines[i]);
                    }

                    for (int i = 0; i < computePipelines.Length; i++)
                    {
                        _inner.DestroyComputePipeline(computePipelines[i]);
                    }

                    for (int i = 0; i < samplers.Length; i++)
                    {
                        _inner.DestroySampler(samplers[i]);
                    }

                    for (int i = 0; i < textures.Length; i++)
                    {
                        _inner.DestroyTexture(textures[i]);
                    }

                    for (int i = 0; i < indirects.Length; i++)
                    {
                        _inner.DestroyIndirectArgumentsBuffer(indirects[i]);
                    }

                    for (int i = 0; i < appendBuffers.Length; i++)
                    {
                        _inner.DestroyAppendBuffer(appendBuffers[i]);
                    }

                    for (int i = 0; i < computes.Length; i++)
                    {
                        _inner.DestroyComputeBuffer(computes[i]);
                    }

                    for (int i = 0; i < buffers.Length; i++)
                    {
                        _inner.DestroyBuffer(buffers[i]);
                    }
                }
            }

            private void ThrowIfLeaseDisposed()
            {
                ObjectDisposedException.ThrowIf(_lease.IsDisposed, _lease);
            }

            private void ObserveException(Exception ex)
            {
                if (IsDeviceLostException(ex))
                {
                    _lease.MarkDeviceLost(ex.Message);
                }
            }
        }
    }
}
