#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Composition;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Preview.Pipeline;
using AssetStudio.Editing;
using AssetStudio.Modding;
using AssetStudio.ProjectStorage;
using Xunit;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class AdaptiveMemoryAvaloniaIntegrationTests
{
    private const long MiB = 1024L * 1024L;
    private const long GiB = 1024L * 1024L * 1024L;

    private sealed class FakeTimeProvider : TimeProvider
    {
        private DateTimeOffset _utcNow;

        public FakeTimeProvider(DateTimeOffset? initialUtc = null)
        {
            _utcNow = initialUtc ?? new DateTimeOffset(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);
        }

        public override DateTimeOffset GetUtcNow() => _utcNow;

        public void Advance(TimeSpan delta)
        {
            if (delta < TimeSpan.Zero)
            {
                throw new ArgumentOutOfRangeException(nameof(delta), delta, "Time cannot move backward.");
            }

            _utcNow = _utcNow.Add(delta);
        }
    }

    private sealed class FakeSystemMemorySensor : ISystemMemorySensor
    {
        private readonly TimeProvider _timeProvider;

        public FakeSystemMemorySensor(TimeProvider timeProvider)
        {
            _timeProvider = timeProvider;
        }

        public long TotalPhysicalMemoryBytes { get; set; } = 32L * GiB;
        public long AvailablePhysicalMemoryBytes { get; set; } = 24L * GiB;
        public long EffectiveProcessMemoryLimitBytes { get; set; } = 32L * GiB;
        public double SystemMemoryLoadPercent { get; set; } = 25.0;
        public long ProcessWorkingSetBytes { get; set; } = 256L * MiB;
        public long OtherApplicationsMemoryBytes { get; set; } = 4L * GiB;
        public long? AvailableTempDiskBytes { get; set; } = 10L * GiB;

        public SystemMemoryTelemetry Capture(
            int activeProjectCount,
            int concurrentOperationCount,
            string? tempSpillDirectory = null)
        {
            return new SystemMemoryTelemetry(
                TotalPhysicalMemoryBytes: TotalPhysicalMemoryBytes,
                AvailablePhysicalMemoryBytes: AvailablePhysicalMemoryBytes,
                EffectiveProcessMemoryLimitBytes: EffectiveProcessMemoryLimitBytes,
                ContainerMemoryLimitBytes: null,
                ContainerMemoryUsageBytes: null,
                IsContainerLimitActive: false,
                SystemMemoryLoadPercent: SystemMemoryLoadPercent,
                ProcessWorkingSetBytes: ProcessWorkingSetBytes,
                OtherApplicationsMemoryBytes: OtherApplicationsMemoryBytes,
                AvailableTempDiskBytes: AvailableTempDiskBytes,
                GpuBudgetBytes: 8L * GiB,
                GpuUsageBytes: 512L * MiB,
                ActiveProjectCount: activeProjectCount,
                ConcurrentOperationCount: concurrentOperationCount,
                CapturedUtc: _timeProvider.GetUtcNow());
        }
    }

    private sealed class NoOpNotificationService : INotificationService
    {
        public void Show(string title, string message, NotificationSeverity severity = NotificationSeverity.Info)
        {
        }

        public Task ShowAsync(
            string title,
            string message,
            NotificationSeverity severity = NotificationSeverity.Info,
            CancellationToken cancellationToken = default) => Task.CompletedTask;

        public void PublishStatus(string statusText)
        {
        }
    }

    private sealed class FakeShaderPreviewReader : ShaderPreviewReader
    {
        private readonly long _estimatedMemoryBytes;
        private readonly Dictionary<string, NumericsVector4> _values = new();
        private readonly Dictionary<string, string> _textureDefaults = new();
        private readonly Dictionary<string, string> _dependencies = new();
        private readonly HashSet<string> _propertyKeywords = new();

        public FakeShaderPreviewReader(string name, long estimatedMemoryBytes = 4096)
        {
            Name = name;
            _estimatedMemoryBytes = estimatedMemoryBytes;
        }

        public override string Name { get; }
        public override IReadOnlyDictionary<string, NumericsVector4> Values => _values;
        public override IReadOnlyDictionary<string, string> TextureDefaults => _textureDefaults;
        public override IReadOnlyDictionary<string, string> Dependencies => _dependencies;
        public override IReadOnlySet<string> PropertyKeywords => _propertyKeywords;
        public override IReadOnlyList<ShaderPreviewSubShader> SubShaders => Array.Empty<ShaderPreviewSubShader>();
        public override long EstimatedMemoryBytes => _estimatedMemoryBytes;

        protected override IEnumerable<IReadOnlyList<string>> GetVariantKeywords(
            ShaderPreviewPassDefinition pass,
            ShaderPreviewProgramKind kind) => Array.Empty<IReadOnlyList<string>>();

        public override LegacyShaderPreviewPass PreparePass(
            ShaderPreviewSubShader subShader,
            ShaderPreviewPassDefinition pass,
            IReadOnlySet<string> enabledKeywords,
            IReadOnlyDictionary<string, NumericsVector4> values) =>
            throw new NotSupportedException("Synthetic cache test reader does not compile shader passes.");
    }

    private sealed class FakePooledGpuDevice : IShaderPreviewDevice
    {
        private int _nextId;
        private int _disposeCount;

        public string BackendName => "FakePooledD3D11";
        public ShaderPreviewBackendKind BackendKind => ShaderPreviewBackendKind.Direct3D11;
        public PreviewDeviceCapabilities Capabilities => new(
            SupportsCompute: true,
            SupportsAppendBuffer: true,
            SupportsVertexRenderTargetArrayIndex: true,
            SupportsClipControlZeroToOne: true,
            SupportsS3tc: true,
            SupportsRgtc: true,
            SupportsBptc: true,
            MaxMsaaSamples: 4,
            IsSoftwareRenderer: false);

        public int DisposeCount => Volatile.Read(ref _disposeCount);

        public IDisposable EnterContextScope() => NoOpScope.Instance;
        public GpuBufferHandle CreateBuffer(ReadOnlySpan<byte> initialData, PreviewBufferKind kind, bool mutable = false, int structureStride = 0) => new(Interlocked.Increment(ref _nextId));
        public void UpdateBuffer(GpuBufferHandle buffer, ReadOnlySpan<byte> data) { }
        public GpuComputeBufferHandle CreateComputeBuffer(int elementCount, int elementStride) => new(Interlocked.Increment(ref _nextId));
        public GpuAppendBufferHandle CreateAppendBuffer(int capacity, int elementStride) => new(Interlocked.Increment(ref _nextId));
        public GpuTextureHandle CreateTexture(PreviewTextureDesc desc, ReadOnlySpan<byte> initialData = default, ReadOnlySpan<PreviewTextureSubresource> subresources = default) => new(Interlocked.Increment(ref _nextId));
        public void UpdateTexture2D(GpuTextureHandle texture, ReadOnlySpan<byte> pixels, int rowPitch, int arraySlice = 0, int mipLevel = 0) { }
        public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc) => new(Interlocked.Increment(ref _nextId));
        public GpuGraphicsPipelineHandle CreateGraphicsPipeline(PreviewGraphicsPipelineDesc desc) => new(Interlocked.Increment(ref _nextId));
        public GpuComputePipelineHandle CreateComputePipeline(PreviewComputePipelineDesc desc) => new(Interlocked.Increment(ref _nextId));
        public void ClearBindings() { }
        public void ClearFrame(GpuTextureHandle colorTarget, GpuTextureHandle depthTarget, int size, bool showBackgroundPattern, float background = 0.18f, float depthValue = 1f) { }
        public void ClearColor(GpuTextureHandle colorTarget, NumericsVector4 color) { }
        public void ClearDepth(GpuTextureHandle depthTarget, float value, bool clearStencil = false) { }
        public void ClearComputeOutput(GpuComputeBufferHandle buffer) { }
        public void ClearComputeOutput(GpuTextureHandle texture) { }
        public void SetRenderPass(PreviewRenderPassDesc pass) { }
        public void SetGeometry(GpuBufferHandle vertexBuffer, GpuBufferHandle indexBuffer, int vertexStride, PreviewPrimitiveTopology topology) { }
        public void SetTopology(PreviewPrimitiveTopology topology) { }
        public void BindComputePipeline(GpuComputePipelineHandle pipeline) { }
        public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) { }
        public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) { }
        public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) { }
        public void SetComputeOutput(int slot, GpuTextureHandle texture) { }
        public void DrawIndexed(int indexCount, int startIndex = 0) { }
        public void DrawVertices(int vertexCount) { }
        public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer) { }
        public void Dispatch(uint groupsX, uint groupsY, uint groupsZ) { }
        public void CopyColor(GpuTextureHandle source, GpuTextureHandle destination, bool resolveMultisample) { }
        public void CopySubresource(GpuTextureHandle source, int sourceMip, int sourceSlice, GpuTextureHandle destination, int destinationMip, int destinationSlice) { }
        public void RequireMultisampling(PreviewTextureFormat format, int sampleCount) { }
        public void RequireVertexRenderTargetArrayIndex() { }
        public byte[] ReadPixels(GpuTextureHandle source, int width, int height, PreviewTextureFormat format) => new byte[width * height * 4];
        public void Dispose() => Interlocked.Increment(ref _disposeCount);

        private sealed class NoOpScope : IDisposable
        {
            public static readonly NoOpScope Instance = new();
            public void Dispose() { }
        }
    }

    [Fact]
    public void ApplicationCompositionRoot_ExposesAdaptiveMemoryAndTracksProjectSessionLifetime()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), $"as-adaptive-root-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempRoot);
        var createdDevices = new List<FakePooledGpuDevice>();
        var devicePool = new SharedPreviewDevicePool(() =>
        {
            var device = new FakePooledGpuDevice();
            createdDevices.Add(device);
            return device;
        });

        try
        {
            using var root = CreateIsolatedCompositionRoot(tempRoot, devicePool);
            Assert.NotNull(root.AdaptiveMemory);
            Assert.IsType<AdaptiveMemoryCoordinator>(root.AdaptiveMemory);
            Assert.Equal(0, root.AdaptiveMemory.ActiveProjectCount);

            var session1Dir = Path.Combine(tempRoot, "index-1");
            var session2Dir = Path.Combine(tempRoot, "index-2");
            var session1 = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
            {
                ProjectRootPath = tempRoot,
                IndexCacheDirectory = session1Dir
            });
            Assert.Equal(1, root.AdaptiveMemory.ActiveProjectCount);

            var session2 = root.CreateProjectSessionScope(new ProjectSessionScopeOptions
            {
                ProjectRootPath = tempRoot,
                IndexCacheDirectory = session2Dir
            });
            Assert.Equal(2, root.AdaptiveMemory.ActiveProjectCount);

            using (var lease = root.SharedPreviewDevicePool.AcquireLease())
            {
                var deviceKey = new ResourceAccountingKey("gpu-device", $"pool-{lease.DeviceInstanceId}");
                Assert.True(root.AdaptiveMemory.Ledger.IsPinned(deviceKey));
                Assert.Equal(1, root.AdaptiveMemory.Ledger.TrackedResourceCount);
            }

            Assert.Equal(1, root.AdaptiveMemory.Ledger.TrackedResourceCount);
            Assert.Equal(0, root.AdaptiveMemory.Ledger.GetPinCount(new ResourceAccountingKey("gpu-device", "pool-1")));

            session1.Dispose();
            Assert.Equal(1, root.AdaptiveMemory.ActiveProjectCount);

            session2.Dispose();
            Assert.Equal(0, root.AdaptiveMemory.ActiveProjectCount);
        }
        finally
        {
            devicePool.Dispose();
            try
            {
                if (Directory.Exists(tempRoot))
                {
                    Directory.Delete(tempRoot, recursive: true);
                }
            }
            catch
            {
            }
        }
    }

    [Fact]
    public void SharedPreviewDevicePool_TracksPinsWithoutDoubleCountingAndTrimsOnlyIdleUnreferencedDevices()
    {
        var ledger = new ConsolidatedMemoryLedger();
        var createdDevices = new List<FakePooledGpuDevice>();
        var pool = new SharedPreviewDevicePool(() =>
        {
            var device = new FakePooledGpuDevice();
            createdDevices.Add(device);
            return device;
        });

        try
        {
            pool.AttachMemoryLedger(ledger);

            var leaseA = pool.AcquireLease();
            var leaseB = pool.AcquireLease();
            Assert.Equal(2, createdDevices.Count);
            var keyA = new ResourceAccountingKey("gpu-device", $"pool-{leaseA.DeviceInstanceId}");
            var keyB = new ResourceAccountingKey("gpu-device", $"pool-{leaseB.DeviceInstanceId}");

            Assert.Equal(2, pool.ActiveLeaseCount);
            Assert.Equal(0, pool.PooledDeviceCount);
            Assert.Equal(2, ledger.TrackedResourceCount);
            Assert.True(ledger.IsPinned(keyA));
            Assert.True(ledger.IsPinned(keyB));
            Assert.Equal(0L, ledger.AvoidedDoubleCountBytes);

            leaseA.Dispose();
            Assert.Equal(1, pool.ActiveLeaseCount);
            Assert.Equal(1, pool.PooledDeviceCount);
            Assert.False(ledger.IsPinned(keyA));
            Assert.True(ledger.IsPinned(keyB));

            var trimResult = pool.TrimIdleUnreferencedResources(aggressive: true);
            Assert.Equal(1, trimResult.ItemsEvicted);
            Assert.Equal(1, createdDevices[0].DisposeCount);
            Assert.Equal(0, createdDevices[1].DisposeCount);
            Assert.Equal(0, pool.PooledDeviceCount);
            Assert.Equal(1, pool.ActiveLeaseCount);
            Assert.Equal(1, pool.DeviceDiscardCount);
            Assert.Equal(1, ledger.TrackedResourceCount);
            Assert.False(ledger.IsPinned(keyA));
            Assert.True(ledger.IsPinned(keyB));

            long activeDeviceId = leaseB.DeviceInstanceId;
            leaseB.Dispose();
            Assert.Equal(0, pool.ActiveLeaseCount);
            Assert.Equal(1, pool.PooledDeviceCount);
            Assert.False(ledger.IsPinned(keyB));
            Assert.Equal(1, ledger.TrackedResourceCount);

            using (var reusedLease = pool.AcquireLease())
            {
                Assert.Equal(activeDeviceId, reusedLease.DeviceInstanceId);
                Assert.Equal(2, createdDevices.Count);
                Assert.Equal(1, ledger.TrackedResourceCount);
                Assert.Equal(0L, ledger.AvoidedDoubleCountBytes);
                Assert.True(ledger.IsPinned(keyB));
            }

            Assert.False(ledger.IsPinned(keyB));
            Assert.Equal(1, ledger.TrackedResourceCount);

            pool.AttachMemoryLedger(null);
            Assert.Equal(0, ledger.TrackedResourceCount);

            pool.AttachMemoryLedger(ledger);
            Assert.Equal(1, ledger.TrackedResourceCount);
            Assert.False(ledger.IsPinned(keyB));

            pool.Dispose();
            Assert.Equal(1, createdDevices[1].DisposeCount);
            Assert.Equal(0, ledger.TrackedResourceCount);
        }
        finally
        {
            pool.Dispose();
        }
    }

    [Fact]
    public async Task AvaloniaAdaptiveMemoryBridge_TrimsShaderAndThumbnailCachesUnderPressureWithoutCorruptingInFlightDecodes()
    {
        var directShaderCache = new ShaderPreviewSceneCache();
        for (int i = 0; i < 4; i++)
        {
            directShaderCache.GetOrAddReader(
                new ShaderPreviewSceneCache.ReaderCacheKey($"direct-{i}.assets", i + 1),
                () => new FakeShaderPreviewReader($"DirectShader_{i}", estimatedMemoryBytes: 8192));
            directShaderCache.GetOrAddTexture(
                new ShaderPreviewSceneCache.TextureCacheKey($"direct-{i}.assets", i + 1, LinearColorSpace: false),
                () => CreateTinyTexture((byte)(i + 1)));
        }

        Assert.Throws<ArgumentOutOfRangeException>(() => directShaderCache.TrimToFraction(double.NaN));
        Assert.Equal(0L, directShaderCache.TrimToFraction(1.0));
        Assert.Equal(4, directShaderCache.ReaderCount);
        Assert.Equal(4, directShaderCache.TextureCount);

        long halfReclaimed = directShaderCache.TrimToFraction(0.5);
        Assert.True(halfReclaimed > 0);
        Assert.Equal(2, directShaderCache.ReaderCount);
        Assert.Equal(2, directShaderCache.TextureCount);
        Assert.False(directShaderCache.TryGetReader(new ShaderPreviewSceneCache.ReaderCacheKey("direct-0.assets", 1), out _));
        Assert.False(directShaderCache.TryGetReader(new ShaderPreviewSceneCache.ReaderCacheKey("direct-1.assets", 2), out _));
        Assert.True(directShaderCache.TryGetReader(new ShaderPreviewSceneCache.ReaderCacheKey("direct-2.assets", 3), out _));
        Assert.True(directShaderCache.TryGetReader(new ShaderPreviewSceneCache.ReaderCacheKey("direct-3.assets", 4), out _));

        long fullReclaimed = directShaderCache.TrimToFraction(0.0);
        Assert.True(fullReclaimed > 0);
        Assert.Equal(0, directShaderCache.ReaderCount);
        Assert.Equal(0, directShaderCache.TextureCount);
        Assert.Equal(0L, directShaderCache.TextureBytes);

        var directThumbs = new AssetGalleryThumbnailCache(maxEntries: 16);
        for (int i = 0; i < 6; i++)
        {
            directThumbs.Put($"t{i}", new AssetGalleryThumbnailResult(new byte[32], $"sub-{i}", null));
        }

        Assert.True(directThumbs.TryGet("t0", out _));
        Assert.Throws<ArgumentOutOfRangeException>(() => directThumbs.TrimToCount(-1));
        Assert.Equal(3, directThumbs.TrimToCount(3));
        Assert.Equal(3, directThumbs.Count);
        Assert.True(directThumbs.TryGet("t0", out _));
        Assert.True(directThumbs.TryGet("t5", out _));
        Assert.True(directThumbs.TryGet("t4", out _));
        Assert.False(directThumbs.TryGet("t1", out _));
        Assert.Equal(3, directThumbs.ClearAll());
        Assert.Equal(0, directThumbs.Count);

        var time = new FakeTimeProvider();
        var sensor = new FakeSystemMemorySensor(time) { SystemMemoryLoadPercent = 30.0 };
        var createdDevices = new List<FakePooledGpuDevice>();
        using var tracker = new MemoryBudgetTracker(new MemoryBudgetPolicy
        {
            MaxTotalMemoryBytes = 128L * MiB,
            MaxReadBufferPoolBytes = 32L * MiB,
            MaxDecompressionMemoryBytes = 64L * MiB,
            MaxPreviewMemoryBytes = 32L * MiB,
            MaxExportMemoryBytes = 32L * MiB
        });
        using var coordinator = new AdaptiveMemoryCoordinator(tracker, sensor, timeProvider: time);
        using var pool = new SharedPreviewDevicePool(() =>
        {
            var device = new FakePooledGpuDevice();
            createdDevices.Add(device);
            return device;
        });
        pool.AttachMemoryLedger(coordinator.Ledger);

        using var bridge = new AvaloniaAdaptiveMemoryBridge(coordinator, tracker, pool);
        var dedicatedCache = new ShaderPreviewSceneCache();
        var thumbnailCache = new AssetGalleryThumbnailCache(maxEntries: 32);

        using var dedicatedReg = coordinator.RegisterRecoveryParticipant(
            AvaloniaAdaptiveMemoryBridge.CreateShaderSceneCacheParticipant(
                "DedicatedShaderCache",
                dedicatedCache,
                clearSharedSegmentCacheOnFullClear: false));
        using var thumbReg = coordinator.RegisterRecoveryParticipant(thumbnailCache.CreateRecoveryParticipant());

        ShaderPreviewSceneCache.Shared.Clear(clearSharedSegmentCache: false);
        var idleLease = pool.AcquireLease();
        var activeLease = pool.AcquireLease();
        idleLease.Dispose();

        using var entered = new ManualResetEventSlim(false);
        using var release = new ManualResetEventSlim(false);
        var expectedInFlightTexture = CreateTinyTexture(99);
        int factoryCalls = 0;
        var inFlightKey = new ShaderPreviewSceneCache.TextureCacheKey($"inflight-{Guid.NewGuid():N}.assets", 777, LinearColorSpace: false);
        Task<ShaderPreviewTexture>? inFlightTask = null;

        try
        {
            using (var pooled = tracker.RentBuffer(8192, MemoryBudgetCategory.ReadBufferPool))
            {
                pooled.Dispose();
            }

            string sharedPrefix = $"shared-{Guid.NewGuid():N}";
            for (int i = 0; i < 4; i++)
            {
                ShaderPreviewSceneCache.Shared.GetOrAddTexture(
                    new ShaderPreviewSceneCache.TextureCacheKey($"{sharedPrefix}-{i}.assets", i + 1, LinearColorSpace: false),
                    () => CreateTinyTexture((byte)(i + 10)));

                dedicatedCache.GetOrAddTexture(
                    new ShaderPreviewSceneCache.TextureCacheKey($"ded-{i}.assets", i + 1, LinearColorSpace: false),
                    () => CreateTinyTexture((byte)(i + 20)));

                int readerIndex = i;
                dedicatedCache.GetOrAddReader(
                    new ShaderPreviewSceneCache.ReaderCacheKey($"ded-reader-{i}.assets", i + 1),
                    () => new FakeShaderPreviewReader($"reader-{readerIndex}", estimatedMemoryBytes: 4096));
            }

            for (int i = 0; i < 8; i++)
            {
                thumbnailCache.Put($"thumb-{i}", new AssetGalleryThumbnailResult(new byte[64], $"item-{i}", null));
            }

            inFlightTask = Task.Run(() => dedicatedCache.GetOrAddTexture(inFlightKey, () =>
            {
                Interlocked.Increment(ref factoryCalls);
                entered.Set();
                release.Wait();
                return expectedInFlightTexture;
            }));

            Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
            Assert.True(dedicatedCache.HasInFlightDecodes);

            sensor.SystemMemoryLoadPercent = 80.0;
            var elevated = coordinator.EvaluateAndApplyPressure();
            Assert.Equal(MemoryPressureLevel.Elevated, elevated.PressureLevel);
            Assert.Equal(1, dedicatedCache.TextureCount);
            Assert.Equal(1, dedicatedCache.ReaderCount);
            Assert.Equal(1, ShaderPreviewSceneCache.Shared.TextureCount);
            Assert.Equal(2, thumbnailCache.Count);
            Assert.True(thumbnailCache.TryGet("thumb-6", out _));
            Assert.True(thumbnailCache.TryGet("thumb-7", out _));
            Assert.False(thumbnailCache.TryGet("thumb-0", out _));
            Assert.True(dedicatedCache.HasInFlightDecodes);

            sensor.SystemMemoryLoadPercent = 92.0;
            var critical = coordinator.EvaluateAndApplyPressure();
            Assert.Equal(MemoryPressureLevel.Critical, critical.PressureLevel);
            Assert.Equal(0, dedicatedCache.TextureCount);
            Assert.Equal(0, dedicatedCache.ReaderCount);
            Assert.Equal(0, ShaderPreviewSceneCache.Shared.TextureCount);
            Assert.Equal(0, thumbnailCache.Count);
            Assert.Equal(0L, tracker.GetSnapshot().PooledBufferRetainedBytes);
            Assert.Equal(1, createdDevices[0].DisposeCount);
            Assert.Equal(0, createdDevices[1].DisposeCount);
            Assert.Equal(1, pool.ActiveLeaseCount);
            Assert.Equal(0, pool.PooledDeviceCount);
            Assert.True(dedicatedCache.HasInFlightDecodes);

            release.Set();
            var completed = await inFlightTask.WaitAsync(TimeSpan.FromSeconds(10));
            Assert.Same(expectedInFlightTexture, completed);
            Assert.Equal(1, factoryCalls);
            Assert.False(dedicatedCache.HasInFlightDecodes);
        }
        finally
        {
            release.Set();
            if (inFlightTask != null)
            {
                try
                {
                    await inFlightTask.WaitAsync(TimeSpan.FromSeconds(10));
                }
                catch
                {
                }
            }

            activeLease.Dispose();
            ShaderPreviewSceneCache.Shared.Clear(clearSharedSegmentCache: false);
        }
    }

    private static ApplicationCompositionRoot CreateIsolatedCompositionRoot(
        string tempRoot,
        SharedPreviewDevicePool sharedPreviewDevicePool)
    {
        var storeDir = Path.Combine(tempRoot, "ProjectStore");
        Directory.CreateDirectory(storeDir);

        return new ApplicationCompositionRoot(new ApplicationCompositionOptions
        {
            Clock = SystemClock.Instance,
            FileSystem = SystemFileSystemService.Instance,
            ProcessLauncher = SystemProcessLauncher.Instance,
            UiDispatcher = ImmediateUiDispatcher.Instance,
            Localization = new LocalizationService("en-US"),
            KeyboardShortcuts = new KeyboardShortcutRegistry(),
            ProjectManagerStore = new ProjectManagerStore(storeDir),
            ProductivityStore = new WorkspaceProductivityStore(Path.Combine(tempRoot, "productivity.json")),
            SessionRecovery = new SessionRecoveryService(Path.Combine(tempRoot, "recovery.json")),
            ModHistory = new ModHistoryStore(Path.Combine(tempRoot, "mod-history.json")),
            UnexpectedErrors = new UnexpectedErrorPresenter(
                uiDispatcher: ImmediateUiDispatcher.Instance,
                clock: SystemClock.Instance,
                openWindow: static _ => false,
                activateWindow: static () => { },
                writeCrashLog: static (_, _) => { }),
            Notifications = new NoOpNotificationService(),
            DialogServiceFactory = static _ => HeadlessDialogService.Instance,
            SharedPreviewDevicePool = sharedPreviewDevicePool
        });
    }

    private static ShaderPreviewTexture CreateTinyTexture(byte seed)
    {
        var pixels = new byte[16];
        for (int i = 0; i < pixels.Length; i++)
        {
            pixels[i] = (byte)((seed * 31 + i) & 0xFF);
        }

        return new ShaderPreviewTexture(
            Width: 2,
            Height: 2,
            MipCount: 1,
            Format: PreviewTextureFormat.Rgba8Unorm,
            BytesPerBlock: 4,
            BlockCompressed: false,
            Pixels: pixels,
            Filter: 1,
            Wrap: 1,
            Anisotropy: 1,
            MipBias: 0f);
    }
}
