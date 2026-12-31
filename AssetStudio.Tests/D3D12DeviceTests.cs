using System;
using System.IO;
using System.Diagnostics;
using NumericsVector = System.Numerics.Vector4;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.VisualComparison;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using Backend = AssetStudio.Avalonia.Services.ShaderPreviewBackendKind;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12DeviceTests(ITestOutputHelper output)
{
    [Fact]
    public void StructuresMatchTheNativeContract()
    {
        Assert.Equal(312, Marshal.SizeOf<Device.AdapterDescription>());
        Assert.Equal(56, Marshal.SizeOf<Device.ResourceDesc>());
        Assert.Equal(32, Marshal.SizeOf<Device.Barrier>());
        Assert.Equal(32, Marshal.SizeOf<Device.Footprint>());
        Assert.Equal(48, Marshal.SizeOf<Device.CopyLocation>());
        Assert.Equal(16, Marshal.OffsetOf<Device.CopyLocation>("Layout").ToInt32());
        Assert.Equal(512L, Device.Align(257, 256));
        Assert.True(Device.OverBudget(32, 31));
        Assert.False(Device.OverBudget(32, 32));
        Assert.Equal(35, Device.LocalShortfall(15, 120, 100));
        Assert.Equal(0, Device.LocalShortfall(15, 85, 100));
        Assert.Equal(3, Device.LocalShortfall(15, 88, 100));
        Assert.Equal(long.MaxValue, Device.LocalShortfall(15, long.MaxValue, 0));
        Assert.False(Device.OverBudget(0, 0));
        Assert.Throws<OverflowException>(() => Device.Align(long.MaxValue, 512));
        Assert.Throws<ArgumentOutOfRangeException>(() => Device.Align(512, 7));
        Device.ValidateIndirect(44, 4, 20, 2);
        Assert.Throws<ArgumentOutOfRangeException>(() => Device.ValidateIndirect(43, 4, 20, 2));
        Assert.Throws<ArgumentOutOfRangeException>(() => Device.ValidateIndirect(44, 2, 20, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => Device.ValidateIndirect(44, 0, 20, int.MaxValue));
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void CompositionCopiesResolvedRgbaOnTheRenderingAdapter(bool software)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("D3D12 composition is Windows-only. Platform rejection verified.");
        }
        else if (software)
        {
            using var device = new Device(forceSoftware: true);
            var first = device.CreateTexture(new(13, 7, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            device.ClearColor(first, new(1, 0, .25f, 1));
            D3D12TestExecutors.VerifyWarpReadback(device, first, new(7, 1, 13, 7), 0xff4000ffu);
            device.ClearColor(first, new(0, 1, .5f, 1));
            D3D12TestExecutors.VerifyWarpReadback(device, first, new(7, 2, 13, 7), 0xff80ff00u);
            Assert.Equal(2, device.QueuedCopies);
            device.DestroyTexture(first);
            output.WriteLine("WARP rejected hardware composition. Verified both RGBA viewport readbacks.");
        }
        else
        {
            using var device = new Device();
            Assert.False(device.IsSoftware);
            var first = device.CreateTexture(new(13, 7, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            device.ClearColor(first, new(1, 0, .25f, 1));
            var red = device.ComposeViewport(first, new(7, 1, 13, 7));
            try
            {
                Assert.Equal(device.AdapterLuid, red.Adapter);
                Assert.NotEqual(0, red.SharedHandle);
                Assert.True(red.Active);
                device.ClearColor(first, new(0, 1, .5f, 1));
                var green = device.ComposeViewport(first, new(7, 2, 13, 7));
                try
                {
                    Assert.NotEqual(red.Slot, green.Slot);
                    Assert.Equal(new byte[] { 0, 255, 128, 255 }, device.InspectComposition(green)[^4..]);
                    Assert.Equal(new byte[] { 255, 0, 64, 255 }, device.InspectComposition(red)[..4]);
                }
                finally { green.Return(); }
            }
            finally { red.Return(); }
            Assert.False(red.Active);
            Assert.Throws<InvalidOperationException>(() => device.InspectComposition(red));
            device.ValidateMessages();
            if (Environment.GetEnvironmentVariable("ASSETSTUDIO_D3D12_LIVE_REPORT") == "1")
            {
                device.CollectLiveObjectsOnClose = true;
                device.Dispose();
                Assert.Equal(0, device.LiveDeviceChildren);
                output.WriteLine($"D3D12 live device children after composition: {device.LiveDeviceChildren}");
            }
        }
    }

    [Fact]
    public void InterruptedOperationsCannotPublishOrReuseThePreviousGeneration()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(null, true, 2, _ => Assert.Fail()));
            output.WriteLine("D3D12 platform rejection verified. WARP fault injection requires Windows.");
        }
        else
        {
            const PreviewTextureFormat rgba = PreviewTextureFormat.Rgba8Unorm;
            var desc = new PreviewTextureDesc(5, 3, rgba, PreviewTextureUsage.RenderTarget);
            foreach (var operation in Enum.GetValues<Device.Operation>())
            {
                var injected = new IOException($"Injected {operation}");
                void Interrupt(Device.Operation current)
                {
                    if (current == operation) throw injected;
                }
                if (operation == Device.Operation.CreateQueue)
                {
                    Assert.Same(injected, Assert.Throws<IOException>(() => new Device(null, true, 2, Interrupt)));
                    continue;
                }
                using var original = new Device(null, true, 2, Interrupt);
                if (operation == Device.Operation.CreateTexture)
                {
                    Assert.Same(injected, Assert.Throws<IOException>(() => original.CreateTexture(desc)));
                    continue;
                }
                var old = original.CreateTexture(desc);
                original.ClearColor(old, new(1, 0, 0, 1));
                Assert.Same(injected, Assert.Throws<IOException>(() =>
                {
                    if (operation == Device.Operation.Upload)
                        original.CreateBuffer(new byte[12], PreviewBufferKind.Vertex);
                    else if (operation == Device.Operation.CheckTargetBudget)
                        original.RequireTargetBudget("Color", desc);
                    else if (operation == Device.Operation.Present)
                        original.QueueViewport(old, new(1, 1, 5, 3));
                    else
                        original.ReadPixels(old, 5, 3, rgba);
                }));
                if (operation is Device.Operation.Close or Device.Operation.Execute or Device.Operation.Signal or Device.Operation.Wait)
                {
                    Assert.Same(injected, SceneRenderFailure.FindDeviceError(injected));
                    var blocked = Assert.Throws<InvalidOperationException>(() => original.Flush());
                    Assert.Same(injected, SceneRenderFailure.FindDeviceError(blocked));
                }
                Assert.Equal(0, original.QueuedCopies);
                original.Dispose();
                original.Dispose();
                using var reopened = new Device(forceSoftware: true);
                var fresh = reopened.CreateTexture(desc);
                Assert.NotEqual(original.Generation, reopened.Generation);
                Assert.NotEqual(old, fresh);
                Assert.Throws<InvalidOperationException>(() => reopened.ClearColor(old, default));
                reopened.ClearColor(fresh, new(0, 1, 0, 1));
                var image = reopened.ReadPixels(fresh, 5, 3, rgba);
                Assert.Equal(new byte[] { 0, 255, 0, 255 }, image[^4..]);
            }
        }
    }

    [Fact]
    public void GraphUsesAccessIntentAndResourceKind()
    {
        const PreviewBufferKind structured = PreviewBufferKind.StructuredShaderResource;
        Assert.Equal(8, Device.StateForAccess(Scene3DRenderGraphAccess.ReadWrite, true, structured, 4));
        Assert.Equal(0x200, Device.StateForAccess(Scene3DRenderGraphAccess.IndirectArgs, true, structured, 4));
        Assert.Equal(0xc0, Device.StateForAccess(Scene3DRenderGraphAccess.Read, false, default, 2));
        Assert.Equal(16, Device.StateForAccess(Scene3DRenderGraphAccess.DepthAttachment, false, default, 2));
        Assert.Equal(4, Device.StateForAccess(Scene3DRenderGraphAccess.ColorAttachment, false, default, 1));
        Assert.Equal(0x400, Device.StateForAccess(Scene3DRenderGraphAccess.CopyDestination, false, default, 1));
        Assert.Equal(2, Device.StateForAccess(Scene3DRenderGraphAccess.VertexInput, true, PreviewBufferKind.Index16, 0));
        Assert.Throws<InvalidOperationException>(() => Device.StateForAccess(
            Scene3DRenderGraphAccess.IndirectArgs, false, default, 1));
        Assert.Throws<InvalidOperationException>(() => Device.StateForAccess(
            Scene3DRenderGraphAccess.ColorAttachment | Scene3DRenderGraphAccess.CopyDestination, false, default, 1));
    }

    [Fact]
    public void NonSequentialHeapRetirementPreservesAlignmentAndCoalesces()
    {
        var random = new Random(231);
        var heap = new Device.FreeRanges(1L << 30);
        var live = new System.Collections.Generic.List<(long Offset, long Size)>();
        for (int i = 0; i < 4096; i++)
        {
            int size = random.Next(1, 1 << 23);
            int alignment = 1 << random.Next(0, 24);
            if (random.Next(2) != 0 && heap.TryRent(size, alignment, out long start))
            {
                Assert.Equal(0, start % alignment);
                Assert.InRange(start, 0, heap.Capacity - size);
                Assert.DoesNotContain(live, r => start < r.Offset + r.Size && r.Offset < start + size);
                live.Add((start, size));
            }
            else if (live.Count > 0)
            {
                int index = random.Next(live.Count);
                var r = live[index];
                live.RemoveAt(index);
                heap.Return(r.Offset, r.Size);
            }
        }
        foreach (var range in live) heap.Return(range.Offset, range.Size);
        Assert.Equal(heap.Capacity, heap.Available);
        Assert.Equal(heap.Capacity, heap.Largest);
        Assert.Equal(1, heap.Count);
        Assert.Throws<InvalidOperationException>(() => heap.Return(0, 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => heap.Return(long.MaxValue, 2));
        Assert.True(heap.TryRent(heap.Capacity, 1 << 30, out _));
        Assert.False(heap.TryRent(1, 1, out _));
    }

    [Fact]
    public void OffscreenRejectsWrongAdapterSoftwareOrExistingEvidence()
    {
        var temp = Directory.CreateTempSubdirectory();
        try
        {
            var request = new OffscreenScenario("local", temp.FullName, Backend.Direct3D12, 35, 21, 0, 1, AdapterLuid: 42);
            request.Validate();
            request.VerifyDevice(Backend.Direct3D12, 42, false);
            Assert.Throws<InvalidOperationException>(() => request.VerifyDevice(Backend.Direct3D12, 41, false));
            Assert.Throws<InvalidOperationException>(() => request.VerifyDevice(Backend.Direct3D12, 42, true));
            Assert.Throws<InvalidOperationException>(() => request.VerifyDevice(Backend.Direct3D11, 42, false));
            Assert.Throws<InvalidDataException>(() => (request with { GpuTiming = true }).Validate());
            (request with { Direct3D12FrameContexts = 2 }).Validate();
            Assert.Throws<InvalidDataException>(() => (request with { Direct3D12FrameContexts = 0 }).Validate());
            Assert.Throws<InvalidDataException>(() => (request with { Backend = Backend.Vulkan, Direct3D12FrameContexts = 2 }).Validate());
            File.WriteAllText(Path.Combine(temp.FullName, "report.json"), "existing");
            Assert.Throws<IOException>(() => VisualPerformanceBenchmark.RunOffscreen(request));
            Assert.Equal("existing", File.ReadAllText(Path.Combine(temp.FullName, "report.json")));
            if (OperatingSystem.IsWindows())
                Assert.Throws<InvalidOperationException>(() => new Device(long.MinValue));
            else Assert.Throws<PlatformNotSupportedException>(() => new Device());
        }
        finally { temp.Delete(true); }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void AsymmetricTriangleDepthIndirectAndComputeUseTheRequestedExecutor(bool software)
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Equal(ShaderPreviewBackendSupport.Unavailable, Device.Probe());
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Windows native execution unavailable. Platform rejection verified.");
        }
        else
        {
            using var route = GraphicsRouting.Push(new GraphicsRoute(Backend.Direct3D12, ShaderTranslationPolicy.Compatibility,
                RequestedBackend: Backend.Direct3D12));
            long start = Stopwatch.GetTimestamp();
            using var device = software ? new Device(forceSoftware: true, frameCount: 2) :
                Assert.IsType<Device>(new ShaderPreviewRendererFactory(getOverrideSetting: () => "d3d12").CreateDevice());
            output.WriteLine($"{device.Diagnostics} software={device.IsSoftware}, creation={Stopwatch.GetElapsedTime(start).TotalMilliseconds} ms");
            Assert.Equal(Backend.Direct3D12, device.BackendKind);
            Assert.Equal(software, device.IsSoftware);
            Assert.NotEqual(0L, device.AdapterLuid);
            Assert.Equal(device.AdapterLuid, device.QueryMemoryBudget().AdapterLuid);
            Triangle(device);
            Compute(device);
            Transfer(device);
            VerifyBlockCopy(device);
            VerifyResolveAndStencil(device);
            device.ValidateMessages();
            device.Dispose();
            Assert.Throws<ObjectDisposedException>(() => device.Flush());
        }
    }

    private void Triangle(Device device)
    {
        const int w = 67, h = 41;
        var color = device.CreateTexture(new(w, h, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        var depth = device.CreateTexture(new(w, h, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil));
        var vertex = D3D11SourceCompiler.Compile("float4 main(float2 p:POSITION):SV_Position{return float4(p,0.375,1);}", "vs_5_0");
        var pixel = D3D11SourceCompiler.Compile("float4 main():SV_Target{return float4(1,0.25,0,0.5);}", "ps_5_0");
        var program = device.CreateGraphicsPipeline(new(new(vertex, [], []), new(pixel, [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Less },
            [new("POSITION", 0, 0, 2)], 8));
        float[] vertices = [-.9f, .9f, .5f, .9f, -.9f, -.6f];
        ushort[] indices = [0xffff, 0, 1, 2];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
        var indirect = device.CreateIndirectArgumentsBuffer(1);
        device.UpdateIndirectArgumentsBuffer(indirect, [3, 1, 0, 0, 0]);
        for (int frame = 0; frame < 6; frame++)
        {
            device.ClearColor(color, new NumericsVector(0, 0, 1, 1));
            device.ClearDepth(depth, frame == 1 ? .2f : 1);
            device.SetRenderPass(new(color, depth, program, 0, 0, w, h));
            device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList, 2);
            if (frame % 2 == 0) device.DrawIndexed(3);
            else device.DrawIndexedInstancedIndirect(indirect, 0);
            long start = Stopwatch.GetTimestamp();
            device.SubmitOffscreenFrame();
            var submitted = Stopwatch.GetTimestamp();
            var image = device.ReadPixels(color, w, h, PreviewTextureFormat.Rgba8Unorm);
            output.WriteLine($"Frame {frame} submit={Stopwatch.GetElapsedTime(start, submitted).TotalMilliseconds} read={Stopwatch.GetElapsedTime(submitted).TotalMilliseconds} ms");
            Assert.Equal(new byte[] { 0, 0, 255, 255 }, image.AsSpan((34 * w + 12) * 4, 4).ToArray());
            Assert.Equal(frame == 1 ? new byte[] { 0, 0, 255, 255 } : new byte[] { 255, 64, 0, 128 },
                image.AsSpan((8 * w + 12) * 4, 4).ToArray());
            var z = device.ReadPixels(depth, w, h, PreviewTextureFormat.Depth32Float);
            Assert.Equal(frame == 1 ? .2f : .375f, BitConverter.ToSingle(z, (8 * w + 12) * 4));
        }
        Assert.Equal(1L, device.PipelineCreations);
        device.DestroyTexture(color);
        Assert.Throws<InvalidOperationException>(() => device.ClearColor(color, default));
    }

    private static void VerifyResolveAndStencil(Device device)
    {
        const PreviewTextureFormat rgba = PreviewTextureFormat.Rgba8Unorm;
        var desc = new PreviewTextureDesc(19, 11, rgba, PreviewTextureUsage.RenderTarget);
        var single = device.CreateTexture(desc);
        var depthDesc = desc with
        {
            Format = PreviewTextureFormat.Depth24Stencil8,
            Usage = PreviewTextureUsage.DepthStencil,
            IncludeStencil = true
        };
        var depth = device.CreateTexture(depthDesc);
        var copied = device.CreateTexture(depthDesc);
        device.ClearDepth(depth, .625f, clearStencil: true);
        device.CopySubresource(depth, 0, 0, copied, 0, 0);
        var z = device.ReadPixels(copied, 19, 11, PreviewTextureFormat.Depth32Float);
        Assert.InRange(Math.Abs(BitConverter.ToSingle(z, z.Length - 4) - .625f), 0f, 1f / 16777215f);
        Assert.True(device.Capabilities.MaxMsaaSamples > 1);
        var multisampled = device.CreateTexture(desc with { SampleCount = device.Capabilities.MaxMsaaSamples });
        Assert.Throws<ArgumentException>(() => device.UpdateTexture2D(multisampled, new byte[19 * 11 * 4], 19 * 4));
        device.ClearColor(multisampled, new(1, 0, 1, 1));
        device.ClearColor(single, new(0, 0, 0, 1));
        device.CopyColor(multisampled, single, true);
        var image = device.ReadPixels(single, 19, 11, rgba);
        for (int i = 0; i < image.Length; i += 4)
            Assert.Equal(0xffff00ffu, BitConverter.ToUInt32(image, i));
        device.DestroyTexture(multisampled);
        device.DestroyTexture(single);
        device.DestroyTexture(depth);
        device.DestroyTexture(copied);
    }

    private static void VerifyBlockCopy(Device device)
    {
        const PreviewTextureFormat format = PreviewTextureFormat.Bc1Unorm;
        var desc = new PreviewTextureDesc(12, 8, format, PreviewTextureUsage.ShaderResource);
        var pixels = new byte[48];
        new Random(107).NextBytes(pixels);
        var texture = device.CreateTexture(desc, pixels);
        var copy = device.CreateTexture(desc);
        device.CopySubresource(texture, 0, 0, copy, 0, 0);
        var destination = new byte[pixels.Length + 2];
        destination.AsSpan().Fill(0xfa);
        device.ReadPixelsInto(copy, 12, 8, format, destination.AsSpan(1));
        Assert.Equal(pixels, destination[1..^1]);
        Assert.Equal(0xfa, destination[0]);
        Assert.Equal(0xfa, destination[^1]);
        Assert.Equal(pixels, device.ReadPixels(texture, 12, 8, format));
        device.DestroyTexture(texture);
        device.DestroyTexture(copy);
        Assert.True(device.TrimUnusedMemory().ReclaimedBytes > 0);
    }

    private static void Transfer(Device device)
    {
        var color = device.CreateTexture(new(13, 3, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        var old = new ViewportTransferId(10, 1, 13, 3);
        var current = old with { Generation = 11 };
        device.ClearColor(color, new(1, 0, 0, 1));
        device.QueueViewport(color, old);
        device.ClearColor(color, new(0, 1, 0, 1));
        device.QueueViewport(color, current);
        byte[] pixels = new byte[13 * 3 * 4];
        Assert.Throws<InvalidOperationException>(() => device.CollectViewport(current, pixels, false));
        Assert.True(device.CollectViewport(old, default, true));
        device.ClearColor(color, new(0, 0, 1, 1));
        var exact = device.ReadPixels(color, 13, 3, PreviewTextureFormat.Rgba8Unorm);
        Assert.True(device.CollectViewport(current, pixels, false));
        for (int offset = 0; offset < pixels.Length; offset += 4)
        {
            Assert.Equal(0xff00ff00u, BitConverter.ToUInt32(pixels, offset));
            Assert.Equal(0xffff0000u, BitConverter.ToUInt32(exact, offset));
        }
        Assert.Equal(2, device.QueuedCopies);
        Assert.Equal(pixels.Length, device.PresentedBytes);
    }

    private static void Compute(Device device)
    {
        const string hlsl = """
            RWStructuredBuffer<uint> values : register(u2);
            [numthreads(8,1,1)]
            void main(uint3 tid : SV_DispatchThreadID) {
                if (tid.x < 19) values[tid.x] = tid.x * tid.x + 13;
            }
            """;
        byte[] bytes = D3D11SourceCompiler.Compile(hlsl, "cs_5_0");
        var kernel = SceneRendererBuiltinShaders.CreateComputeKernel("Squares", bytes, 8, 1, 1);
        var pipeline = device.CreateComputePipeline(new(kernel));
        var buffer = device.CreateComputeBuffer(24, sizeof(uint));
        device.BindComputePipeline(pipeline);
        device.SetComputeOutput(2, buffer);
        var args = device.CreateIndirectArgumentsBuffer(1);
        device.UpdateIndirectArgumentsBuffer(args, [3, 1, 1]);
        for (int test = 0; test < 2; test++)
        {
            device.ClearComputeOutput(buffer);
            if (test == 0) device.Dispatch(3, 1, 1);
            else device.DispatchIndirect(args);
            var result = MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(buffer).AsSpan());
            for (int i = 0; i < 24; i++) Assert.Equal(i < 19 ? (uint)(i * i + 13) : 0u, result[i]);
        }
    }
}
