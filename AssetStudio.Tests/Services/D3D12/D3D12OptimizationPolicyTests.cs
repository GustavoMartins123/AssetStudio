#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.Services.D3D12;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12OptimizationPolicyTests(ITestOutputHelper output)
{
    private static readonly string[] AllPolicyEnvVars =
    [
        D3D12OptimizationPolicy.EnvStateCache,
        D3D12OptimizationPolicy.EnvPersistentSrvTables,
        D3D12OptimizationPolicy.EnvPoolDynamic,
        D3D12OptimizationPolicy.EnvTrimUploads,
        D3D12OptimizationPolicy.EnvGpuClear,
        D3D12OptimizationPolicy.EnvBarrierBatch,
        D3D12OptimizationPolicy.EnvEnhancedBarriers,
        D3D12OptimizationPolicy.EnvRootCbv,
        D3D12OptimizationPolicy.EnvBindless,
        D3D12OptimizationPolicy.EnvMdi,
        D3D12OptimizationPolicy.EnvGpuDriven,
        D3D12OptimizationPolicy.EnvHeapBytes,
        D3D12OptimizationPolicy.EnvAliasing,
        D3D12OptimizationPolicy.EnvPipelineLibrary,
        D3D12OptimizationPolicy.EnvPresent,
        D3D12OptimizationPolicy.EnvCopyQueue,
        D3D12OptimizationPolicy.EnvAsyncCompute,
        D3D12OptimizationPolicy.EnvAsyncComputeCull,
        D3D12OptimizationPolicy.EnvParallelRecord,
        D3D12OptimizationPolicy.EnvGpuUpload,
        D3D12OptimizationPolicy.EnvTightAlignment
    ];

    private sealed class EnvScope : IDisposable
    {
        private readonly (string Key, string? Previous)[] _saved;

        internal EnvScope(params (string Key, string? Value)[] overrides)
        {
            _saved = new (string, string?)[overrides.Length];
            for (int i = 0; i < overrides.Length; i++)
            {
                _saved[i] = (overrides[i].Key, Environment.GetEnvironmentVariable(overrides[i].Key));
                Environment.SetEnvironmentVariable(overrides[i].Key, overrides[i].Value);
            }
        }

        public void Dispose()
        {
            for (int i = _saved.Length - 1; i >= 0; i--)
                Environment.SetEnvironmentVariable(_saved[i].Key, _saved[i].Previous);
        }
    }

    private static EnvScope ClearAllPolicyEnvVars(params (string Key, string? Value)[] additional)
    {
        var list = new List<(string Key, string? Value)>(AllPolicyEnvVars.Length + additional.Length);
        foreach (var key in AllPolicyEnvVars) list.Add((key, null));
        foreach (var pair in additional) list.Add(pair);
        return new EnvScope([.. list]);
    }

    private static D3D12OptimizationPolicy.HardwareProfile CreateProfile(
        bool isSoftware,
        int shaderModel = 0x68,
        int bindingTier = 3,
        int heapTier = 2,
        bool uma = false,
        bool? enhancedBarriers = true,
        bool? gpuUpload = false,
        bool tightAlignmentSupported = false,
        int tightAlignmentTier = 0,
        bool supportsPipelineLibrary = true,
        bool dxcAvailable = true,
        string driverVersion = "32.0.1000.1") => new(
            AdapterName: isSoftware ? "Microsoft Basic Render Driver" : "Discrete Test GPU",
            DriverVersion: driverVersion,
            IsSoftware: isSoftware,
            Hardware: new Device.HardwareInfo(
                FeatureLevel: 0xc200,
                ShaderModel: shaderModel,
                RootSignature: 2,
                Uma: uma,
                HeapTier: heapTier,
                BindingTier: bindingTier,
                TiledTier: 3,
                WaveOps: true,
                DxrTier: 11,
                VrsTier: 2,
                MeshTier: 1,
                SamplerFeedbackTier: 1,
                EnhancedBarriers: enhancedBarriers,
                GpuUpload: gpuUpload,
                WorkGraphsTier: null,
                TimestampFrequency: 1_000_000_000UL),
            TightAlignmentSupported: tightAlignmentSupported,
            TightAlignmentTier: tightAlignmentTier,
            SupportsPipelineLibrary: supportsPipelineLibrary,
            DxcAvailable: dxcAvailable);

    [Fact]
    public void PolicyResolution_DistinguishesHardwareSoftwareAndUnavailableCapabilities()
    {
        var hwProfile = CreateProfile(isSoftware: false, gpuUpload: false, tightAlignmentSupported: false);
        var hw = D3D12OptimizationPolicy.Resolve(in hwProfile, static _ => null);

        Assert.Equal(21, hw.Report.Decisions.Count);
        Assert.True(hw.StateCache);
        Assert.True(hw.PersistentSrvTables);
        Assert.True(hw.DynamicBufferPooling);
        Assert.False(hw.TrimUploadPages);
        Assert.True(hw.GpuUavClear);
        Assert.True(hw.BarrierBatching);
        Assert.True(hw.EnhancedBarriers);
        Assert.True(hw.RootConstantBufferViews);
        Assert.True(hw.ShaderModel66Bindless);
        Assert.True(hw.MultiDrawIndirect);
        Assert.True(hw.GpuDrivenCulling);
        Assert.True(hw.DynamicPlacedHeaps);
        Assert.Equal(-1L, hw.PlacedHeapPageSizeBytes);
        Assert.True(hw.RenderGraphAliasing);
        Assert.True(hw.PipelineLibrary);
        Assert.True(hw.PipelineLibraryIsDefault);
        Assert.True(hw.AcceleratedPresentation);
        Assert.Equal(Device.PresentTransportMode.Auto, hw.PresentMode);
        Assert.True(hw.DedicatedCopyQueue);
        Assert.True(hw.AsyncComputeQueue);
        Assert.False(hw.AsyncComputeCulling);
        Assert.True(hw.ParallelCommandRecording);
        Assert.False(hw.GpuUploadHeaps);
        Assert.False(hw.TightAlignment);

        Assert.Equal(D3D12OptimizationStatus.Enabled, hw.Report.GetDecision("PersistentSrvTables").Status);
        Assert.Contains("64", hw.Report.GetDecision("ParallelCommandRecording").Reason, StringComparison.Ordinal);
        Assert.Equal(D3D12OptimizationStatus.Enabled, hw.Report.GetDecision("EnhancedBarriers").Status);
        Assert.Equal(D3D12OptimizationStatus.Enabled, hw.Report.GetDecision("DedicatedCopyQueue").Status);
        Assert.Equal(D3D12OptimizationStatus.Enabled, hw.Report.GetDecision("AsyncComputeQueue").Status);
        Assert.Equal(D3D12OptimizationStatus.DisabledByPolicy, hw.Report.GetDecision("AsyncComputeCulling").Status);
        Assert.Equal(D3D12OptimizationStatus.DisabledByPolicy, hw.Report.GetDecision("TrimUploadPages").Status);

        var gpuUploadDecision = hw.Report.GetDecision("GpuUploadHeaps");
        Assert.Equal(D3D12OptimizationStatus.Unavailable, gpuUploadDecision.Status);
        Assert.False(gpuUploadDecision.Active);
        Assert.Contains("GPUUploadHeapSupported=false", gpuUploadDecision.Reason, StringComparison.Ordinal);

        var tightDecision = hw.Report.GetDecision("TightAlignment");
        Assert.Equal(D3D12OptimizationStatus.Unavailable, tightDecision.Status);
        Assert.False(tightDecision.Active);
        Assert.Contains("TightAlignmentSupported=false", tightDecision.Reason, StringComparison.Ordinal);

        string summary = hw.Report.FormatDiagnosticSummary();
        Assert.Equal(summary, hw.Report.Summary);
        Assert.Contains("Discrete Test GPU", summary, StringComparison.Ordinal);
        Assert.Contains("SM 6.8", summary, StringComparison.Ordinal);
        foreach (var d in hw.Report.Decisions)
            Assert.Contains($"{d.Name}={d.Status}", summary, StringComparison.Ordinal);

        var warpProfile = CreateProfile(isSoftware: true, gpuUpload: false, tightAlignmentSupported: false);
        var warp = D3D12OptimizationPolicy.Resolve(in warpProfile, static _ => null);

        Assert.False(warp.EnhancedBarriers);
        Assert.Equal(D3D12OptimizationStatus.DisabledByPolicy, warp.Report.GetDecision("EnhancedBarriers").Status);
        Assert.False(warp.DedicatedCopyQueue);
        Assert.Equal(D3D12OptimizationStatus.DisabledByPolicy, warp.Report.GetDecision("DedicatedCopyQueue").Status);
        Assert.False(warp.AsyncComputeQueue);
        Assert.Equal(D3D12OptimizationStatus.DisabledByPolicy, warp.Report.GetDecision("AsyncComputeQueue").Status);
        Assert.False(warp.AsyncComputeCulling);
        Assert.False(warp.AcceleratedPresentation);
        Assert.Equal(D3D12OptimizationStatus.DisabledByPolicy, warp.Report.GetDecision("AcceleratedPresentation").Status);
        Assert.Equal(D3D12OptimizationStatus.Unavailable, warp.Report.GetDecision("GpuUploadHeaps").Status);
        Assert.Equal(D3D12OptimizationStatus.Unavailable, warp.Report.GetDecision("TightAlignment").Status);
        Assert.True(warp.StateCache);
        Assert.True(warp.PersistentSrvTables);
        Assert.True(warp.DynamicBufferPooling);
        Assert.True(warp.RootConstantBufferViews);
        Assert.True(warp.MultiDrawIndirect);
        Assert.True(warp.ShaderModel66Bindless);
        Assert.True(warp.GpuDrivenCulling);
        Assert.True(warp.ParallelCommandRecording);

        // Hardware with ReBAR GPU upload heap and Tight Alignment reports Enabled automatically.
        var fullHwProfile = CreateProfile(isSoftware: false, gpuUpload: true, tightAlignmentSupported: true, tightAlignmentTier: 1);
        var fullHw = D3D12OptimizationPolicy.Resolve(in fullHwProfile, static _ => null);
        Assert.True(fullHw.GpuUploadHeaps);
        Assert.Equal(D3D12OptimizationStatus.Enabled, fullHw.Report.GetDecision("GpuUploadHeaps").Status);
        Assert.True(fullHw.TightAlignment);
        Assert.Equal(D3D12OptimizationStatus.Enabled, fullHw.Report.GetDecision("TightAlignment").Status);

        // UMA adapter keeps standard UPLOAD heaps by policy even when GpuUpload is advertised.
        var umaProfile = CreateProfile(isSoftware: false, uma: true, gpuUpload: true);
        var uma = D3D12OptimizationPolicy.Resolve(in umaProfile, static _ => null);
        Assert.False(uma.GpuUploadHeaps);
        Assert.Equal(D3D12OptimizationStatus.DisabledByPolicy, uma.Report.GetDecision("GpuUploadHeaps").Status);

        // Without DXC or below SM 6.6 / Tier 3, bindless and GPU-driven report Unavailable cleanly.
        var noDxcProfile = CreateProfile(isSoftware: false, shaderModel: 0x65, bindingTier: 2, enhancedBarriers: false, dxcAvailable: false, supportsPipelineLibrary: false);
        var noDxc = D3D12OptimizationPolicy.Resolve(in noDxcProfile, static _ => null);
        Assert.Equal(D3D12OptimizationStatus.Unavailable, noDxc.Report.GetDecision("EnhancedBarriers").Status);
        Assert.Equal(D3D12OptimizationStatus.Unavailable, noDxc.Report.GetDecision("ShaderModel66Bindless").Status);
        Assert.Equal(D3D12OptimizationStatus.Unavailable, noDxc.Report.GetDecision("GpuDrivenCulling").Status);
        Assert.Equal(D3D12OptimizationStatus.Unavailable, noDxc.Report.GetDecision("PipelineLibrary").Status);
    }

    [Fact]
    public void PolicyResolution_RespectsAllExplicitEnvironmentOverridesAndValidatesInputs()
    {
        var fullHw = CreateProfile(isSoftware: false, gpuUpload: true, tightAlignmentSupported: true, tightAlignmentTier: 1);
        (string EnvVar, string Name)[] binarySwitches =
        [
            (D3D12OptimizationPolicy.EnvStateCache, "StateCache"),
            (D3D12OptimizationPolicy.EnvPersistentSrvTables, "PersistentSrvTables"),
            (D3D12OptimizationPolicy.EnvPoolDynamic, "DynamicBufferPooling"),
            (D3D12OptimizationPolicy.EnvTrimUploads, "TrimUploadPages"),
            (D3D12OptimizationPolicy.EnvGpuClear, "GpuUavClear"),
            (D3D12OptimizationPolicy.EnvBarrierBatch, "BarrierBatching"),
            (D3D12OptimizationPolicy.EnvEnhancedBarriers, "EnhancedBarriers"),
            (D3D12OptimizationPolicy.EnvRootCbv, "RootConstantBufferViews"),
            (D3D12OptimizationPolicy.EnvBindless, "ShaderModel66Bindless"),
            (D3D12OptimizationPolicy.EnvMdi, "MultiDrawIndirect"),
            (D3D12OptimizationPolicy.EnvGpuDriven, "GpuDrivenCulling"),
            (D3D12OptimizationPolicy.EnvAliasing, "RenderGraphAliasing"),
            (D3D12OptimizationPolicy.EnvCopyQueue, "DedicatedCopyQueue"),
            (D3D12OptimizationPolicy.EnvAsyncCompute, "AsyncComputeQueue"),
            (D3D12OptimizationPolicy.EnvAsyncComputeCull, "AsyncComputeCulling"),
            (D3D12OptimizationPolicy.EnvParallelRecord, "ParallelCommandRecording"),
            (D3D12OptimizationPolicy.EnvGpuUpload, "GpuUploadHeaps"),
            (D3D12OptimizationPolicy.EnvTightAlignment, "TightAlignment")
        ];

        foreach (var (envVar, name) in binarySwitches)
        {
            var forcedOff = D3D12OptimizationPolicy.Resolve(in fullHw, k => k == envVar ? "0" : null);
            var offDecision = forcedOff.Report.GetDecision(name);
            Assert.Equal(D3D12OptimizationStatus.ForcedOff, offDecision.Status);
            Assert.False(offDecision.Active);

            var forcedOn = D3D12OptimizationPolicy.Resolve(in fullHw, k => k == envVar ? "1" : null);
            var onDecision = forcedOn.Report.GetDecision(name);
            Assert.Equal(D3D12OptimizationStatus.ForcedOn, onDecision.Status);
            Assert.True(onDecision.Active);

            Assert.Throws<ArgumentException>(() => D3D12OptimizationPolicy.Resolve(in fullHw, k => k == envVar ? "maybe" : null));
        }

        var stateOff = D3D12OptimizationPolicy.Resolve(in fullHw, k => k == D3D12OptimizationPolicy.EnvStateCache ? "0" : null);
        Assert.False(stateOff.StateCache);
        Assert.False(stateOff.PersistentSrvTables);
        Assert.Equal(D3D12OptimizationStatus.DisabledByPolicy, stateOff.Report.GetDecision("PersistentSrvTables").Status);

        // Non-binary overrides: HEAP_BYTES, PIPELINE_LIBRARY, PRESENT.
        var heapOff = D3D12OptimizationPolicy.Resolve(in fullHw, k => k == D3D12OptimizationPolicy.EnvHeapBytes ? "0" : null);
        Assert.False(heapOff.DynamicPlacedHeaps);
        Assert.Equal(0L, heapOff.PlacedHeapPageSizeBytes);
        Assert.Equal(D3D12OptimizationStatus.ForcedOff, heapOff.Report.GetDecision("DynamicPlacedHeaps").Status);

        var heapFixed = D3D12OptimizationPolicy.Resolve(in fullHw, k => k == D3D12OptimizationPolicy.EnvHeapBytes ? "262144" : null);
        Assert.True(heapFixed.DynamicPlacedHeaps);
        Assert.Equal(262144L, heapFixed.PlacedHeapPageSizeBytes);
        Assert.Equal(D3D12OptimizationStatus.ForcedOn, heapFixed.Report.GetDecision("DynamicPlacedHeaps").Status);
        Assert.Throws<ArgumentException>(() => D3D12OptimizationPolicy.Resolve(in fullHw, k => k == D3D12OptimizationPolicy.EnvHeapBytes ? "123" : null));

        var libOff = D3D12OptimizationPolicy.Resolve(in fullHw, k => k == D3D12OptimizationPolicy.EnvPipelineLibrary ? "off" : null);
        Assert.False(libOff.PipelineLibrary);
        Assert.True(libOff.PipelineLibraryExplicitlyDisabled);
        Assert.Equal(D3D12OptimizationStatus.ForcedOff, libOff.Report.GetDecision("PipelineLibrary").Status);

        string customLibDir = Path.Combine(Path.GetTempPath(), "assetstudio-d3d12-policy-test-cache");
        var libCustom = D3D12OptimizationPolicy.Resolve(in fullHw, k => k == D3D12OptimizationPolicy.EnvPipelineLibrary ? customLibDir : null);
        Assert.True(libCustom.PipelineLibrary);
        Assert.False(libCustom.PipelineLibraryIsDefault);
        Assert.Equal(D3D12OptimizationStatus.ForcedOn, libCustom.Report.GetDecision("PipelineLibrary").Status);

        var presentReadback = D3D12OptimizationPolicy.Resolve(in fullHw, k => k == D3D12OptimizationPolicy.EnvPresent ? "readback" : null);
        Assert.Equal(Device.PresentTransportMode.Readback, presentReadback.PresentMode);
        Assert.False(presentReadback.AcceleratedPresentation);
        Assert.Equal(D3D12OptimizationStatus.ForcedOff, presentReadback.Report.GetDecision("AcceleratedPresentation").Status);

        var presentDxgi = D3D12OptimizationPolicy.Resolve(in fullHw, k => k == D3D12OptimizationPolicy.EnvPresent ? "dxgi" : null);
        Assert.Equal(Device.PresentTransportMode.Dxgi, presentDxgi.PresentMode);
        Assert.True(presentDxgi.AcceleratedPresentation);
        Assert.Equal(D3D12OptimizationStatus.ForcedOn, presentDxgi.Report.GetDecision("AcceleratedPresentation").Status);
        Assert.Throws<ArgumentException>(() => D3D12OptimizationPolicy.Resolve(in fullHw, k => k == D3D12OptimizationPolicy.EnvPresent ? "invalid" : null));

        // Forcing DXGI presentation on WARP reports Unavailable with Active=false (never contradictory ForcedOn + false).
        var warpProfile = CreateProfile(isSoftware: true);
        var warpDxgi = D3D12OptimizationPolicy.Resolve(in warpProfile, k => k == D3D12OptimizationPolicy.EnvPresent ? "dxgi" : null);
        Assert.Equal(Device.PresentTransportMode.Dxgi, warpDxgi.PresentMode);
        Assert.False(warpDxgi.AcceleratedPresentation);
        var warpDxgiDecision = warpDxgi.Report.GetDecision("AcceleratedPresentation");
        Assert.Equal(D3D12OptimizationStatus.Unavailable, warpDxgiDecision.Status);
        Assert.False(warpDxgiDecision.Active);
        Assert.NotNull(warpDxgi.PresentFallbackReason);
    }

    [Fact]
    public void Direct3D12_IsNotPromotedToGlobalDefaultBackend()
    {
        var defaultFactory = new ShaderPreviewRendererFactory(getOverrideSetting: static () => null);
        Assert.NotEqual(ShaderPreviewBackendKind.Direct3D12, defaultFactory.ResolveStartupPreferredBackend());
        if (defaultFactory.IsAvailable)
            Assert.NotEqual(ShaderPreviewBackendKind.Direct3D12, defaultFactory.PreferredBackend);

        var explicitFactory = new ShaderPreviewRendererFactory(getOverrideSetting: static () => "d3d12");
        Assert.Equal(ShaderPreviewBackendKind.Direct3D12, explicitFactory.ResolveStartupPreferredBackend());
    }

    [Fact]
    public void DynamicPlacedHeapSlabSizing_StartsAt4MiBAndGrowsGeometricallyWithBoundedSlack()
    {
        const long mib = 1024L * 1024L;
        Assert.Equal(4L * mib, Device.InitialDynamicSlabBytes);
        Assert.Equal(4L * mib, Device.ComputeDynamicSlabSizeCore(0L, 65536L));
        Assert.Equal(4L * mib, Device.ComputeDynamicSlabSizeCore(4L * mib, 1024L * 1024L));
        Assert.Equal(4L * mib, Device.ComputeDynamicSlabSizeCore(28L * mib, 65536L));

        // Requests larger than the current geometric tier allocate exact aligned capacity without runaway overshoot.
        Assert.Equal(10L * mib, Device.ComputeDynamicSlabSizeCore(0L, 10L * mib));

        // Geometric progression: 4 -> 8 -> 16 -> 32 -> 64 -> 128 -> 256 -> 512 MiB (zero arbitrary upper cap).
        Assert.Equal(8L * mib, Device.ComputeDynamicSlabSizeCore(32L * mib, 65536L));
        Assert.Equal(16L * mib, Device.ComputeDynamicSlabSizeCore(64L * mib, 65536L));
        Assert.Equal(32L * mib, Device.ComputeDynamicSlabSizeCore(128L * mib, 65536L));
        Assert.Equal(64L * mib, Device.ComputeDynamicSlabSizeCore(256L * mib, 65536L));
        Assert.Equal(128L * mib, Device.ComputeDynamicSlabSizeCore(512L * mib, 65536L));
        Assert.Equal(256L * mib, Device.ComputeDynamicSlabSizeCore(1024L * mib, 65536L));
        Assert.Equal(512L * mib, Device.ComputeDynamicSlabSizeCore(2048L * mib, 65536L));
        Assert.Equal(1024L * mib, Device.ComputeDynamicSlabSizeCore(4096L * mib, 65536L));

        // Simulate realistic scene VRAM totals and confirm worst-case slab slack stays <= 25%.
        long reserved = 0L;
        int slabCount = 0;
        long[] checkpoints = [32L * mib, 48L * mib, 64L * mib, 256L * mib, 1024L * mib];
        int cp = 0;
        while (cp < checkpoints.Length)
        {
            long nextSlab = Device.ComputeDynamicSlabSizeCore(reserved, 1024L * 1024L);
            reserved += nextSlab;
            slabCount++;
            if (reserved >= checkpoints[cp])
            {
                long slack = reserved - checkpoints[cp];
                Assert.True(slack <= checkpoints[cp] / 4,
                    $"Expected slack <= 25% at {checkpoints[cp] / mib} MiB, reserved={reserved / mib} MiB (slabs={slabCount}).");
                cp++;
            }
        }
        Assert.True(slabCount <= 32, $"Expected O(log N) slab count to reach 1 GiB, got {slabCount}.");
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void LiveDevice_ActivatesPolicyAutomaticallyUsesTightInitialSlabsAndPersistsMixedGpuCullScenes(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        using var cleanEnv = ClearAllPolicyEnvVars();
        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));

        // Verify automatic default policy with zero env vars set.
        using (var probe = new Device(forceSoftware: software, frameCount: 2))
        {
            var policy = probe.OptimizationPolicy;
            Assert.Equal(21, policy.Decisions.Count);
            Assert.Equal(software, policy.IsSoftware);
            Assert.True(probe.PersistentSrvTablesEnabled);
            Assert.NotEmpty(policy.FormatDiagnosticSummary());

            Assert.Equal(!software && probe.Hardware.EnhancedBarriers == true, probe.EnhancedBarriersEnabled);
            Assert.Equal(!software, probe.CopyQueueEnabled);
            Assert.Equal(!software, probe.AsyncComputeEnabled);
            Assert.False(probe.AsyncComputeCullingEnabled);
            Assert.Equal(!software, probe.UsesCompositionBridge);
            Assert.True(probe.PlacedAllocatorEnabled);
            Assert.True(probe.DynamicHeapSizingEnabled);
            Assert.True(probe.PoolDynamicBuffers);
            Assert.False(probe.TrimUploadPages);
            Assert.True(probe.UseRootCbvs);
            Assert.True(probe.MultiDrawIndirectEnabled);
            Assert.Equal(probe.ShaderModel >= 0x60 && D3D12ShaderCompiler.IsAvailable, probe.GpuDrivenEnabled);
            Assert.Equal(probe.Hardware.GpuUpload == true && !software && !probe.Hardware.Uma,
                policy.GetDecision("GpuUploadHeaps").Active);
            Assert.Equal(probe.TightAlignmentSupported, policy.GetDecision("TightAlignment").Active);

            // Verify tight 4 MiB initial slab and geometric growth on demand (buffers have exact size on all drivers/HeapTiers).
            var firstBuf = probe.CreateBuffer(new byte[65536], PreviewBufferKind.Vertex);
            Assert.True(probe.IsResourcePlaced(firstBuf));
            Assert.Equal(Device.InitialDynamicSlabBytes, probe.CaptureMemoryAndAliasingStats().ActiveHeapBytes);

            var growthBuffers = new List<GpuBufferHandle>();
            byte[] oneMiB = new byte[1024 * 1024];
            for (int i = 0; i < 4; i++)
            {
                var vb = probe.CreateBuffer(oneMiB, PreviewBufferKind.Vertex);
                Assert.True(probe.IsResourcePlaced(vb));
                growthBuffers.Add(vb);
            }
            long grownHeapBytes = probe.CaptureMemoryAndAliasingStats().ActiveHeapBytes;
            Assert.Equal(8L * 1024 * 1024, grownHeapBytes);

            var firstTex = probe.CreatePlacedTexture(new(128, 128, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            Assert.True(probe.IsResourcePlaced(firstTex));
            probe.ClearColor(firstTex, new NumericsVector4(0.25f, 0.5f, 0.75f, 1f));

            // Verify placed RT texture with initialData preserves upload pixels under default CopyQueue + EnhancedBarriers policy.
            byte[] initialRgba = new byte[16 * 16 * 4];
            for (int p = 0; p < initialRgba.Length; p += 4)
            {
                initialRgba[p] = 180;
                initialRgba[p + 1] = 70;
                initialRgba[p + 2] = 220;
                initialRgba[p + 3] = 255;
            }
            var initRt = probe.CreateTexture(
                new(16, 16, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource),
                initialRgba);
            Assert.True(probe.IsResourcePlaced(initRt));
            Assert.Equal(new byte[] { 180, 70, 220, 255 }, probe.ReadPixels(initRt, 16, 16, PreviewTextureFormat.Rgba8Unorm)[..4]);

            probe.DestroyTexture(initRt);
            probe.DestroyTexture(firstTex);
            probe.DestroyBuffer(firstBuf);
            foreach (var vb in growthBuffers) probe.DestroyBuffer(vb);
            probe.ValidateMessages();
            output.WriteLine(policy.FormatDiagnosticSummary());
        }

        // Verify mixed FallbackSingle (unique ground mesh) + VulkanFallbackMdiGroup (repeated cubes) hits
        // the persistent static GPU-cull fast path with 0 steady-state upload and supports incremental updates.
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            Assert.Throws<NotSupportedException>(() =>
                D3D12ShaderCompiler.Compile(
                    "[numthreads(1,1,1)] void main() {}",
                    "main",
                    ShaderPreviewProgramKind.Compute,
                    0x60,
                    CancellationToken.None));
            using var fallbackProbe = new Device(forceSoftware: software, frameCount: 2);
            Assert.False(fallbackProbe.CanCompileGpuDrivenShaders);
            fallbackProbe.ValidateMessages();
            return;
        }

        using var noLibEnv = ClearAllPolicyEnvVars((D3D12OptimizationPolicy.EnvPipelineLibrary, "0"));
        using var cullDevice = new Device(forceSoftware: software, frameCount: 2);
        using var sr = new ShaderPreviewRenderer.SceneRenderer(cullDevice);
        const int w = 128, h = 96;
        UploadMixedGroundAndCubesScene(sr, cubeCount: 48, out var draws, out var view, out var proj, out var eye);

        var culledOpts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableFog = false,
            RequireCpuReadback = true,
            ReuseReadbackBuffer = true,
            EnableGpuOcclusionCulling = true
        };
        var unculledOpts = culledOpts with { EnableGpuOcclusionCulling = false };

        byte[] refPixels = sr.Render(draws, view, proj, eye, w, h, 0f, CancellationToken.None, unculledOpts, null, 0.2f, 120f, drawListRevision: 1).RgbaPixels.AsSpan().ToArray();

        sr.Render(draws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f, drawListRevision: 1);
        sr.Render(draws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f, drawListRevision: 1);
        var steadyFrame = sr.Render(draws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f, drawListRevision: 1);

        Assert.True(sr.LastFramePersistentSceneHit, "Mixed FallbackSingle + MDI scene must hit persistent static GPU-cull cache.");
        Assert.Equal(0L, sr.LastFramePersistentSceneUploadBytes);

        byte[] steadyPixels = steadyFrame.RgbaPixels.AsSpan().ToArray();
        double mae = ComputeMeanAbsDiff(refPixels, steadyPixels);
        Assert.True(mae <= 1.0, $"Expected mixed static GPU-cull parity MAE <= 1.0, got {mae:F4}.");

        // Move both the unique ground mesh (FallbackSingle) and one MDI cube and verify incremental update parity.
        var movedDraws = (Scene3DShaderDraw[])draws.Clone();
        movedDraws[0] = movedDraws[0] with
        {
            WorldUnity = NumericsMatrix4x4.CreateScale(12f, 1f, 12f) * NumericsMatrix4x4.CreateTranslation(0f, -2.2f, -3.0f),
            WorldCenterUnity = new NumericsVector3(0f, -2.2f, -3.0f)
        };
        movedDraws[1] = movedDraws[1] with
        {
            WorldUnity = NumericsMatrix4x4.CreateScale(0.65f) * NumericsMatrix4x4.CreateTranslation(0.25f, 0.35f, -2.4f),
            WorldCenterUnity = new NumericsVector3(0.25f, 0.35f, -2.4f)
        };

        var movedCulled = sr.Render(movedDraws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f, drawListRevision: 2);
        byte[] movedCulledPixels = movedCulled.RgbaPixels.AsSpan().ToArray();
        Assert.True(sr.LastFramePersistentSceneHit);
        Assert.True(sr.LastFramePersistentSceneIncrementalUpdate);
        Assert.Equal(2, sr.LastFramePersistentSceneDirtyDraws);
        Assert.True(sr.LastFramePersistentSceneUploadBytes > 0);
        Assert.True(sr.LastFramePersistentSceneUploadBytes < sr.LastFramePersistentSceneFullBytes);

        byte[] movedRef = sr.Render(movedDraws, view, proj, eye, w, h, 0f, CancellationToken.None, unculledOpts, null, 0.2f, 120f, drawListRevision: 2).RgbaPixels.AsSpan().ToArray();
        double movedMae = ComputeMeanAbsDiff(movedRef, movedCulledPixels);
        Assert.True(movedMae <= 1.0, $"Expected moved mixed GPU-cull parity MAE <= 1.0, got {movedMae:F4}.");

        // Verify mixed RealSingle + FallbackSingle + VulkanFallbackMdiGroup (non-cacheable full batch list while
        // MDI snapshot stays valid) handles incremental moves of both FallbackSingle and MDI items without crashing.
        sr.AddMaterial(100, CreateSolidRealLinearMaterial());
        var hybridDraws = new Scene3DShaderDraw[draws.Length + 1];
        Array.Copy(draws, hybridDraws, draws.Length);
        hybridDraws[^1] = new Scene3DShaderDraw(
            ItemIndex: draws.Length,
            MaterialKey: 100,
            MeshKey: 1,
            WorldUnity: NumericsMatrix4x4.CreateTranslation(0f, 0f, -1.5f),
            ViewDepth: 13.5f,
            IsFallbackPbr: false,
            CastShadows: 0,
            ReceiveShadows: 0,
            WorldCenterUnity: new NumericsVector3(0f, 0f, -1.5f),
            WorldBoundsExtentUnity: new NumericsVector3(1f, 1f, 0.2f));

        sr.Render(hybridDraws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f, drawListRevision: 3);
        sr.Render(hybridDraws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f, drawListRevision: 3);
        Assert.True(sr.LastFramePersistentSceneHit);

        var movedHybridDraws = (Scene3DShaderDraw[])hybridDraws.Clone();
        movedHybridDraws[0] = movedHybridDraws[0] with
        {
            WorldUnity = NumericsMatrix4x4.CreateScale(12f, 1f, 12f) * NumericsMatrix4x4.CreateTranslation(0f, -2.0f, -3.0f),
            WorldCenterUnity = new NumericsVector3(0f, -2.0f, -3.0f)
        };
        movedHybridDraws[1] = movedHybridDraws[1] with
        {
            WorldUnity = NumericsMatrix4x4.CreateScale(0.65f) * NumericsMatrix4x4.CreateTranslation(-0.25f, 0.4f, -2.3f),
            WorldCenterUnity = new NumericsVector3(-0.25f, 0.4f, -2.3f)
        };
        byte[] hybridCulledPixels = sr.Render(movedHybridDraws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f, drawListRevision: 4).RgbaPixels.AsSpan().ToArray();
        Assert.True(sr.LastFramePersistentSceneHit);
        Assert.True(sr.LastFramePersistentSceneIncrementalUpdate);
        byte[] hybridRefPixels = sr.Render(movedHybridDraws, view, proj, eye, w, h, 0f, CancellationToken.None, unculledOpts, null, 0.2f, 120f, drawListRevision: 4).RgbaPixels.AsSpan().ToArray();
        double hybridMae = ComputeMeanAbsDiff(hybridRefPixels, hybridCulledPixels);
        Assert.True(hybridMae <= 1.0, $"Expected hybrid RealSingle+FallbackSingle+MDI parity MAE <= 1.0, got {hybridMae:F4}.");

        cullDevice.ValidateMessages();
        output.WriteLine($"software={software}, mixedStaticCullHit={sr.LastFramePersistentSceneHit}, steadyMae={mae:F4}, movedMae={movedMae:F4}, hybridMae={hybridMae:F4}");
    }

    private static ShaderPreviewScene CreateSolidRealLinearMaterial()
    {
        const string vsHlsl = "float4 main(float3 pos : POSITION) : SV_Position { return float4(pos.xy * 0.25 + float2(0.55, 0.55), 0.5, 1.0); }";
        const string psHlsl = "float4 main() : SV_Target { return float4(0.9, 0.2, 0.8, 1.0); }";
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
        var pass = new LegacyShaderPreviewPass(
            "PolicyHybridReal", "Main", "Always", [], state,
            new ShaderPreviewStage(D3D11SourceCompiler.Compile(vsHlsl, "vs_5_0"), [], []),
            new ShaderPreviewStage(D3D11SourceCompiler.Compile(psHlsl, "ps_5_0"), [], []));
        var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One));
        return new ShaderPreviewScene(
            ShaderName: "PolicyHybridReal",
            Geometry: ShaderPreviewGeometry.Plane,
            IsAnimated: false,
            Operations: [draw],
            AmbientLinear: NumericsVector3.Zero,
            Lights: [draw.Light],
            Values: new Dictionary<string, NumericsVector4>(StringComparer.Ordinal),
            Textures: new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal),
            UnusedMaterialKeywords: [],
            LightingPass: BuiltInLightingPass.None,
            ImageEffect: null,
            CameraTextures: new HashSet<string>(StringComparer.Ordinal))
        {
            PipelineKind = RenderPipelineKind.BuiltIn,
            PipelineProvider = BuiltInRenderPipelineProvider.Instance,
            LinearColorSpace = true
        };
    }

    private static double ComputeMeanAbsDiff(byte[] a, byte[] b)
    {
        Assert.Equal(a.Length, b.Length);
        long diff = 0;
        for (int i = 0; i < a.Length; i++) diff += Math.Abs(a[i] - b[i]);
        return diff / (double)a.Length;
    }

    private static void UploadMixedGroundAndCubesScene(
        ShaderPreviewRenderer.SceneRenderer renderer,
        int cubeCount,
        out Scene3DShaderDraw[] draws,
        out NumericsMatrix4x4 view,
        out NumericsMatrix4x4 proj,
        out NumericsVector3 eye)
    {
        // Distinct non-shared ground mesh (MeshKey = 2) -> forms FallbackSingle batch.
        var groundVerts = new ShaderPreviewRenderer.Vertex[]
        {
            new(new(-0.5f, 0f, -0.5f, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f)),
            new(new(-0.5f, 0f,  0.5f, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f)),
            new(new( 0.5f, 0f,  0.5f, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f)),
            new(new( 0.5f, 0f, -0.5f, 1f), new(0f, 1f, 0f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f))
        };
        renderer.AddMesh(2, groundVerts, [0u, 1u, 2u, 0u, 2u, 3u]);

        // Shared cube/quad mesh (MeshKey = 1) -> forms VulkanFallbackMdiGroup batch.
        var s0 = new ShaderPreviewRenderer.PositionUv0Vertex[]
        {
            new(new(-0.5f, -0.5f, 0f), new(0f, 1f)),
            new(new(-0.5f,  0.5f, 0f), new(0f, 0f)),
            new(new( 0.5f,  0.5f, 0f), new(1f, 0f)),
            new(new( 0.5f, -0.5f, 0f), new(1f, 1f))
        };
        var s1 = new ShaderPreviewRenderer.ShadingVertex[4];
        for (int i = 0; i < 4; i++)
            s1[i] = new(new(0f, 0f, 1f), new(1f, 0f, 0f, 1f), 0xFFFFFFFFu, s0[i].Uv0);
        renderer.AddSharedVertexMeshSlices(
            s0.AsSpan(),
            s1.AsSpan(),
            ReadOnlySpan<ShaderPreviewRenderer.ExtendedVertex>.Empty,
            [0u, 1u, 2u, 0u, 2u, 3u],
            [new(1, 0, 6, new(-0.5f, -0.5f, -0.05f), new(0.5f, 0.5f, 0.05f))]);

        const int matCount = 4;
        for (int m = 0; m < matCount; m++)
        {
            renderer.SetFallbackMaterial(m + 1, new FallbackPbrMaterialData(
                BaseColorLinear: new NumericsVector4(0.25f + m * 0.2f, 0.75f - m * 0.12f, 0.35f + (m % 2) * 0.45f, 1f),
                EmissionColorLinear: NumericsVector4.Zero,
                UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                Metallic: 0.1f,
                Smoothness: 0.5f));
        }

        draws = new Scene3DShaderDraw[1 + cubeCount];
        draws[0] = new Scene3DShaderDraw(
            ItemIndex: 0,
            MaterialKey: 1,
            MeshKey: 2,
            WorldUnity: NumericsMatrix4x4.CreateScale(12f, 1f, 12f) * NumericsMatrix4x4.CreateTranslation(0f, -2.5f, -3.0f),
            ViewDepth: 15f,
            IsFallbackPbr: true,
            CastShadows: 0,
            ReceiveShadows: 0,
            WorldCenterUnity: new NumericsVector3(0f, -2.5f, -3.0f),
            WorldBoundsExtentUnity: new NumericsVector3(6f, 0.05f, 6f));

        for (int i = 0; i < cubeCount; i++)
        {
            int gx = i % 8;
            int gy = i / 8;
            float wx = (gx - 3.5f) * 0.9f;
            float wy = (gy - 2.5f) * 0.9f;
            float wz = -2.0f - (i % 3) * 0.8f;
            draws[1 + i] = new Scene3DShaderDraw(
                ItemIndex: 1 + i,
                MaterialKey: 1 + (i % matCount),
                MeshKey: 1,
                WorldUnity: NumericsMatrix4x4.CreateScale(0.65f) * NumericsMatrix4x4.CreateTranslation(wx, wy, wz),
                ViewDepth: 12f - wz,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                WorldBoundsExtentUnity: new NumericsVector3(0.4f, 0.4f, 0.1f));
        }

        var cam = new FreeFlyCameraState
        {
            Position = new NumericsVector3(0f, 0f, 12f),
            PitchRadians = 0f,
            YawRadians = MathF.PI,
            NearPlane = 0.2f,
            FarPlane = 120f
        };
        (view, proj, eye) = ShaderPreviewRenderer.ConvertSceneCamera(
            cam.ComputeViewMatrix(),
            cam.ComputeProjectionMatrix(128f / 96f),
            cam.Position);
    }
}
