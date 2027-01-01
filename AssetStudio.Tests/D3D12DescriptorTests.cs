using System;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using Backend = AssetStudio.Avalonia.Services.ShaderPreviewBackendKind;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12DescriptorTests(ITestOutputHelper output)
{
    [Fact]
    public void TypedViewsChooseAllComponentsOrRejectAnAmbiguousFormat()
    {
        Assert.Equal(41, Device.ElementFormat(DxbcReturnType.Float, 4));
        Assert.Equal(17, Device.ElementFormat(DxbcReturnType.UInt, 8));
        Assert.Equal(8, Device.ElementFormat(DxbcReturnType.SInt, 12));
        Assert.Equal(2, Device.ElementFormat(DxbcReturnType.Float, 16));
        Assert.Throws<NotSupportedException>(() => Device.ElementFormat(DxbcReturnType.Float, 20));
        Assert.Throws<NotSupportedException>(() => Device.ElementFormat(DxbcReturnType.UNorm, 4));
        Assert.Throws<NotSupportedException>(() => Device.ElementFormat(DxbcReturnType.Unknown, 4));
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void SparseTargetsAndMipViewsRemainIndependentDuringRecording(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Equal(ShaderPreviewBackendSupport.Unavailable, Device.Probe());
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Direct3D 12 rejected this platform. No native rendering was performed.");
        }
        else
        {
            using var route = GraphicsRouting.Push(new GraphicsRoute(Backend.Direct3D12, ShaderTranslationPolicy.Compatibility,
                RequestedBackend: Backend.Direct3D12));
            using var device = new Device(forceSoftware: software);
            Assert.Equal(Backend.Direct3D12, device.BackendKind);
            Assert.Equal(software, device.IsSoftware);
            Assert.NotEqual(0L, device.AdapterLuid);
            output.WriteLine($"{device.Diagnostics}, LUID={device.AdapterLuid}, software={device.IsSoftware}");
            TestSparseTargets(device);
            device.ValidateMessages();
            TestTextureDispatch(device);
            device.ValidateMessages();
            TestTypedBuffers(device);
            device.ValidateMessages();
            output.WriteLine($"PSO creations={device.PipelineCreations}, hits={device.PipelineHits}, " +
                $"descriptor writes={device.DescriptorWrites}, heap changes={device.DescriptorHeapSwitches}");
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.FrameContexts), MemberType = typeof(D3D12TestExecutors))]
    public void DynamicUploadReusePreservesEarlierDrawsAndReleasesIdlePages(bool software, int contexts)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("The host rejected D3D12. Uploads were not executed.");
        }
        else
        {
            using var route = GraphicsRouting.Push(new GraphicsRoute(Backend.Direct3D12, ShaderTranslationPolicy.Compatibility,
                RequestedBackend: Backend.Direct3D12));
            using var device = new Device(forceSoftware: software, frameCount: contexts)
                { PoolDynamicBuffers = true, TrimUploadPages = true };
            Assert.Equal(software, device.IsSoftware);
            const string vs = """
                float4 main(uint id : SV_VertexID) : SV_Position {
                    return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1);
                }
                """;
            const string ps = """
                cbuffer Data : register(b1) { float4 color; }
                float4 main() : SV_Target { return color; }
                """;
            var pipeline = device.CreateGraphicsPipeline(new(
                new(D3D11SourceCompiler.Compile(vs, "vs_5_0"), [], []),
                new(D3D11SourceCompiler.Compile(ps, "ps_5_0"), [], []),
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off }, [], 0));
            var immutable = device.CreateBuffer(new byte[256], PreviewBufferKind.Vertex);
            var buffer = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
            var color = device.CreateTexture(new(4, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 1, buffer, 0, 16);
            for (int i = 0; i < contexts * 3; ++i)
            {
                nint previous = 0;
                for (int x = 0; x < 4; ++x)
                {
                    nint pointer = device.MapDynamicBuffer(buffer);
                    Assert.NotEqual(previous, pointer);
                    previous = pointer;
                    Marshal.Copy(new float[] { x / 3f, i % 2, 0, 1 }, 0, pointer, 4);
                    device.UnmapDynamicBuffer(buffer);
                    Assert.Equal(pointer, device.MapDynamicBuffer(buffer, noOverwrite: true));
                    device.UnmapDynamicBuffer(buffer);
                    device.SetRenderPass(new(color, default, pipeline, x, 0, 1, 1));
                    device.DrawVertices(3);
                }
                var result = device.ReadPixels(color, 4, 1, PreviewTextureFormat.Rgba8Unorm);
                for (int x = 0; x < 4; ++x)
                    Assert.Equal(new byte[] { (byte)(x * 85), (byte)(255 * (i % 2)), 0, 255 }, result[(x * 4)..(x * 4 + 4)]);
            }
            Assert.True(device.DynamicUploadReuses > 0);
            Assert.True(device.ReturnedUploadBytes >= 65536);
            device.DestroyBuffer(immutable);
            device.DestroyBuffer(buffer);
            device.DestroyGraphicsPipeline(pipeline);
            device.DestroyTexture(color);
            Assert.True(device.TrimUnusedMemory().ReclaimedBytes > 0);
            var metrics = device.CaptureDetailedMemoryMetrics();
            Assert.Equal(0, metrics.PersistentlyMappedBytes);
            Assert.Equal(0, metrics.StagingBuffersBytes);
            device.ValidateMessages();
        }
    }

    private static void TestSparseTargets(Device device)
    {
        const string vs = """
            cbuffer VSData : register(b3) { float4 transform; };
            float4 main(uint id : SV_VertexID) : SV_Position {
                float2 p = float2(id == 1 ? 3 : -1, id == 2 ? 3 : -1);
                return float4(p + transform.xy, 0, 1);
            }
            """;
        const string ps = """
            cbuffer PSData : register(b3) { float4 marker; };
            Texture2D<float4> color : register(t7);
            SamplerState nearest : register(s5);
            struct Output { float4 first : SV_Target0; float4 last : SV_Target2; };
            Output main() {
                Output result;
                result.first = color.SampleLevel(nearest, float2(0.5,0.5), 0);
                result.last = marker;
                return result;
            }
            """;
        const int width = 19, height = 9;
        var target = new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource);
        var left = device.CreateTexture(target);
        var right = device.CreateTexture(target);
        var texture = device.CreateTexture(new(3, 3, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.ShaderResource, MipLevels: 2));
        byte[] pixels = new byte[3 * 16];
        pixels.AsSpan().Fill(0x7d);
        for (int y = 0; y < 3; y++)
            for (int x = 0; x < 3; x++)
            {
                var pixel = pixels.AsSpan(y * 16 + x * 4, 4);
                pixel.Clear();
                pixel[0] = pixel[3] = 255;
            }
        device.UpdateTexture2D(texture, pixels, 16);
        device.UpdateTexture2D(texture, [0, 255, 0, 255], 4, mipLevel: 1);
        var sampler = device.CreateSampler(new(0, 1));
        var alternate = device.CreateSampler(new(1, 1));
        var identical = device.CreateSampler(new(0, 1));
        var constants = new float[132];
        constants[64] = constants[67] = 1;
        constants[129] = constants[130] = 1;
        var cb = device.CreateBuffer(MemoryMarshal.AsBytes(constants.AsSpan()), PreviewBufferKind.Constant);
        var program = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(vs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(ps, "ps_5_0"), [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            [], 0, ColorTargetCount: 3));
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Vertex, 3, cb, 0, 16);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 5, sampler);
        device.SetRenderPass(new(left, default, program, 0, 0, width, height, AdditionalColorTargets: [right]));
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 7, right);
        Assert.Contains("both reading and writing", Assert.Throws<InvalidOperationException>(() => device.DrawVertices(3)).Message);
        for (int side = 0; side < 2; ++side)
        {
            int x = side == 0 ? 0 : width / 2;
            int w = side == 0 ? width / 2 : width - x;
            device.SetRenderPass(new(left, default, program, x, 0, w, height, AdditionalColorTargets: [right]));
            device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 3, cb, (side + 1) * 256, 16);
            if (side == 0)
            {
                // A stale CBV after a changed SRV must not publish a partially compared table.
                device.SetTextureMip(ShaderPreviewProgramKind.Pixel, 7, texture, 1);
                device.DrawVertices(3);
                var retired = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant);
                device.DestroyBuffer(retired);
                device.SetTextureMip(ShaderPreviewProgramKind.Pixel, 7, texture, 0);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 3, retired);
                Assert.Contains("retired", Assert.Throws<InvalidOperationException>(() => device.DrawVertices(3)).Message);
                device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 3, cb, 256, 16);
            }
            device.SetTextureMip(ShaderPreviewProgramKind.Pixel, 7, texture, side);
            device.DrawVertices(3);
        }
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 5, alternate);
        device.DrawVertices(3);
        long switches = device.DescriptorHeapSwitches;
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 5, identical);
        device.DrawVertices(3);
        Assert.Equal(2, device.SamplerWrites);
        Assert.Equal(switches, device.DescriptorHeapSwitches);
        device.DestroyGraphicsPipeline(program);
        device.DestroyTexture(texture);
        device.DestroyBuffer(cb);
        device.DestroySampler(sampler);
        device.DestroySampler(identical);
        device.DestroySampler(alternate);
        var image = device.ReadPixels(left, width, height, target.Format);
        var markers = device.ReadPixels(right, width, height, target.Format);
        for (int y = 0; y < height; ++y)
            for (int x = 0; x < width; ++x)
            {
                int offset = (y * width + x) * 4;
                Assert.Equal(x < width / 2 ? 0xff0000ffu : 0xff00ff00u, BitConverter.ToUInt32(image, offset));
                Assert.Equal(x < width / 2 ? 0xff0000ffu : 0x00ffff00u, BitConverter.ToUInt32(markers, offset));
            }
        Assert.Equal(1L, device.PipelineCreations + device.PipelineLibraryHits);
        Assert.True(device.PipelineHits >= 1);
        device.DestroyTexture(left);
        device.DestroyTexture(right);
    }

    private static void TestTextureDispatch(Device device)
    {
        const string source = """
            Texture2D<float> inputDepth : register(t0);
            RWTexture2D<float> outputDepth : register(u1);
            [numthreads(1,1,1)]
            void main(uint3 thread : SV_DispatchThreadID) {
                outputDepth[thread.xy] = 0.25 + inputDepth.Load(int3(0, 0, 0));
            }
            """;
        var kernel = SceneRendererBuiltinShaders.CreateComputeKernel("Mip", D3D11SourceCompiler.Compile(source, "cs_5_0"), 1);
        var program = device.CreateComputePipeline(new(kernel));
        var texture = device.CreateTexture(new(3, 3, PreviewTextureFormat.R32Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.ShaderResource, MipLevels: 2));
        var copy = device.CreateTexture(new(1, 1, PreviewTextureFormat.R32Float, PreviewTextureUsage.CopyDestination));
        device.ClearBindings();
        device.BindComputePipeline(program);
        device.ClearComputeOutput(texture);
        device.SetTexture(ShaderPreviewProgramKind.Compute, 0, texture);
        device.SetComputeOutputMip(1, texture, 1);
        Assert.Contains("both reading and writing", Assert.Throws<InvalidOperationException>(() => device.Dispatch(1, 1, 1)).Message);
        device.SetTextureMip(ShaderPreviewProgramKind.Compute, 0, texture, 1);
        Assert.Contains("both reading and writing", Assert.Throws<InvalidOperationException>(() => device.Dispatch(1, 1, 1)).Message);
        device.SetTextureMip(ShaderPreviewProgramKind.Compute, 0, texture, 0);
        device.SetComputeOutputMip(1, texture, 1);
        device.Dispatch(1, 1, 1);
        device.CopySubresource(texture, 1, 0, copy, 0, 0);
        device.DestroyComputePipeline(program);
        device.DestroyTexture(texture);
        Assert.Equal(.25f, BitConverter.ToSingle(device.ReadPixels(copy, 1, 1, PreviewTextureFormat.R32Float)));
        device.DestroyTexture(copy);
    }

    private static void TestTypedBuffers(Device device)
    {
        const string source = """
            Buffer<uint4> records : register(t0);
            RWBuffer<uint2> result : register(u1);
            [numthreads(1,1,1)]
            void main(uint3 id : SV_DispatchThreadID) {
                uint4 v = records[id.x];
                result[id.x] = uint2(v.x + v.z, v.w - v.y);
            }
            """;
        var kernel = SceneRendererBuiltinShaders.CreateComputeKernel("Typed", D3D11SourceCompiler.Compile(source, "cs_5_0"), 1);
        var program = device.CreateComputePipeline(new(kernel));
        var input = device.CreateComputeBuffer(2, 16);
        var destination = device.CreateComputeBuffer(2, 8);
        var invalid = device.CreateComputeBuffer(2, 20);
        uint[] records = [1, 7, 35, 25, 4, 58, 8, 150];
        device.WriteComputeBuffer(input, MemoryMarshal.AsBytes(records.AsSpan()));
        device.ClearBindings();
        device.BindComputePipeline(program);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, invalid);
        device.SetComputeOutput(1, destination);
        Assert.Throws<NotSupportedException>(() => device.Dispatch(2, 1, 1));
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, input);
        device.SetComputeOutput(1, input);
        Assert.Contains("both reading and writing", Assert.Throws<InvalidOperationException>(() => device.Dispatch(2, 1, 1)).Message);
        device.SetComputeOutput(1, destination);
        device.Dispatch(2, 1, 1);
        var data = device.ReadComputeBuffer(destination);
        Assert.Equal(new uint[] { 36, 18, 12, 92 }, MemoryMarshal.Cast<byte, uint>(data.AsSpan()).ToArray());
        device.DestroyComputePipeline(program);
        device.DestroyComputeBuffer(input);
        device.DestroyComputeBuffer(invalid);
        device.DestroyComputeBuffer(destination);
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void PersistentMaterialSrvTables_PreserveSparseMrtHazardChecksAndSingleCbRangeValidation(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        const string vs = """
            float4 main(uint id : SV_VertexID) : SV_Position {
                return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1);
            }
            """;
        const string ps = """
            cbuffer TintCb : register(b0) { float4 tint; };
            Texture2D<float4> albedo : register(t0);
            SamplerState linearSampler : register(s0);
            struct Output { float4 first : SV_Target0; float4 third : SV_Target2; };
            Output main() {
                Output o;
                o.first = albedo.SampleLevel(linearSampler, float2(0.5, 0.5), 0) * tint;
                o.third = tint;
                return o;
            }
            """;

        using var route = GraphicsRouting.Push(new GraphicsRoute(Backend.Direct3D12, ShaderTranslationPolicy.Compatibility,
            RequestedBackend: Backend.Direct3D12));
        using var device = new Device(forceSoftware: software, frameCount: 2);

        var pipeline = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(vs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(ps, "ps_5_0"), [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            [], 0, ColorTargetCount: 3));
        var rt0 = device.CreateTexture(new(8, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
        var rt2 = device.CreateTexture(new(8, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
        var tex = device.CreateTexture(new(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource, MipLevels: 2));
        device.UpdateTexture2D(tex, [255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255, 255, 0, 0, 255], 8, mipLevel: 0);
        device.UpdateTexture2D(tex, [0, 255, 0, 255], 4, mipLevel: 1);
        var sampler = device.CreateSampler(new(0, 1));
        byte[] cbBytes = new byte[512];
        MemoryMarshal.Cast<byte, float>(cbBytes.AsSpan(0, 16))[0] = 1f;
        MemoryMarshal.Cast<byte, float>(cbBytes.AsSpan(0, 16))[1] = 1f;
        MemoryMarshal.Cast<byte, float>(cbBytes.AsSpan(0, 16))[2] = 1f;
        MemoryMarshal.Cast<byte, float>(cbBytes.AsSpan(0, 16))[3] = 1f;
        var cb = device.CreateBuffer(cbBytes, PreviewBufferKind.Constant);

        // Invalid CB range must fail immediately at bind time.
        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 128, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 512, 16));

        long createdAfterWarmup = 0;
        for (int frame = 0; frame < 3; frame++)
        {
            device.SetRenderPass(new(rt0, default, pipeline, 0, 0, 8, 4, AdditionalColorTargets: [rt2]));
            device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 0, 16);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            device.SetTextureMip(ShaderPreviewProgramKind.Pixel, 0, tex, 0);
            device.DrawVertices(3);
            device.SetTextureMip(ShaderPreviewProgramKind.Pixel, 0, tex, 1);
            device.DrawVertices(3);
            byte[] out0 = device.ReadPixels(rt0, 8, 4, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(new byte[] { 0, 255, 0, 255 }, out0[0..4]);
            if (frame == 0) createdAfterWarmup = device.DescriptorsCreated;
        }
        Assert.Equal(createdAfterWarmup, device.DescriptorsCreated);
        Assert.True(device.PersistentSrvTableHits >= 4L);

        // Sparse AdditionalColorTargets overlap must still be rejected by ValidateReadAccess fast-path.
        device.SetRenderPass(new(rt0, default, pipeline, 0, 0, 8, 4, AdditionalColorTargets: [rt2]));
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, rt2);
        Assert.Contains("both reading and writing", Assert.Throws<InvalidOperationException>(() => device.DrawVertices(3)).Message);

        device.DestroyTexture(rt0);
        device.DestroyTexture(rt2);
        device.DestroyTexture(tex);
        device.DestroyBuffer(cb);
        device.DestroySampler(sampler);
        device.DestroyGraphicsPipeline(pipeline);
        device.ValidateMessages();
    }
}
