#nullable enable
using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.Services.D3D12;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12AllocatorAliasingLibraryAndPresentTests(ITestOutputHelper output)
{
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

    private const string FullscreenVs = """
        float4 main(uint id : SV_VertexID) : SV_Position {
            return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1);
        }
        """;

    private const string SampleAndTintPs = """
        Texture2D<float4> srcTex : register(t0);
        float4 main(float4 pos : SV_Position) : SV_Target {
            float4 c = srcTex.Load(int3(0, 0, 0));
            return float4(c.r * 0.5, min(1.0, c.g + 0.5), c.b, 1.0);
        }
        """;

    private const string SolidColorRedPs = "float4 main() : SV_Target { return float4(1, 0, 0, 1); }";
    private const string SolidColorCyanPs = "float4 main() : SV_Target { return float4(0, 1, 1, 1); }";

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void DynamicPlacedHeapAllocatorSplitsCoalescesGrowsAndReclaimsEmptyHeaps(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        using (new EnvScope(("ASSETSTUDIO_D3D12_HEAP_BYTES", "123")))
        {
            Assert.Throws<ArgumentException>(() => new Device(forceSoftware: software));
        }

        using (new EnvScope(("ASSETSTUDIO_D3D12_HEAP_BYTES", "0"), ("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0")))
        {
            using var disabled = new Device(forceSoftware: software);
            Assert.False(disabled.PlacedAllocatorEnabled);
            var dedicatedBuf = disabled.CreateBuffer(new byte[4096], PreviewBufferKind.Vertex);
            Assert.False(disabled.IsResourcePlaced(dedicatedBuf));
            Assert.True(disabled.DedicatedAllocationCount >= 1);
            disabled.DestroyBuffer(dedicatedBuf);
            disabled.ValidateMessages();
        }

        using var env = new EnvScope(("ASSETSTUDIO_D3D12_HEAP_BYTES", null), ("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0"));
        using var device = new Device(forceSoftware: software, frameCount: 2);
        Assert.True(device.PlacedAllocatorEnabled);
        Assert.True(device.DynamicHeapSizingEnabled);

        var placedTextures = new List<GpuTextureHandle>();
        var placedBuffers = new List<GpuBufferHandle>();

        // Allocate empty-init RT, DSV, UAV, and immutable textures plus buffers into dynamic placed heaps.
        for (int i = 0; i < 6; i++)
        {
            var rt = device.CreatePlacedTexture(new(128, 128, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
            Assert.True(device.IsResourcePlaced(rt));
            device.ClearColor(rt, new NumericsVector4(i / 5f, 0.5f, 1f - i / 5f, 1f));
            placedTextures.Add(rt);

            var vb = device.CreateBuffer(new byte[16384], PreviewBufferKind.Vertex);
            Assert.True(device.IsResourcePlaced(vb));
            placedBuffers.Add(vb);
        }

        var dsv = device.CreatePlacedTexture(new(128, 128, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil));
        Assert.True(device.IsResourcePlaced(dsv));
        device.ClearDepth(dsv, 0.75f);

        var uavTex = device.CreatePlacedTexture(new(64, 64, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource));
        Assert.True(device.IsResourcePlaced(uavTex));

        var msaa = device.CreatePlacedTexture(new(32, 32, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget, SampleCount: Math.Min(4, device.Capabilities.MaxMsaaSamples)));
        if (device.Capabilities.MaxMsaaSamples > 1)
            Assert.False(device.IsResourcePlaced(msaa));

        Assert.True(device.PlacedAllocationCount >= 14);
        Assert.True(device.SkippedAliasingBarriers > 0);
        Assert.Equal(new byte[] { 0, 128, 255, 255 }, device.ReadPixels(placedTextures[0], 128, 128, PreviewTextureFormat.Rgba8Unorm)[..4]);
        Assert.Equal(0.75f, BitConverter.ToSingle(device.ReadPixels(dsv, 128, 128, PreviewTextureFormat.Depth32Float), 0));

        // Grow beyond the initial 2 MiB dynamic slab to verify geometric slab growth without arbitrary caps.
        var growingTargets = new List<GpuTextureHandle>();
        for (int i = 0; i < 6; i++)
        {
            var big = device.CreatePlacedTexture(new(512, 512, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            Assert.True(device.IsResourcePlaced(big));
            device.ClearColor(big, new NumericsVector4(0.25f, 0.75f, 0.5f, 1f));
            growingTargets.Add(big);
        }
        var grownStats = device.CaptureMemoryAndAliasingStats();
        Assert.True(grownStats.ActiveHeapBytes > 2L * 1024 * 1024);
        Assert.True(grownStats.UsedPlacedBytes > 0);
        var lastBigPx = device.ReadPixels(growingTargets[^1], 512, 512, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(new byte[] { 64, 191, 128, 255 }, lastBigPx[..4]);

        // Destroy alternating items to create holes, then destroy all and verify coalescing + empty heap return.
        for (int i = 0; i < placedTextures.Count; i += 2) device.DestroyTexture(placedTextures[i]);
        for (int i = 0; i < placedBuffers.Count; i += 2) device.DestroyBuffer(placedBuffers[i]);
        device.SubmitOffscreenFrame();
        _ = device.ReadPixels(placedTextures[1], 128, 128, PreviewTextureFormat.Rgba8Unorm);
        device.PollDeferredDestructions();

        var midFrag = device.QueryFragmentationMetrics();
        Assert.True(midFrag.FreeSpanCount >= 1);

        for (int i = 1; i < placedTextures.Count; i += 2) device.DestroyTexture(placedTextures[i]);
        for (int i = 1; i < placedBuffers.Count; i += 2) device.DestroyBuffer(placedBuffers[i]);
        foreach (var big in growingTargets) device.DestroyTexture(big);
        device.DestroyTexture(dsv);
        device.DestroyTexture(uavTex);
        device.DestroyTexture(msaa);

        // Drain the fence so every retired placement interval returns and coalesces.
        var drainTarget = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        device.ClearColor(drainTarget, NumericsVector4.One);
        _ = device.ReadPixels(drainTarget, 4, 4, PreviewTextureFormat.Rgba8Unorm);
        device.DestroyTexture(drainTarget);
        device.PollDeferredDestructions();
        _ = device.TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive);

        var finalStats = device.CaptureMemoryAndAliasingStats();
        Assert.Equal(0L, finalStats.ActiveHeapBytes);
        Assert.Equal(0.0, finalStats.FragmentationRatio);
        Assert.True(device.AutoReclaimedHeapCount > 0 || device.QueryFragmentationMetrics().SlabCount == 0);
        device.ValidateMessages();
        output.WriteLine($"software={software}, placed={device.PlacedAllocationCount}, skippedAliasing={device.SkippedAliasingBarriers}, autoReclaimedHeaps={device.AutoReclaimedHeapCount}, peakHeap={grownStats.ActiveHeapBytes}");
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void TightAlignmentProbeGpuUploadPolicyAndResidencyRecovery(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        using var env = new EnvScope(("ASSETSTUDIO_D3D12_HEAP_BYTES", null), ("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0"));
        using var device = new Device(forceSoftware: software, frameCount: 2);

        // Tight alignment probe must never throw on older inbox runtimes and must report consistent tier/support.
        bool tightSupported = device.TightAlignmentSupported;
        int tightTier = device.TightAlignmentTier;
        Assert.Equal(tightSupported, tightTier > 0);
        Assert.Equal(tightSupported, device.TightAlignmentEnabled);

        // Verify real GetResourceAllocationInfo across buffers, small textures, RTs, DSVs, and UAV textures.
        var smallBuf = device.QueryResourceAllocationInfo(
            new Device.ResourceDesc { Dimension = 1, Width = 256, Height = 1, DepthOrArray = 1, Mips = 1, Samples = 1, Layout = 1 },
            allowTightAlignment: true);
        Assert.True(smallBuf.SizeBytes > 0 && smallBuf.Alignment > 0 && (smallBuf.Alignment & (smallBuf.Alignment - 1)) == 0);
        if (tightSupported)
            Assert.True(smallBuf.Alignment < 65536);

        var smallTex = device.QueryResourceAllocationInfo(
            new Device.ResourceDesc { Dimension = 3, Width = 16, Height = 16, DepthOrArray = 1, Mips = 1, Format = 28, Samples = 1 },
            allowTightAlignment: true);
        Assert.True(smallTex.SizeBytes > 0 && smallTex.SizeBytes <= 65536);
        Assert.True(smallTex.Alignment is 4096 or 65536);

        var rtInfo = device.QueryResourceAllocationInfo(
            new Device.ResourceDesc { Dimension = 3, Width = 256, Height = 256, DepthOrArray = 1, Mips = 1, Format = 28, Samples = 1, Flags = 1 },
            allowTightAlignment: true);
        Assert.True(rtInfo.SizeBytes >= 256 * 256 * 4);
        Assert.True(rtInfo.Alignment >= 65536);

        var dsvInfo = device.QueryResourceAllocationInfo(
            new Device.ResourceDesc { Dimension = 3, Width = 256, Height = 256, DepthOrArray = 1, Mips = 1, Format = 39, Samples = 1, Flags = 2 },
            allowTightAlignment: true);
        Assert.True(dsvInfo.SizeBytes >= 256 * 256 * 4);
        Assert.True(dsvInfo.Alignment >= 65536);

        // GPU Upload Heap Policy validation.
        Assert.Equal(2, device.SelectDynamicUploadHeapType(65536, highFrequency: false));
        int expectedHighFreqHeap = device.GpuUploadHeapPolicyActive && !device.Hardware.Uma ? 5 : 2;
        Assert.Equal(expectedHighFreqHeap, device.SelectDynamicUploadHeapType(65536, highFrequency: true));
        if (software)
            Assert.Equal(2, device.SelectDynamicUploadHeapType(65536, highFrequency: true));
        else if (expectedHighFreqHeap == 5)
        {
            device.SetLocalBudgetLimit(1024);
            try
            {
                Assert.Equal(2, device.SelectDynamicUploadHeapType(65536, highFrequency: true));
            }
            finally { device.SetLocalBudgetLimit(null); }
        }

        // Residency management: Evict cold placed heap, recover via EnqueueMakeResident + MakeResident, verify intact rendering.
        var placedRt = device.CreatePlacedTexture(new(64, 64, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        Assert.True(device.IsResourcePlaced(placedRt));
        device.ClearColor(placedRt, new NumericsVector4(0f, 0.5f, 1f, 1f));

        // In-flight / active-recording placed heap must NEVER be evicted before submission & fence completion.
        Assert.False(device.EvictHeapForResource(placedRt));
        Assert.Equal(0, device.EvictedHeapCount);

        // Verify immutable constant buffer placed allocations enforce mandatory 256-byte CBV alignment.
        var placedCb1 = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: false);
        var placedCb2 = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: false);
        Assert.True(device.IsResourcePlaced(placedCb1));
        Assert.True(device.IsResourcePlaced(placedCb2));
        Assert.Equal(0L, device.GetResourcePlacementInfo(placedCb1.Id).Offset % 256);
        Assert.Equal(0L, device.GetResourcePlacementInfo(placedCb2.Id).Offset % 256);
        device.DestroyBuffer(placedCb1);
        device.DestroyBuffer(placedCb2);

        byte[] beforeEvict = device.ReadPixels(placedRt, 64, 64, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(new byte[] { 0, 128, 255, 255 }, beforeEvict[..4]);

        Assert.True(device.EvictHeapForResource(placedRt));
        Assert.True(device.EvictedHeapCount >= 1);
        Assert.True(device.ResidencyEvictions >= 1);

        Assert.True(device.MakeResourceResident(placedRt, preferAsync: true));
        Assert.Equal(0, device.EvictedHeapCount);
        Assert.True(device.ResidencyMakeResidentCalls >= 1);
        if (device.SupportsEnqueueMakeResident)
            Assert.True(device.ResidencyAsyncMakeResidentCalls >= 1);

        device.ClearColor(placedRt, new NumericsVector4(1f, 0.25f, 0f, 1f));
        byte[] afterAsyncRestore = device.ReadPixels(placedRt, 64, 64, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(new byte[] { 255, 64, 0, 255 }, afterAsyncRestore[..4]);

        // Verify synchronous MakeResident fallback path too.
        Assert.True(device.EvictColdHeaps(minIdleSubmissions: 0) >= 1);
        Assert.True(device.EvictedHeapCount >= 1);
        Assert.True(device.EnsureAllHeapsResident(preferAsync: false) >= 1);
        Assert.Equal(0, device.EvictedHeapCount);

        device.ClearColor(placedRt, new NumericsVector4(0.25f, 1f, 0.5f, 1f));
        byte[] afterSyncRestore = device.ReadPixels(placedRt, 64, 64, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(new byte[] { 64, 255, 128, 255 }, afterSyncRestore[..4]);

        device.DestroyTexture(placedRt);
        device.ValidateMessages();
        output.WriteLine($"software={software}, tightSupported={tightSupported} (tier={tightTier}), smallTexAlign={smallTex.Alignment}, gpuUpload={device.GpuUploadHeapSupported}, asyncResidency={device.ResidencyAsyncMakeResidentCalls}");
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void RenderGraphTransientAliasingSharesPhysicalHeapEmitsBarriersAndPreservesHistories(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));

        RunRenderGraphAliasingVerification(software, enhancedBarriers: false, enableAliasing: true);
        RunRenderGraphAliasingVerification(software, enhancedBarriers: false, enableAliasing: false);

        using var probe = new Device(forceSoftware: software);
        if (probe.Hardware.EnhancedBarriers == true)
        {
            RunRenderGraphAliasingVerification(software, enhancedBarriers: true, enableAliasing: true);
        }
    }

    private void RunRenderGraphAliasingVerification(bool software, bool enhancedBarriers, bool enableAliasing)
    {
        using var env = new EnvScope(
            ("ASSETSTUDIO_D3D12_ALIASING", enableAliasing ? "1" : "0"),
            ("ASSETSTUDIO_D3D12_ENHANCED_BARRIERS", enhancedBarriers ? "1" : "0"),
            ("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0"));
        using var device = new Device(forceSoftware: software, frameCount: 2);
        using var graph = new Scene3DRenderGraph(device);

        var vs = D3D11SourceCompiler.Compile(FullscreenVs, "vs_5_0");
        var ps = D3D11SourceCompiler.Compile(SampleAndTintPs, "ps_5_0");
        var pipeline = device.CreateGraphicsPipeline(new(
            new(vs, [], []),
            new(ps, [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            [], 0));

        const int w = 256, h = 256;
        var finalOutput = device.CreateTexture(new(w, h, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));

        var depthDesc = new RenderGraphTextureDesc(w, h, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil | PreviewTextureUsage.ShaderResource);
        var gbufferDesc = new RenderGraphTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var hdrDesc = new RenderGraphTextureDesc(w, h, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var postDesc = new RenderGraphTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource);
        var historyDesc = new RenderGraphTextureDesc(64, 64, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var scratchBufDesc = new RenderGraphBufferDesc(1024, 16, Scene3DGraphBufferKind.ComputeStructured);

        byte[]? frame1HistoryPixels = null;

        for (int frame = 0; frame < 2; frame++)
        {
            graph.BeginFrame();

            var importedFinal = graph.ImportTexture("FinalOutput", finalOutput, new RenderGraphTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
            var temporalHistory = graph.GetOrCreatePersistentTexture("TaaHistoryColor", historyDesc, out bool historyRecreated);
            Assert.Equal(frame == 0, historyRecreated);

            var transientDepth = graph.CreateTransientTexture("SceneDepth", depthDesc);
            var transientGbuffer = graph.CreateTransientTexture("GBufferColor", gbufferDesc);
            var transientHdr = graph.CreateTransientTexture("HdrColor", hdrDesc);
            var transientPost = graph.CreateTransientTexture("PostFxColor", postDesc);
            var transientScratch = graph.CreateTransientBuffer("PostFxScratch", scratchBufDesc);

            // External and persistent temporal history targets must never be aliased.
            Assert.False(graph.IsTextureAliasable(importedFinal));
            Assert.False(graph.IsTextureAliasable(temporalHistory));
            Assert.True(graph.IsTextureAliasable(transientDepth));
            Assert.True(graph.IsTextureAliasable(transientGbuffer));
            Assert.True(graph.IsTextureAliasable(transientHdr));
            Assert.True(graph.IsTextureAliasable(transientPost));
            Assert.True(graph.IsBufferAliasable(transientScratch));

            // Pass 0: write Depth + GBuffer (lifetimes start at 0).
            graph.AddGraphicsPass(
                "DepthAndGBuffer",
                [
                    Scene3DGraphResourceAccess.FromTexture(transientDepth, Scene3DRenderGraphAccess.DepthAttachment),
                    Scene3DGraphResourceAccess.FromTexture(transientGbuffer, Scene3DRenderGraphAccess.ColorAttachment)
                ],
                (ctx, _) =>
                {
                    ctx.Device.ClearDepth(ctx.GetTexture(transientDepth), 0.5f);
                    ctx.Device.ClearColor(ctx.GetTexture(transientGbuffer), new NumericsVector4(1f, 0.25f, 0.5f, 1f));
                });

            // Pass 1: read Depth + GBuffer, write HDR (Depth & GBuffer die at pass 1).
            graph.AddGraphicsPass(
                "LightingHdr",
                [
                    Scene3DGraphResourceAccess.FromTexture(transientDepth, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(transientGbuffer, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(transientHdr, Scene3DRenderGraphAccess.ColorAttachment)
                ],
                (ctx, _) =>
                {
                    var hdrTex = ctx.GetTexture(transientHdr);
                    ctx.Device.ClearColor(hdrTex, default);
                    ctx.Device.SetRenderPass(new(hdrTex, default, pipeline, 0, 0, w, h));
                    ctx.Device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, ctx.GetTexture(transientGbuffer));
                    ctx.Device.DrawVertices(3);
                });

            // Pass 2: read HDR, write PostFx + scratch buffer (aliases physical heap range freed after pass 1!).
            graph.AddGraphicsPass(
                "PostFx",
                [
                    Scene3DGraphResourceAccess.FromTexture(transientHdr, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(transientPost, Scene3DRenderGraphAccess.ColorAttachment),
                    Scene3DGraphResourceAccess.FromBuffer(transientScratch, Scene3DRenderGraphAccess.Write)
                ],
                (ctx, _) =>
                {
                    var postTex = ctx.GetTexture(transientPost);
                    ctx.Device.ClearColor(postTex, default);
                    ctx.Device.SetRenderPass(new(postTex, default, pipeline, 0, 0, w, h));
                    ctx.Device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, ctx.GetTexture(transientHdr));
                    ctx.Device.DrawVertices(3);
                });

            // Pass 3: copy PostFx to FinalOutput and preserve/populate Persistent Temporal History.
            int capturedFrame = frame;
            graph.AddGraphicsPass(
                "FinalAndHistory",
                [
                    Scene3DGraphResourceAccess.FromTexture(transientPost, Scene3DRenderGraphAccess.CopySource),
                    Scene3DGraphResourceAccess.FromTexture(importedFinal, Scene3DRenderGraphAccess.CopyDestination),
                    Scene3DGraphResourceAccess.FromTexture(temporalHistory, capturedFrame == 0 ? Scene3DRenderGraphAccess.ColorAttachment : Scene3DRenderGraphAccess.Read)
                ],
                (ctx, _) =>
                {
                    ctx.Device.CopyColor(ctx.GetTexture(transientPost), ctx.GetTexture(importedFinal), resolveMultisample: false);
                    if (capturedFrame == 0)
                        ctx.Device.ClearColor(ctx.GetTexture(temporalHistory), new NumericsVector4(0.125f, 0.25f, 0.75f, 1f));
                });

            graph.Compile();
            graph.Execute();

            var finalPixels = device.ReadPixels(finalOutput, w, h, PreviewTextureFormat.Rgba8Unorm);
            // Input (1.0, 0.25, 0.5) -> Pass1 (0.5, 0.75, 0.5) -> Pass2 (0.25, 1.0, 0.5) => (64, 255, 128, 255).
            Assert.InRange(finalPixels[0], (byte)62, (byte)66);
            Assert.InRange(finalPixels[1], (byte)253, (byte)255);
            Assert.InRange(finalPixels[2], (byte)126, (byte)130);
            Assert.Equal((byte)255, finalPixels[3]);

            Assert.True(graph.TryGetPersistentTextureHandle("TaaHistoryColor", out var histHandle));
            var historyPixels = device.ReadPixels(histHandle, 64, 64, PreviewTextureFormat.Rgba8Unorm);
            if (frame == 0)
                frame1HistoryPixels = historyPixels;
            else
                Assert.Equal(frame1HistoryPixels, historyPixels);

            if (enableAliasing)
            {
                var stats = device.CaptureMemoryAndAliasingStats();
                Assert.True(stats.PeakTransientVirtualBytes > stats.PeakTransientPhysicalBytes,
                    $"Expected aliasing savings: virtual={stats.PeakTransientVirtualBytes}, physical={stats.PeakTransientPhysicalBytes}");
                Assert.True(stats.AliasingSavedBytes > 0);
                Assert.True(stats.AliasedResourceCount >= 4);
                Assert.True(stats.AliasingBarriersIssued > 0);
                Assert.False(graph.TryGetD3D12AliasingPlacement(temporalHistory, out _));
                Assert.True(graph.TryGetD3D12AliasingPlacement(transientDepth, out var depthPlace));
                Assert.True(graph.TryGetD3D12AliasingPlacement(transientPost, out var postPlace));
                Assert.True(depthPlace.LastPass < postPlace.FirstPass);
            }
            else
            {
                Assert.Empty(graph.D3D12AliasingPlacements);
            }
        }

        // Verify cross-frame UAV texture aliasing across a topology change (works on both HeapTier 1 and HeapTier 2).
        if (enableAliasing)
        {
            var uavDesc = new RenderGraphTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource);
            var uavOtherDesc = new RenderGraphTextureDesc(w, h, PreviewTextureFormat.R32Float,
                PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource);
            graph.BeginFrame();
            var uav1 = graph.CreateTransientTexture("AliasedUav", uavDesc);
            var uavOther = graph.CreateTransientTexture("AliasedUavOther", uavOtherDesc);
            graph.AddComputePass("ClearUavPass", [Scene3DGraphResourceAccess.FromTexture(uav1, Scene3DRenderGraphAccess.Write)],
                (ctx, _) => ctx.Device.ClearComputeOutput(ctx.GetTexture(uav1)));
            graph.AddComputePass("AliasOtherUavAfterFirst", [Scene3DGraphResourceAccess.FromTexture(uavOther, Scene3DRenderGraphAccess.Write)],
                (ctx, _) => ctx.Device.ClearComputeOutput(ctx.GetTexture(uavOther)));
            graph.Compile();
            Assert.True(graph.TryGetD3D12AliasingPlacement(uav1, out var uav1Place));
            Assert.True(graph.TryGetD3D12AliasingPlacement(uavOther, out var uavOtherPlace));
            Assert.Equal(uav1Place.HeapFlags, uavOtherPlace.HeapFlags);
            Assert.Equal(uav1Place.HeapOffsetBytes, uavOtherPlace.HeapOffsetBytes);
            Assert.True(uavOtherPlace.RequiresActivationBarrier);
            graph.Execute();

            // Next frame drops AliasedUavOther so only AliasedUav uses offset 0; cross-frame tracking must still activate it.
            long barriersBeforeTopoChange = device.AliasingBarriersIssued;
            graph.BeginFrame();
            var uav2 = graph.CreateTransientTexture("AliasedUav", uavDesc);
            var out2 = graph.ImportTexture("FinalUavOut2", finalOutput, new RenderGraphTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopyDestination));
            graph.AddComputePass("ClearUavPass2", [Scene3DGraphResourceAccess.FromTexture(uav2, Scene3DRenderGraphAccess.Write)],
                (ctx, _) => ctx.Device.ClearComputeOutput(ctx.GetTexture(uav2)));
            graph.AddGraphicsPass("CopyUavOut2",
                [
                    Scene3DGraphResourceAccess.FromTexture(uav2, Scene3DRenderGraphAccess.CopySource),
                    Scene3DGraphResourceAccess.FromTexture(out2, Scene3DRenderGraphAccess.CopyDestination)
                ],
                (ctx, _) => ctx.Device.CopyColor(ctx.GetTexture(uav2), ctx.GetTexture(out2), resolveMultisample: false));
            graph.Compile();
            Assert.True(graph.TryGetD3D12AliasingPlacement(uav2, out var uav2Place));
            Assert.True(uav2Place.RequiresActivationBarrier);
            Assert.Equal(uavOtherPlace.PhysicalResourceId, uav2Place.PredecessorResourceId);
            graph.Execute();
            Assert.True(device.AliasingBarriersIssued > barriersBeforeTopoChange);
            Assert.Equal(new byte[] { 0, 0, 0, 0 }, device.ReadPixels(finalOutput, w, h, PreviewTextureFormat.Rgba8Unorm)[..4]);
        }

        // Verify cross-queue async lifetime extension prevents concurrent aliasing even when raw intervals are disjoint.
        if (enableAliasing)
        {
            graph.ConfigureVulkanQueueTopology(new(0u, 1u, HasAsyncComputeQueueOnDevice: true, TotalQueueFamilies: 2u, ComputeCapableQueueCount: 2u));
            graph.BeginFrame();
            var a = graph.CreateTransientTexture("AsyncScratch", gbufferDesc);
            var c = graph.CreateTransientTexture("AsyncChainOutput", gbufferDesc);
            var b = graph.CreateTransientTexture("ConcurrentGfx", gbufferDesc);
            var outHandle = graph.ImportTexture("FinalOut", finalOutput, new RenderGraphTextureDesc(w, h, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            // Pass 0 (async): writes a; Pass 1 (async): reads a -> writes c (raw lifetime of a is [0, 1], extended to [0, 3] by join at pass 3!).
            graph.AddComputePass("AsyncProducerA", [Scene3DGraphResourceAccess.FromTexture(a, Scene3DRenderGraphAccess.Write)], null, enableAsyncCompute: true);
            graph.AddComputePass("AsyncConsumerA",
                [
                    Scene3DGraphResourceAccess.FromTexture(a, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(c, Scene3DRenderGraphAccess.Write)
                ], null, enableAsyncCompute: true);
            // Pass 2 (graphics): writes b (raw lifetime [2, 3] is disjoint from a's raw [0, 1]!).
            graph.AddGraphicsPass("ConcurrentMidGfx", [Scene3DGraphResourceAccess.FromTexture(b, Scene3DRenderGraphAccess.ColorAttachment)], null);
            // Pass 3 (graphics): joins on c and reads b.
            graph.AddGraphicsPass("JoinGfx",
                [
                    Scene3DGraphResourceAccess.FromTexture(c, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(b, Scene3DRenderGraphAccess.Read),
                    Scene3DGraphResourceAccess.FromTexture(outHandle, Scene3DRenderGraphAccess.ColorAttachment)
                ], null);
            graph.Compile();
            var rawAndEffA = graph.GetTextureLifetime(a);
            Assert.Equal((0, 1), (rawAndEffA.FirstPass, rawAndEffA.LastPass));
            Assert.True(rawAndEffA.EffectiveLastPass >= 3);
            Assert.True(graph.TryGetD3D12AliasingPlacement(a, out var aPlace));
            Assert.True(graph.TryGetD3D12AliasingPlacement(b, out var bPlace));
            bool bytesOverlap = aPlace.HeapOffsetBytes < bPlace.HeapOffsetBytes + bPlace.SizeBytes &&
                                bPlace.HeapOffsetBytes < aPlace.HeapOffsetBytes + aPlace.SizeBytes;
            Assert.False(bytesOverlap);
            graph.EndFrame();
        }

        device.ClearBindings();
        device.DestroyTexture(finalOutput);
        device.DestroyGraphicsPipeline(pipeline);
        device.ValidateMessages();
        output.WriteLine($"software={software}, enhanced={enhancedBarriers}, aliasing={enableAliasing}, virtual={device.PeakTransientVirtualBytes}, physical={device.PeakTransientPhysicalBytes}, saved={device.AliasingSavedBytes}, barriers={device.AliasingBarriersIssued}");
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public async Task PipelineLibraryDefaultPersistenceMultiProcessInvalidationCorruptionAndAsyncDedup(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        // Verify env var resolution semantics.
        Assert.Equal(Device.DefaultPipelineLibraryDirectory, Device.ResolvePipelineLibraryDirectory(null, out bool disabledNull, out bool defaultNull));
        Assert.False(disabledNull);
        Assert.True(defaultNull);
        Assert.Null(Device.ResolvePipelineLibraryDirectory("0", out bool disabledZero, out _));
        Assert.True(disabledZero);
        Assert.Null(Device.ResolvePipelineLibraryDirectory("off", out bool disabledOff, out _));
        Assert.True(disabledOff);
        Assert.Null(Device.ResolvePipelineLibraryDirectory("none", out bool disabledNone, out _));
        Assert.True(disabledNone);

        // Verify rich identity distinguishes adapter, vendor, device, driver, runtime, and root schema.
        var idBase = Device.LibraryIdentity(100, 0x1002, 0x7480, "32.0.1.0", false, 0x68, 2, "D3D12Core:1.615", 2);
        Assert.NotEqual(idBase, Device.LibraryIdentity(100, 0x10DE, 0x7480, "32.0.1.0", false, 0x68, 2, "D3D12Core:1.615", 2));
        Assert.NotEqual(idBase, Device.LibraryIdentity(100, 0x1002, 0x7481, "32.0.1.0", false, 0x68, 2, "D3D12Core:1.615", 2));
        Assert.NotEqual(idBase, Device.LibraryIdentity(100, 0x1002, 0x7480, "32.0.2.0", false, 0x68, 2, "D3D12Core:1.615", 2));
        Assert.NotEqual(idBase, Device.LibraryIdentity(100, 0x1002, 0x7480, "32.0.1.0", false, 0x68, 2, "D3D12Core:1.616", 2));
        Assert.NotEqual(idBase, Device.LibraryIdentity(100, 0x1002, 0x7480, "32.0.1.0", false, 0x68, 2, "D3D12Core:1.615", 3));

        // Verify per-stage bytecode digest caching avoids re-hashing on PSO variant misses and updates on new bytecode.
        var vsBytes = D3D11SourceCompiler.Compile(FullscreenVs, "vs_5_0");
        var psRedBytes = D3D11SourceCompiler.Compile(SolidColorRedPs, "ps_5_0");
        var psCyanBytes = D3D11SourceCompiler.Compile(SolidColorCyanPs, "ps_5_0");
        var uniqueVsCopy = (byte[])vsBytes.Clone();
        var digestFirst = Device.GetStageDigest(uniqueVsCopy, out bool firstWasCached);
        Assert.False(firstWasCached);
        var digestSecond = Device.GetStageDigest(uniqueVsCopy, out bool secondWasCached);
        Assert.True(secondWasCached);
        Assert.Equal(digestFirst, digestSecond);

        var sigDigest = ShaderContentDigest.Compute("root"u8);
        var descRed = new PreviewGraphicsPipelineDesc(
            new(uniqueVsCopy, [], []), new(psRedBytes, [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off }, [], 0);
        var descCyan = descRed with { Fragment = new(psCyanBytes, [], []) };
        var keyR8 = Device.GraphicsKey(descRed, sigDigest, Device.MakeAttachmentKey(PreviewTextureFormat.Rgba8Unorm));
        var keyHdr = Device.GraphicsKey(descRed, sigDigest, Device.MakeAttachmentKey(PreviewTextureFormat.Rgba16Float));
        var keyCyan = Device.GraphicsKey(descCyan, sigDigest, Device.MakeAttachmentKey(PreviewTextureFormat.Rgba8Unorm));
        Assert.NotEqual(keyR8, keyHdr);
        Assert.NotEqual(keyR8, keyCyan);

        var cacheDir = Directory.CreateTempSubdirectory("assetstudio-d3d12-pso-suite-");
        try
        {
            using var route = GraphicsRouting.Push(new GraphicsRoute(
                ShaderPreviewBackendKind.Direct3D12,
                ShaderTranslationPolicy.Compatibility,
                RequestedBackend: ShaderPreviewBackendKind.Direct3D12));

            // Explicitly disabled via env var.
            using (new EnvScope(("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0")))
            using (var disabled = new Device(forceSoftware: software))
            {
                var p = disabled.CreateGraphicsPipeline(descRed);
                var rt = disabled.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                disabled.SetRenderPass(new(rt, default, p, 0, 0, 4, 4));
                disabled.DrawVertices(3);
                Assert.Equal(new byte[] { 255, 0, 0, 255 }, disabled.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);
                Assert.False(disabled.PipelineLibraryActive);
                disabled.DestroyGraphicsPipeline(p);
                disabled.DestroyTexture(rt);
                disabled.ValidateMessages();
            }

            using var probe = new Device(forceSoftware: software);
            if (!probe.SupportsPipelineLibrary)
            {
                Assert.Throws<NotSupportedException>(() => probe.OpenPipelineLibrary(cacheDir.FullName));
                return;
            }

            // Cold start -> save to disk.
            using (var cold = new Device(probe.AdapterLuid, software))
            {
                cold.OpenPipelineLibrary(cacheDir.FullName);
                Assert.False(cold.PipelineLibraryIsReadOnly);
                var p = cold.CreateGraphicsPipeline(descRed);
                var rt = cold.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                cold.SetRenderPass(new(rt, default, p, 0, 0, 4, 4));
                cold.DrawVertices(3);
                Assert.Equal(new byte[] { 255, 0, 0, 255 }, cold.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);
                Assert.Equal(0L, cold.PipelineLibraryHits);
                Assert.Equal(1L, cold.PipelineCreations);
                cold.DestroyGraphicsPipeline(p);
                cold.DestroyTexture(rt);
                cold.ValidateMessages();
            }
            Assert.Single(cacheDir.GetFiles("*.pso"));
            Assert.Empty(cacheDir.GetFiles("*.tmp"));

            // Warm start + multi-process coexistence (second device opens read-only while writer holds lock) + live material edit.
            using (var writer = new Device(probe.AdapterLuid, software))
            {
                writer.OpenPipelineLibrary(cacheDir.FullName, allowReadOnlyFallback: false);
                Assert.False(writer.PipelineLibraryIsReadOnly);

                using (var reader = new Device(probe.AdapterLuid, software))
                {
                    reader.OpenPipelineLibrary(cacheDir.FullName, allowReadOnlyFallback: true);
                    Assert.True(reader.PipelineLibraryIsReadOnly);
                    var p = reader.CreateGraphicsPipeline(descRed);
                    var rt = reader.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                    reader.SetRenderPass(new(rt, default, p, 0, 0, 4, 4));
                    reader.DrawVertices(3);
                    Assert.Equal(new byte[] { 255, 0, 0, 255 }, reader.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);
                    Assert.Equal(1L, reader.PipelineLibraryHits);
                    Assert.Equal(0L, reader.PipelineCreations);
                    reader.DestroyGraphicsPipeline(p);
                    reader.DestroyTexture(rt);
                    reader.ValidateMessages();
                }

                // Live material edit on writer compiles new cyan shader alongside cached red shader.
                var pRed = writer.CreateGraphicsPipeline(descRed);
                var pCyan = writer.CreateGraphicsPipeline(descCyan);
                var rtW = writer.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                writer.SetRenderPass(new(rtW, default, pRed, 0, 0, 4, 4));
                writer.DrawVertices(3);
                Assert.Equal(new byte[] { 255, 0, 0, 255 }, writer.ReadPixels(rtW, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);
                writer.SetRenderPass(new(rtW, default, pCyan, 0, 0, 4, 4));
                writer.DrawVertices(3);
                Assert.Equal(new byte[] { 0, 255, 255, 255 }, writer.ReadPixels(rtW, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);
                Assert.Equal(1L, writer.PipelineLibraryHits);
                Assert.Equal(1L, writer.PipelineCreations);
                writer.DestroyGraphicsPipeline(pRed);
                writer.DestroyGraphicsPipeline(pCyan);
                writer.DestroyTexture(rtW);
                writer.ValidateMessages();
            }

            // Simulated driver-version change invalidation (distinct identity file -> clean cold miss).
            using (var upgradedDriver = new Device(probe.AdapterLuid, software))
            {
                upgradedDriver.OpenPipelineLibrary(cacheDir.FullName, allowReadOnlyFallback: false, driverVersionOverride: "99.88.77.66");
                var p = upgradedDriver.CreateGraphicsPipeline(descRed);
                var rt = upgradedDriver.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                upgradedDriver.SetRenderPass(new(rt, default, p, 0, 0, 4, 4));
                upgradedDriver.DrawVertices(3);
                Assert.Equal(new byte[] { 255, 0, 0, 255 }, upgradedDriver.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);
                Assert.Equal(0L, upgradedDriver.PipelineLibraryHits);
                Assert.Equal(1L, upgradedDriver.PipelineCreations);
                upgradedDriver.DestroyGraphicsPipeline(p);
                upgradedDriver.DestroyTexture(rt);
                upgradedDriver.ValidateMessages();
            }
            Assert.Equal(2, cacheDir.GetFiles("*.pso").Length);

            // Corrupt cache file auto-recovery (flipped checksum + truncated blob must never crash).
            foreach (var file in cacheDir.GetFiles("*.pso"))
            {
                byte[] corrupt = File.ReadAllBytes(file.FullName);
                corrupt[0] ^= 0xFF;
                File.WriteAllBytes(file.FullName, corrupt[..Math.Min(corrupt.Length, 128)]);
            }
            using (var recovered = new Device(probe.AdapterLuid, software))
            {
                recovered.OpenPipelineLibrary(cacheDir.FullName);
                Assert.NotNull(recovered.PipelineLibraryDiagnostic);
                var p = recovered.CreateGraphicsPipeline(descRed);
                var rt = recovered.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                recovered.SetRenderPass(new(rt, default, p, 0, 0, 4, 4));
                recovered.DrawVertices(3);
                Assert.Equal(new byte[] { 255, 0, 0, 255 }, recovered.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);
                Assert.Equal(0L, recovered.PipelineLibraryHits);
                recovered.DestroyGraphicsPipeline(p);
                recovered.DestroyTexture(rt);
                recovered.ValidateMessages();
            }

            // Deduplicated background async PSO preparation (SingleFlight).
            var asyncDir = Directory.CreateTempSubdirectory("assetstudio-d3d12-async-pso-");
            try
            {
                using var asyncDevice = new Device(probe.AdapterLuid, software);
                asyncDevice.OpenPipelineLibrary(asyncDir.FullName);
                var asyncPipeline = asyncDevice.CreateGraphicsPipeline(descCyan);
                var key = Device.MakeAttachmentKey(PreviewTextureFormat.Rgba8Unorm);

                Task<bool>[] concurrent = new Task<bool>[8];
                for (int i = 0; i < concurrent.Length; i++)
                    concurrent[i] = asyncDevice.PrepareGraphicsPipelineAsync(asyncPipeline, key);
                bool[] outcomes = await Task.WhenAll(concurrent);
                Assert.All(outcomes, Assert.True);
                Assert.Equal(1L, asyncDevice.AsyncPipelineCompilations);
                Assert.True(asyncDevice.AsyncPipelineDeduplicatedRequests + asyncDevice.AsyncPipelineCacheHits >= 7L);

                Assert.True(asyncDevice.TryAdoptPreparedGraphicsPipeline(asyncPipeline, key));
                var rt = asyncDevice.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                asyncDevice.SetRenderPass(new(rt, default, asyncPipeline, 0, 0, 4, 4));
                asyncDevice.DrawVertices(3);
                Assert.Equal(new byte[] { 0, 255, 255, 255 }, asyncDevice.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);
                asyncDevice.DestroyGraphicsPipeline(asyncPipeline);
                asyncDevice.DestroyTexture(rt);
                asyncDevice.ValidateMessages();
            }
            finally { asyncDir.Delete(recursive: true); }
        }
        finally { cacheDir.Delete(recursive: true); }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void AcceleratedDxgiPresentationAutoSelectionFallbackSlotRecyclingAndZeroLeaks(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        using (new EnvScope(("ASSETSTUDIO_D3D12_PRESENT", "invalid-mode")))
        {
            Assert.Throws<ArgumentException>(() => new Device(forceSoftware: software));
        }

        // Explicit readback override always selects readback on both hardware and WARP.
        using (new EnvScope(("ASSETSTUDIO_D3D12_PRESENT", "readback"), ("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0")))
        using (var explicitReadback = new Device(forceSoftware: software, frameCount: 2))
        {
            Assert.Equal(Device.PresentTransportMode.Readback, explicitReadback.PresentMode);
            Assert.False(explicitReadback.UsesCompositionBridge);
            Assert.False(explicitReadback.TryEnsureCompositionBridgeAvailable(out var reason));
            Assert.NotNull(reason);
        }

        // Default auto mode: selects accelerated DXGI on hardware and cleanly falls back to readback on WARP.
        using var env = new EnvScope(("ASSETSTUDIO_D3D12_PRESENT", null), ("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0"));
        using var device = new Device(forceSoftware: software, frameCount: 3);
        Assert.Equal(Device.PresentTransportMode.Auto, device.PresentMode);

        if (software)
        {
            Assert.False(device.UsesCompositionBridge);
            Assert.False(device.TryEnsureCompositionBridgeAvailable(out var warpReason));
            Assert.NotNull(warpReason);
            Assert.True(device.ReadbackFallbackCount >= 1);

            var readback = new SceneFrameReadback(device);
            Assert.Null(readback.CompositionGeneration);
            var target = device.CreateTexture(new(17, 9, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            device.ClearColor(target, new NumericsVector4(0.25f, 0.5f, 1f, 1f));
            var transferId = new ViewportTransferId(1, 1, 17, 9);
            readback.BeginViewportTransfer(transferId);
            _ = readback.AcquireViewportIndices();
            byte[] queued = readback.CompletePresentation(target, 17, 9, readback: true, reuse: true);
            byte[]? returned = readback.EndViewportTransfer();
            Assert.Same(queued, returned);
            // Force fence completion before collecting.
            _ = device.ReadPixels(target, 17, 9, PreviewTextureFormat.Rgba8Unorm);
            Assert.True(readback.CollectViewport(transferId, queued, discard: false));
            Assert.Equal(new byte[] { 64, 128, 255, 255 }, queued[..4]);
            device.DestroyTexture(target);
        }
        else
        {
            Assert.True(device.UsesCompositionBridge);
            Assert.True(device.TryEnsureCompositionBridgeAvailable(out var hwReason));
            Assert.Null(hwReason);

            var readback = new SceneFrameReadback(device);
            Assert.Equal(device.Generation, readback.CompositionGeneration);

            // Present across resizes and verify accelerated latency metrics & zero _unsignaled drift.
            var small = device.CreateTexture(new(19, 11, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            var larger = device.CreateTexture(new(33, 17, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            device.ClearColor(small, new NumericsVector4(1f, 0.5f, 0f, 1f));
            var id1 = new ViewportTransferId(1, 1, 19, 11);
            readback.BeginViewportTransfer(id1);
            var cov1 = readback.AcquireViewportIndices();
            Assert.NotNull(cov1);
            byte[] px1 = readback.CompletePresentation(small, 19, 11, readback: true, reuse: true);
            Assert.Empty(px1);
            var frame1 = new Scene3DShaderFrame(19, 11, px1, [], cov1!, IsUnifiedSceneFrame: true);
            readback.AttachComposition(frame1);
            Assert.Null(readback.EndViewportTransfer());
            Assert.NotNull(frame1.D3D12Composition);
            try
            {
                Assert.Equal(new byte[] { 255, 128, 0, 255 }, device.InspectComposition(frame1.D3D12Composition!)[..4]);
            }
            finally { frame1.D3D12Composition!.Return(); }

            device.ClearColor(larger, new NumericsVector4(0f, 1f, 0.25f, 1f));
            var loan2 = device.ComposeViewport(larger, new(2, 2, 33, 17));
            try
            {
                Assert.Equal(new byte[] { 0, 255, 64, 255 }, device.InspectComposition(loan2)[..4]);
            }
            finally { loan2.Return(); }

            var stats = device.CapturePresentationStats();
            Assert.Equal(2L, stats.AcceleratedPresentCount);
            Assert.True(stats.LastComposeMilliseconds >= 0);
            Assert.True(stats.AverageComposeMilliseconds >= 0);

            device.DestroyTexture(small);
            device.DestroyTexture(larger);
        }

        // Verify TransferSlot readback recycling on fast discards & cancellations without immediate destruction churn.
        var rtResize1 = device.CreateTexture(new(25, 13, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        var rtResize2 = device.CreateTexture(new(31, 15, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        device.ClearColor(rtResize1, new NumericsVector4(1f, 0f, 0f, 1f));
        var v1 = new ViewportTransferId(10, 1, 25, 13);
        device.QueueViewport(rtResize1, v1);
        Assert.True(device.CollectViewport(v1, default, discard: true));

        device.ClearColor(rtResize1, new NumericsVector4(0f, 1f, 0f, 1f));
        device.QueueViewport(rtResize1, new ViewportTransferId(10, 2, 25, 13));
        device.CancelViewport();

        // Wait for prior fences, then queue at matching & larger sizes and collect exact pixels.
        _ = device.ReadPixels(rtResize1, 25, 13, PreviewTextureFormat.Rgba8Unorm);
        device.ClearColor(rtResize2, new NumericsVector4(0f, 0.5f, 1f, 1f));
        var v3 = new ViewportTransferId(11, 1, 31, 15);
        device.QueueViewport(rtResize2, v3);
        _ = device.ReadPixels(rtResize2, 31, 15, PreviewTextureFormat.Rgba8Unorm);
        byte[] collected = new byte[31 * 15 * 4];
        Assert.True(device.CollectViewport(v3, collected, discard: false));
        Assert.Equal(new byte[] { 0, 128, 255, 255 }, collected[..4]);
        Assert.True(device.DiscardedTransferSlots >= 2);
        Assert.True(device.RecycledTransferSlots >= 1);
        Assert.Equal(0, device.PendingRecycledTransferSlots);

        device.DestroyTexture(rtResize1);
        device.DestroyTexture(rtResize2);
        _ = device.TrimUnusedMemory(GpuMemoryTrimLevel.Aggressive);
        Assert.Equal(0L, device.CaptureDetailedMemoryMetrics().StagingBuffersBytes);

        device.ValidateMessages();
        if (Environment.GetEnvironmentVariable("ASSETSTUDIO_D3D12_LIVE_REPORT") == "1")
        {
            device.CollectLiveObjectsOnClose = true;
            device.Dispose();
            Assert.Equal(0, device.LiveDeviceChildren);
        }
        output.WriteLine($"software={software}, usesBridge={device.UsesCompositionBridge}, accelPresents={device.AcceleratedPresentCount}, recycledSlots={device.RecycledTransferSlots}, discardedSlots={device.DiscardedTransferSlots}");
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public async Task AsyncPsoProductionWarmupInFlightDedupFailureCacheAndMakeStateFallback(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));

        var vsBytes = D3D11SourceCompiler.Compile(FullscreenVs, "vs_5_0");
        var psCyanBytes = D3D11SourceCompiler.Compile(SolidColorCyanPs, "ps_5_0");
        var psRedBytes = D3D11SourceCompiler.Compile(SolidColorRedPs, "ps_5_0");

        // In-flight async PSO race deduplication: ResolveGraphicsPso awaits active background compile instead of compiling twice.
        using (new EnvScope(("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0")))
        using (var dedupDevice = new Device(forceSoftware: software, frameCount: 2))
        {
            var desc = new PreviewGraphicsPipelineDesc(
                new(vsBytes, [], []),
                new(psCyanBytes, [], []),
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                [], 0);
            var pipeline = dedupDevice.CreateGraphicsPipeline(desc);
            var rt = dedupDevice.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            var attachKey = Device.MakeAttachmentKey(PreviewTextureFormat.Rgba8Unorm);

            using var enteredBg = new ManualResetEventSlim(false);
            using var releaseBg = new ManualResetEventSlim(false);
            dedupDevice.TestBeforeBackgroundPsoCompile = _ =>
            {
                enteredBg.Set();
                releaseBg.Wait(TimeSpan.FromSeconds(5));
            };

            var bgTask = dedupDevice.PrepareGraphicsPipelineAsync(pipeline, attachKey);
            Assert.True(enteredBg.Wait(TimeSpan.FromSeconds(5)), "Background PSO worker did not start in time.");

            var releaseTask = Task.Run(() =>
            {
                Thread.Sleep(20);
                releaseBg.Set();
            });

            dedupDevice.SetRenderPass(new(rt, default, pipeline, 0, 0, 4, 4));
            dedupDevice.DrawVertices(3);
            await releaseTask;
            bool bgOutcome = await bgTask;

            Assert.True(bgOutcome);
            Assert.Equal(1L, dedupDevice.SyncAwaitedAsyncPsos);
            Assert.Equal(1L, dedupDevice.AsyncPipelineCompilations);
            Assert.Equal(1L, dedupDevice.PipelineCreations);
            Assert.Equal(new byte[] { 0, 255, 255, 255 }, dedupDevice.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);

            dedupDevice.TestBeforeBackgroundPsoCompile = null;
            dedupDevice.DestroyTexture(rt);
            dedupDevice.DestroyGraphicsPipeline(pipeline);
            dedupDevice.ValidateMessages();
        }

        // Synchronous MakeState direct CreateGraphicsPipelineState fallback when PipelineLibrary.Load fails.
        var fallbackDir = Directory.CreateTempSubdirectory("assetstudio-d3d12-load-fallback-");
        try
        {
            using var probe = new Device(forceSoftware: software);
            if (probe.SupportsPipelineLibrary)
            {
                var descRed = new PreviewGraphicsPipelineDesc(
                    new(vsBytes, [], []),
                    new(psRedBytes, [], []),
                    new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                    [], 0);
                using (var seed = new Device(probe.AdapterLuid, software))
                {
                    seed.OpenPipelineLibrary(fallbackDir.FullName);
                    var p = seed.CreateGraphicsPipeline(descRed);
                    var rt = seed.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                    seed.SetRenderPass(new(rt, default, p, 0, 0, 4, 4));
                    seed.DrawVertices(3);
                    _ = seed.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm);
                    seed.DestroyTexture(rt);
                    seed.DestroyGraphicsPipeline(p);
                    seed.ValidateMessages();
                }

                using (var fallbackDev = new Device(probe.AdapterLuid, software))
                {
                    fallbackDev.OpenPipelineLibrary(fallbackDir.FullName);
                    fallbackDev.TestForcePipelineLibraryLoadFailure = true;
                    var p = fallbackDev.CreateGraphicsPipeline(descRed);
                    var rt = fallbackDev.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                    fallbackDev.SetRenderPass(new(rt, default, p, 0, 0, 4, 4));
                    fallbackDev.DrawVertices(3);
                    Assert.Equal(1L, fallbackDev.PipelineLibraryLoadFallbacks);
                    Assert.Equal(0L, fallbackDev.PipelineLibraryHits);
                    Assert.Equal(1L, fallbackDev.PipelineCreations);
                    Assert.Equal(new byte[] { 255, 0, 0, 255 }, fallbackDev.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);
                    fallbackDev.DestroyTexture(rt);
                    fallbackDev.DestroyGraphicsPipeline(p);
                    fallbackDev.ValidateMessages();
                }
            }
        }
        finally { fallbackDir.Delete(recursive: true); }

        // Production Scene3D async PSO warm-up: schedules on AddMaterial with zero disk writes during navigation.
        var warmupDir = Directory.CreateTempSubdirectory("assetstudio-d3d12-scene-warmup-");
        try
        {
            using (new EnvScope(("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", warmupDir.FullName)))
            {
                using var sceneDev = new Device(forceSoftware: software, frameCount: 2);
                using var sr = new ShaderPreviewRenderer.SceneRenderer(sceneDev);
                const string matVs = "float4 main(float3 pos : POSITION) : SV_Position { return float4(pos.xy, 0.5, 1.0); }";
                const string matPs = "float4 main() : SV_Target { return float4(0.25, 0.75, 0.5, 1.0); }";
                var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true, Blend = false };
                var pass = new LegacyShaderPreviewPass(
                    "AsyncWarmupTestMat", "Main", "Always", [], state,
                    new ShaderPreviewStage(D3D11SourceCompiler.Compile(matVs, "vs_5_0"), [], []),
                    new ShaderPreviewStage(D3D11SourceCompiler.Compile(matPs, "ps_5_0"), [], []));
                var draw = new ShaderPreviewDraw(pass, new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One));
                var scene = new ShaderPreviewScene(
                    ShaderName: "AsyncWarmupTestMat",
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

                sr.AddMaterial(1, scene);
                Assert.True(sr.D3D12AsyncPsoWarmupScheduled >= 1L);

                // Wait briefly for the background worker to finish compiling and verify zero disk .pso writes during navigation.
                var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
                while (sceneDev.AsyncPipelineCompilations == 0 && DateTime.UtcNow < deadline)
                    await Task.Delay(10);
                Assert.True(sceneDev.AsyncPipelineCompilations >= 1L);
                Assert.Empty(warmupDir.GetFiles("*.pso"));
                sceneDev.ValidateMessages();
            }
        }
        finally { warmupDir.Delete(recursive: true); }

        // Deterministic failure cache for DXC compilation: repeats fail immediately without re-invoking DXC, revision bump retries, cancellation is never cached.
        if (D3D12ShaderCompiler.IsAvailable)
        {
            string brokenHlsl = $"float4 main() : SV_Target {{ return missing_symbol_{Guid.NewGuid():N}; }}";
            long hitsBefore = D3D12ShaderCompiler.FailureCacheHits;
            long storesBefore = D3D12ShaderCompiler.FailureCacheStores;

            using var cancelledCts = new CancellationTokenSource();
            cancelledCts.Cancel();
            Assert.ThrowsAny<OperationCanceledException>(() =>
                D3D12ShaderCompiler.Compile(brokenHlsl, "main", ShaderPreviewProgramKind.Pixel, 0x60, cancelledCts.Token));
            Assert.Equal(storesBefore, D3D12ShaderCompiler.FailureCacheStores);

            Assert.Throws<InvalidDataException>(() =>
                D3D12ShaderCompiler.Compile(brokenHlsl, "main", ShaderPreviewProgramKind.Pixel, 0x60, CancellationToken.None));
            Assert.True(D3D12ShaderCompiler.FailureCacheStores > storesBefore);

            Assert.Throws<InvalidDataException>(() =>
                D3D12ShaderCompiler.Compile(brokenHlsl, "main", ShaderPreviewProgramKind.Pixel, 0x60, CancellationToken.None));
            Assert.True(D3D12ShaderCompiler.FailureCacheHits > hitsBefore);

            long hitsAfterCached = D3D12ShaderCompiler.FailureCacheHits;
            _ = D3D12ShaderCompiler.AdvanceFailureCacheRevision();
            Assert.Throws<InvalidDataException>(() =>
                D3D12ShaderCompiler.Compile(brokenHlsl, "main", ShaderPreviewProgramKind.Pixel, 0x60, CancellationToken.None));
            Assert.Equal(hitsAfterCached, D3D12ShaderCompiler.FailureCacheHits);
        }

        // Deterministic failure cache for D3D12 PSO creation: caches deterministic errors per digest+revision, skips transient OOM, and retries after revision bump.
        using (new EnvScope(("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0")))
        using (var psoFailDev = new Device(forceSoftware: software, frameCount: 2))
        {
            var descFail = new PreviewGraphicsPipelineDesc(
                new(vsBytes, [], []),
                new(psRedBytes, [], []),
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                [], 0);
            var p = psoFailDev.CreateGraphicsPipeline(descFail);
            var rt = psoFailDev.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            psoFailDev.SetRenderPass(new(rt, default, p, 0, 0, 4, 4));

            // Transient OOM must NEVER be cached.
            psoFailDev.TestForcePsoCreationHResult = unchecked((int)0x8007000E);
            Assert.Throws<OutOfMemoryException>(() => psoFailDev.DrawVertices(3));
            Assert.Equal(0L, psoFailDev.PsoFailureCacheStores);

            // Deterministic E_INVALIDARG must be cached; second draw hits cache even after fault clears.
            psoFailDev.TestForcePsoCreationHResult = unchecked((int)0x80070057);
            Assert.Throws<System.Runtime.InteropServices.COMException>(() => psoFailDev.DrawVertices(3));
            Assert.Equal(1L, psoFailDev.PsoFailureCacheStores);

            psoFailDev.TestForcePsoCreationHResult = null;
            Assert.Throws<System.Runtime.InteropServices.COMException>(() => psoFailDev.DrawVertices(3));
            Assert.Equal(1L, psoFailDev.PsoFailureCacheHits);
            Assert.Equal(0L, psoFailDev.PipelineCreations);

            // Advancing revision invalidates cached failure and allows clean compilation + rendering.
            _ = psoFailDev.AdvancePsoFailureCacheRevision();
            psoFailDev.DrawVertices(3);
            Assert.Equal(1L, psoFailDev.PipelineCreations);
            Assert.Equal(new byte[] { 255, 0, 0, 255 }, psoFailDev.ReadPixels(rt, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);

            psoFailDev.DestroyTexture(rt);
            psoFailDev.DestroyGraphicsPipeline(p);
            psoFailDev.ValidateMessages();
        }

        // Deterministic failure cache in SceneRenderer pipeline cache: caches invalid shader errors per revision and retries after invalidation.
        using (new EnvScope(("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0")))
        using (var failDev = new Device(forceSoftware: software, frameCount: 2))
        using (var failSr = new ShaderPreviewRenderer.SceneRenderer(failDev))
        {
            var badState = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.LEqual, ZWrite = true };
            byte[] corruptDxbc = [0x44, 0x58, 0x42, 0x43, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B, 0x0C];
            var badPass = new LegacyShaderPreviewPass(
                "CorruptFragmentBytecode", "Main", "Always", [], badState,
                new ShaderPreviewStage(vsBytes, [], []),
                new ShaderPreviewStage(corruptDxbc, [], []));
            var badDraw = new ShaderPreviewDraw(badPass, new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One));
            var badScene = new ShaderPreviewScene(
                ShaderName: "CorruptFragmentBytecode",
                Geometry: ShaderPreviewGeometry.Plane,
                IsAnimated: false,
                Operations: [badDraw],
                AmbientLinear: NumericsVector3.Zero,
                Lights: [badDraw.Light],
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

            Assert.Throws<InvalidDataException>(() => failSr.AddMaterial(9001, badScene));
            Assert.Equal(1L, failSr.PipelineFailureCacheStores);
            Assert.Throws<InvalidDataException>(() => failSr.AddMaterial(9002, badScene));
            Assert.Equal(1L, failSr.PipelineFailureCacheHits);
            failSr.InvalidatePipelineFailureCache();
            Assert.Throws<InvalidDataException>(() => failSr.AddMaterial(9003, badScene));
            Assert.Equal(1L, failSr.PipelineFailureCacheHits);
            Assert.Equal(2L, failSr.PipelineFailureCacheStores);
            failDev.ValidateMessages();
        }

        output.WriteLine($"software={software}: async warmup, in-flight dedup, MakeState fallback, and failure cache verified.");
    }
}
