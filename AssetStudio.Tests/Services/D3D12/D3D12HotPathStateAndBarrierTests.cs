using System;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;

namespace AssetStudio.Tests.Services.D3D12;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12HotPathStateAndBarrierTests(ITestOutputHelper output)
{
    private const string QuadVs = """
        float4 main(float2 pos : POSITION) : SV_Position {
            return float4(pos, 0, 1);
        }
        """;

    private const string TexturedPs = """
        cbuffer MaterialData : register(b0) { float4 tint; };
        Texture2D<float4> albedo : register(t0);
        SamplerState linearSampler : register(s0);
        float4 main(float4 pos : SV_Position) : SV_Target {
            return albedo.SampleLevel(linearSampler, float2(0.5, 0.5), 0) * tint;
        }
        """;

    private static GpuGraphicsPipelineHandle CreateTexturedPipeline(Device device) =>
        device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(QuadVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(TexturedPs, "ps_5_0"), [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            [new("POSITION", 0, 0, 2)], 8));

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void StateCacheReusesVertexIndexPassAndPipelineBindingsAcrossDraws(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Direct3D 12 is unavailable on this platform.");
            return;
        }

        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
        using var device = new Device(forceSoftware: software);
        Assert.Equal(software, device.IsSoftware);

        var pipeline = CreateTexturedPipeline(device);
        float[] vertices = [-1f, -1f, -1f, 3f, 3f, -1f];
        ushort[] indices = [0, 1, 2];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
        var tex = device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), [255, 255, 255, 255]);
        var sampler = device.CreateSampler(new(0, 1));
        float[] tintGreen = [0f, 1f, 0f, 1f, 0f, 0f, 0f, 0f];
        var cb = device.CreateBuffer(MemoryMarshal.AsBytes(tintGreen.AsSpan()), PreviewBufferKind.Constant, mutable: true);
        var target = device.CreateTexture(new(64, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

        device.ClearColor(target, new(0, 0, 0, 1));
        device.SetRenderPass(new(target, default, pipeline, 0, 0, 64, 4));
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 0, 16);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);

        for (int i = 0; i < 6; i++)
            device.DrawIndexed(3);

        Assert.Equal(1L, device.VertexBufferCalls);
        Assert.Equal(5L, device.VertexBufferReuses);
        Assert.Equal(1L, device.IndexBufferCalls);
        Assert.Equal(5L, device.IndexBufferReuses);
        Assert.Equal(1L, device.PsoCalls);
        Assert.Equal(5L, device.PsoReuses);
        Assert.True(device.PassStateReuses >= 20L);
        Assert.True(device.TableCacheHits >= 5L);

        nint mapped = device.MapDynamicBuffer(cb);
        Marshal.Copy(new float[] { 1f, 0f, 0.5f, 1f }, 0, mapped, 4);
        device.UnmapDynamicBuffer(cb);
        device.DrawIndexed(3);

        byte[] pixels = device.ReadPixels(target, 64, 4, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(1L, device.ReadbackDirectCopies);
        Assert.Equal(new byte[] { 255, 0, 128, 255 }, pixels[..4]);
        Assert.Equal(new byte[] { 255, 0, 128, 255 }, pixels[^4..]);

        device.DestroyTexture(target);
        device.DestroyTexture(tex);
        device.DestroyBuffer(cb);
        device.DestroyBuffer(vb);
        device.DestroyBuffer(ib);
        device.DestroySampler(sampler);
        device.DestroyGraphicsPipeline(pipeline);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void AlternatingMaterialsReuseViewTablesAndPersistSamplersAcrossFrames(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Direct3D 12 is unavailable on this platform.");
            return;
        }

        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
        using var device = new Device(forceSoftware: software, frameCount: 2);

        var pipeline = CreateTexturedPipeline(device);
        float[] vertices = [-1f, -1f, -1f, 3f, 3f, -1f];
        ushort[] indices = [0, 1, 2];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
        var sampler = device.CreateSampler(new(0, 1));
        var target = device.CreateTexture(new(12, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

        GpuTextureHandle[] textures =
        [
            device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), [255, 0, 0, 255]),
            device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), [0, 255, 0, 255]),
            device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), [0, 0, 255, 255])
        ];
        float[] white = [1f, 1f, 1f, 1f];
        GpuBufferHandle[] constants =
        [
            device.CreateBuffer(MemoryMarshal.AsBytes(white.AsSpan()), PreviewBufferKind.Constant),
            device.CreateBuffer(MemoryMarshal.AsBytes(white.AsSpan()), PreviewBufferKind.Constant),
            device.CreateBuffer(MemoryMarshal.AsBytes(white.AsSpan()), PreviewBufferKind.Constant)
        ];

        long samplerWritesAfterWarmup = 0;
        long tableMissesAfterWarmup = 0;
        long tableHitsAfterWarmup = 0;
        long descriptorsCreatedAfterWarmup = 0;
        long descriptorWritesAfterWarmup = 0;
        long persistentHitsAfterWarmup = 0;

        for (int frame = 0; frame < 4; frame++)
        {
            device.ClearColor(target, new(0, 0, 0, 1));
            device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            for (int round = 0; round < 3; round++)
            {
                for (int mat = 0; mat < 3; mat++)
                {
                    device.SetRenderPass(new(target, default, pipeline, mat * 4, 0, 4, 2));
                    device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, constants[mat], 0, 16);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, textures[mat]);
                    device.DrawIndexed(3);
                }
            }
            byte[] pixels = device.ReadPixels(target, 12, 2, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(new byte[] { 255, 0, 0, 255 }, pixels[0..4]);
            Assert.Equal(new byte[] { 0, 255, 0, 255 }, pixels[16..20]);
            Assert.Equal(new byte[] { 0, 0, 255, 255 }, pixels[32..36]);

            if (frame == 1)
            {
                samplerWritesAfterWarmup = device.SamplerWrites;
                tableMissesAfterWarmup = device.TableCacheMisses;
                tableHitsAfterWarmup = device.TableCacheHits;
                descriptorsCreatedAfterWarmup = device.DescriptorsCreated;
                descriptorWritesAfterWarmup = device.DescriptorWrites;
                persistentHitsAfterWarmup = device.PersistentSrvTableHits;
            }
        }

        Assert.Equal(samplerWritesAfterWarmup, device.SamplerWrites);
        Assert.Equal(0L, device.TableCacheMisses - tableMissesAfterWarmup);
        Assert.Equal(0L, device.DescriptorsCreated - descriptorsCreatedAfterWarmup);
        Assert.Equal(0L, device.DescriptorWrites - descriptorWritesAfterWarmup);
        Assert.Equal(18L, device.TableCacheHits - tableHitsAfterWarmup);
        Assert.Equal(18L, device.PersistentSrvTableHits - persistentHitsAfterWarmup);
        Assert.True(device.DescriptorReuses > 0);
        Assert.True(device.TablesBound >= 36);

        for (int i = 0; i < 3; i++)
        {
            device.DestroyTexture(textures[i]);
            device.DestroyBuffer(constants[i]);
        }
        device.DestroyTexture(target);
        device.DestroyBuffer(vb);
        device.DestroyBuffer(ib);
        device.DestroySampler(sampler);
        device.DestroyGraphicsPipeline(pipeline);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void BatchedBarriersAndDirtyTrackedUavsPreserveComputeCorrectness(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Direct3D 12 is unavailable on this platform.");
            return;
        }

        const string shader = """
            RWStructuredBuffer<uint> data : register(u0);
            [numthreads(1, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID) {
                data[id.x] = data[id.x] + 10u;
            }
            """;

        bool defaultUsedEnhanced = RunAndVerifyBarrierBatching(software, forceLegacy: false);
        if (defaultUsedEnhanced)
            RunAndVerifyBarrierBatching(software, forceLegacy: true);

        static bool RunAndVerifyBarrierBatching(bool forceSoftware, bool forceLegacy)
        {
            string? previousEnhanced = Environment.GetEnvironmentVariable("ASSETSTUDIO_D3D12_ENHANCED_BARRIERS");
            if (forceLegacy)
                Environment.SetEnvironmentVariable("ASSETSTUDIO_D3D12_ENHANCED_BARRIERS", "0");
            try
            {
                using var device = new Device(forceSoftware: forceSoftware, frameCount: 2);
                Assert.True(device.PoolDynamicBuffers);
                Assert.True(device.UseGpuBufferClear);
                var kernel = SceneRendererBuiltinShaders.CreateComputeKernel("AddTen", D3D11SourceCompiler.Compile(shader, "cs_5_0"), 1);
                var compute = device.CreateComputePipeline(new(kernel));
                var bufferA = device.CreateComputeBuffer(4, sizeof(uint));
                var bufferB = device.CreateComputeBuffer(4, sizeof(uint));
                var bufferC = device.CreateComputeBuffer(4, sizeof(uint));

                uint[] initial = [1, 2, 3, 4];
                device.WriteComputeBuffer(bufferA, MemoryMarshal.AsBytes(initial.AsSpan()));
                device.WriteComputeBuffer(bufferB, MemoryMarshal.AsBytes(initial.AsSpan()));
                device.WriteComputeBuffer(bufferC, MemoryMarshal.AsBytes(initial.AsSpan()));

                var tex1 = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                var tex2 = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopyDestination));
                var tex3 = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopyDestination));
                device.ClearColor(tex1, new(1, 0, 0, 1));
                device.ClearColor(tex2, new(0, 1, 0, 1));
                device.ClearColor(tex3, new(0, 0, 1, 1));
                device.CopyColor(tex1, tex2, resolveMultisample: false);
                device.CopyColor(tex1, tex3, resolveMultisample: false);

                device.BindComputePipeline(compute);
                device.SetComputeOutput(0, bufferA);
                device.Dispatch(4, 1, 1);
                device.Dispatch(4, 1, 1);
                device.SetComputeOutput(0, bufferB);
                device.Dispatch(4, 1, 1);
                device.SetComputeOutput(0, bufferC);
                device.Dispatch(4, 1, 1);

                var resultA = MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(bufferA).AsSpan()).ToArray();
                Assert.Equal(new uint[] { 21, 22, 23, 24 }, resultA);
                long barrierCount = device.EnhancedBarriersEnabled ? device.EnhancedBarrierCount : device.LegacyBarrierCount;
                long barrierGroups = device.EnhancedBarriersEnabled ? device.EnhancedBarrierGroups : device.LegacyBarrierGroups;
                Assert.True(barrierCount > barrierGroups);
                Assert.True(device.BarrierPromotionsSkipped > 0);
                Assert.True(barrierGroups > 0);
                if (forceLegacy)
                    Assert.False(device.EnhancedBarriersEnabled);

                device.DestroyTexture(tex1);
                device.DestroyTexture(tex2);
                device.DestroyTexture(tex3);
                device.DestroyComputeBuffer(bufferA);
                device.DestroyComputeBuffer(bufferB);
                device.DestroyComputeBuffer(bufferC);
                device.DestroyComputePipeline(compute);
                device.ValidateMessages();
                return device.EnhancedBarriersEnabled;
            }
            finally
            {
                if (forceLegacy)
                    Environment.SetEnvironmentVariable("ASSETSTUDIO_D3D12_ENHANCED_BARRIERS", previousEnhanced);
            }
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void DynamicSizeClassPoolReusesBuffersAndReclaimsAllMappedMemory(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Direct3D 12 is unavailable on this platform.");
            return;
        }

        using var device = new Device(forceSoftware: software, frameCount: 2);
        Assert.True(device.PoolDynamicBuffers);
        Assert.False(device.TrimUploadPages);

        var small = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
        var medium = device.CreateBuffer(new byte[4096], PreviewBufferKind.Constant, mutable: true);
        var target = device.CreateTexture(new(4, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

        for (int frame = 0; frame < 6; frame++)
        {
            nint smallPtr = device.MapDynamicBuffer(small);
            Marshal.WriteByte(smallPtr, (byte)(frame + 1));
            device.UnmapDynamicBuffer(small);
            nint mediumPtr = device.MapDynamicBuffer(medium);
            Marshal.WriteByte(mediumPtr, (byte)(frame + 2));
            device.UnmapDynamicBuffer(medium);
            device.ClearColor(target, new(frame % 2, 0, 1, 1));
            _ = device.ReadPixels(target, 4, 1, PreviewTextureFormat.Rgba8Unorm);
        }

        Assert.True(device.DynamicUploadReuses > 0);
        device.DestroyBuffer(small);
        device.DestroyBuffer(medium);
        device.DestroyTexture(target);
        Assert.True(device.TrimUnusedMemory().ReclaimedBytes > 0);
        var metrics = device.CaptureDetailedMemoryMetrics();
        Assert.Equal(0, metrics.PersistentlyMappedBytes);
        Assert.Equal(0, metrics.StagingBuffersBytes);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void PooledTargetViewsAndClearUavPreserveSamplerHeapBinding(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Direct3D 12 is unavailable on this platform.");
            return;
        }

        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
        using var device = new Device(forceSoftware: software, frameCount: 2);

        for (int i = 0; i < 96; i++)
        {
            var rt = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            var ds = device.CreateTexture(new(4, 4, PreviewTextureFormat.Depth32Float, PreviewTextureUsage.DepthStencil));
            device.ClearColor(rt, new(0.25f, 0.5f, 0.75f, 1));
            device.ClearDepth(ds, 1f);
            device.DestroyTexture(rt);
            device.DestroyTexture(ds);
        }

        var pipeline = CreateTexturedPipeline(device);
        float[] vertices = [-1f, -1f, -1f, 3f, 3f, -1f];
        ushort[] indices = [0, 1, 2];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
        var tex = device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), [255, 255, 255, 255]);
        var sampler = device.CreateSampler(new(0, 1));
        float[] yellow = [1f, 1f, 0f, 1f];
        var cb = device.CreateBuffer(MemoryMarshal.AsBytes(yellow.AsSpan()), PreviewBufferKind.Constant);
        var target = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        var uav = device.CreateComputeBuffer(64, sizeof(uint));

        device.SetRenderPass(new(target, default, pipeline, 0, 0, 4, 4));
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 0, 16);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
        device.DrawIndexed(3);

        long switchesBeforeClear = device.DescriptorHeapSwitches;
        device.ClearComputeOutput(uav);
        device.DrawIndexed(3);
        Assert.Equal(switchesBeforeClear, device.DescriptorHeapSwitches);

        byte[] pixels = device.ReadPixels(target, 4, 4, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(new byte[] { 255, 255, 0, 255 }, pixels[..4]);

        device.DestroyComputeBuffer(uav);
        device.DestroyTexture(target);
        device.DestroyTexture(tex);
        device.DestroyBuffer(cb);
        device.DestroyBuffer(vb);
        device.DestroyBuffer(ib);
        device.DestroySampler(sampler);
        device.DestroyGraphicsPipeline(pipeline);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void PartialMutableBufferUpdatesCrossStageBufferReadsAndDestroyedSamplersStayValid(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Direct3D 12 is unavailable on this platform.");
            return;
        }

        const string dualStageVs = """
            StructuredBuffer<float4> sharedBuf : register(t0);
            struct Output { float4 pos : SV_Position; float4 vsColor : TEXCOORD0; };
            Output main(uint id : SV_VertexID) {
                Output o;
                o.pos = float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1);
                o.vsColor = sharedBuf[0];
                return o;
            }
            """;

        const string dualStagePs = """
            cbuffer DualCb : register(b0) { float4 first; float4 second; };
            StructuredBuffer<float4> sharedBuf : register(t0);
            float4 main(float4 pos : SV_Position, float4 vsColor : TEXCOORD0) : SV_Target {
                return first + second + vsColor * sharedBuf[0];
            }
            """;

        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
        using var device = new Device(forceSoftware: software, frameCount: 2);

        var dualPipeline = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(dualStageVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(dualStagePs, "ps_5_0"), [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off }, [], 0));

        var target = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        float[] initialCb = [0f, 0f, 0f, 1f, 0.5f, 0.5f, 0.5f, 0f];
        var mutableCb = device.CreateBuffer(MemoryMarshal.AsBytes(initialCb.AsSpan()), PreviewBufferKind.Constant, mutable: true);
        float[] partialCb = [0.25f, 0.5f, 0f, 1f];
        device.UpdateBuffer(mutableCb, MemoryMarshal.AsBytes(partialCb.AsSpan()));

        var sharedDefault = device.CreateComputeBuffer(1, 16);
        float[] sharedData = [0.5f, 0.5f, 1f, 0f];
        device.WriteComputeBuffer(sharedDefault, MemoryMarshal.AsBytes(sharedData.AsSpan()));
        device.SubmitOffscreenFrame();

        device.SetRenderPass(new(target, default, dualPipeline, 0, 0, 4, 4));
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, mutableCb);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Vertex, 0, sharedDefault);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, sharedDefault);
        device.DrawVertices(3);

        byte[] pixels = device.ReadPixels(target, 4, 4, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(new byte[] { 128, 191, 255, 255 }, pixels[..4]);

        var samplerPipeline = CreateTexturedPipeline(device);
        float[] vertices = [-1f, -1f, -1f, 3f, 3f, -1f];
        ushort[] indices = [0, 1, 2];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
        var tex = device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), [255, 255, 255, 255]);
        var transientSampler = device.CreateSampler(new(0, 1));
        device.ClearBindings();
        device.SetRenderPass(new(target, default, samplerPipeline, 0, 0, 4, 4));
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, mutableCb, 0, 16);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, transientSampler);
        device.DrawIndexed(3);
        device.DestroySampler(transientSampler);
        Assert.Contains("sampler", Assert.Throws<InvalidOperationException>(() => device.DrawIndexed(3)).Message);

        device.DestroyTexture(tex);
        device.DestroyBuffer(vb);
        device.DestroyBuffer(ib);
        device.DestroyGraphicsPipeline(samplerPipeline);
        device.DestroyComputeBuffer(sharedDefault);
        device.DestroyBuffer(mutableCb);
        device.DestroyTexture(target);
        device.DestroyGraphicsPipeline(dualPipeline);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void GenerateTextureMipsProducesFilteredMipChainsForColorAndArrayFormats(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Direct3D 12 is unavailable on this platform.");
            return;
        }

        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
        using var device = new Device(forceSoftware: software, frameCount: 2);

        Half[] hdrChecker = new Half[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                int i = (y * 4 + x) * 4;
                bool red = ((x + y) & 1) == 0;
                hdrChecker[i] = (Half)(red ? 1f : 0f);
                hdrChecker[i + 1] = (Half)(red ? 0f : 1f);
                hdrChecker[i + 2] = (Half)0f;
                hdrChecker[i + 3] = (Half)1f;
            }
        var hdrSrc = device.CreateTexture(
            new(4, 4, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource),
            MemoryMarshal.AsBytes(hdrChecker.AsSpan()));
        var hdrPyramid = device.CreateTexture(new(
            4, 4, PreviewTextureFormat.Rgba16Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopyDestination | PreviewTextureUsage.CopySource,
            GenerateMips: true));
        device.CopySubresource(hdrSrc, 0, 0, hdrPyramid, 0, 0);
        device.GenerateTextureMips(hdrPyramid);

        var hdrMip2 = device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba16Float, PreviewTextureUsage.CopyDestination));
        device.CopySubresource(hdrPyramid, 2, 0, hdrMip2, 0, 0);
        var hdrPixel = MemoryMarshal.Cast<byte, Half>(device.ReadPixels(hdrMip2, 1, 1, PreviewTextureFormat.Rgba16Float).AsSpan()).ToArray();
        Assert.InRange(MathF.Abs((float)hdrPixel[0] - 0.5f), 0f, 0.02f);
        Assert.InRange(MathF.Abs((float)hdrPixel[1] - 0.5f), 0f, 0.02f);
        Assert.InRange(MathF.Abs((float)hdrPixel[2]), 0f, 0.02f);
        Assert.InRange(MathF.Abs((float)hdrPixel[3] - 1f), 0f, 0.02f);

        byte[] srgbChecker = new byte[4 * 4 * 4];
        for (int y = 0; y < 4; y++)
            for (int x = 0; x < 4; x++)
            {
                int i = (y * 4 + x) * 4;
                byte v = ((x + y) & 1) == 0 ? (byte)255 : (byte)0;
                srgbChecker[i] = v;
                srgbChecker[i + 1] = v;
                srgbChecker[i + 2] = v;
                srgbChecker[i + 3] = 255;
            }
        var srgbTex = device.CreateTexture(
            new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource, Srgb: true, GenerateMips: true),
            srgbChecker);
        var srgbMip2 = device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.CopyDestination, Srgb: true));
        device.CopySubresource(srgbTex, 2, 0, srgbMip2, 0, 0);
        byte[] srgbPixel = device.ReadPixels(srgbMip2, 1, 1, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(srgbPixel[0], (byte)180, (byte)195);
        Assert.Equal(255, srgbPixel[3]);

        var arrayTex = device.CreateTexture(new(
            4, 4, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
            ArraySize: 2, Dimension: ShaderPreviewTextureDimension.Texture2DArray, GenerateMips: true));
        device.ClearColor(arrayTex, new(1, 0, 0, 1), arraySlice: 0, mipLevel: 0);
        device.ClearColor(arrayTex, new(0, 0, 1, 1), arraySlice: 1, mipLevel: 0);
        device.GenerateTextureMips(arrayTex);

        var sliceCopy = device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.CopyDestination));
        device.CopySubresource(arrayTex, 2, 0, sliceCopy, 0, 0);
        Assert.Equal(new byte[] { 255, 0, 0, 255 }, device.ReadPixels(sliceCopy, 1, 1, PreviewTextureFormat.Rgba8Unorm));
        device.CopySubresource(arrayTex, 2, 1, sliceCopy, 0, 0);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, device.ReadPixels(sliceCopy, 1, 1, PreviewTextureFormat.Rgba8Unorm));

        byte[] greenSlice = new byte[4 * 4 * 4];
        for (int i = 0; i < greenSlice.Length; i += 4)
        {
            greenSlice[i + 1] = 255;
            greenSlice[i + 3] = 255;
        }
        device.UpdateTexture2D(arrayTex, greenSlice, 4 * 4, arraySlice: 0, mipLevel: 0);
        device.CopySubresource(arrayTex, 2, 0, sliceCopy, 0, 0);
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, device.ReadPixels(sliceCopy, 1, 1, PreviewTextureFormat.Rgba8Unorm));
        device.CopySubresource(arrayTex, 2, 1, sliceCopy, 0, 0);
        Assert.Equal(new byte[] { 0, 0, 255, 255 }, device.ReadPixels(sliceCopy, 1, 1, PreviewTextureFormat.Rgba8Unorm));

        byte[] volumeData = new byte[4 * 4 * 4 * 4];
        for (int z = 0; z < 4; z++)
            for (int y = 0; y < 4; y++)
                for (int x = 0; x < 4; x++)
                {
                    int i = ((z * 4 + y) * 4 + x) * 4;
                    bool bright = (z & 1) == 0;
                    volumeData[i] = bright ? (byte)255 : (byte)0;
                    volumeData[i + 1] = bright ? (byte)0 : (byte)255;
                    volumeData[i + 2] = 0;
                    volumeData[i + 3] = 255;
                }
        var volumeTex = device.CreateTexture(
            new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                Depth: 4, Dimension: ShaderPreviewTextureDimension.Texture3D, GenerateMips: true),
            volumeData);
        var volumeMip2 = device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.CopyDestination,
            Depth: 1, Dimension: ShaderPreviewTextureDimension.Texture3D));
        device.CopySubresource(volumeTex, 2, 0, volumeMip2, 0, 0);
        byte[] volumePixel = device.ReadPixels(volumeMip2, 1, 1, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(volumePixel[0], (byte)120, (byte)135);
        Assert.InRange(volumePixel[1], (byte)120, (byte)135);
        Assert.Equal(255, volumePixel[3]);

        long rtBytesBefore = device.CaptureDetailedMemoryMetrics().RenderTargetsBytes;
        long texBytesBefore = device.CaptureDetailedMemoryMetrics().TexturesBytes;
        var srvOnlyMips = device.CreateTexture(
            new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource, GenerateMips: true),
            greenSlice);
        var afterSrvOnly = device.CaptureDetailedMemoryMetrics();
        Assert.Equal(rtBytesBefore, afterSrvOnly.RenderTargetsBytes);
        Assert.True(afterSrvOnly.TexturesBytes > texBytesBefore);

        var drawPipeline = CreateTexturedPipeline(device);
        float[] quadVerts = [-1f, -1f, -1f, 3f, 3f, -1f];
        ushort[] quadIdx = [0, 1, 2];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(quadVerts.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(quadIdx.AsSpan()), PreviewBufferKind.Index16);
        var sampler = device.CreateSampler(new(0, 1));
        float[] whiteTint = [1f, 1f, 1f, 1f];
        var cb = device.CreateBuffer(MemoryMarshal.AsBytes(whiteTint.AsSpan()), PreviewBufferKind.Constant);
        var drawTarget = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        device.SetRenderPass(new(drawTarget, default, drawPipeline, 0, 0, 4, 4));
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 0, 16);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, srvOnlyMips);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
        device.DrawIndexed(3);
        device.GenerateTextureMips(hdrPyramid);
        device.ClearColor(drawTarget, new(0, 0, 0, 1));
        device.DrawIndexed(3);
        Assert.Equal(new byte[] { 0, 255, 0, 255 }, device.ReadPixels(drawTarget, 4, 4, PreviewTextureFormat.Rgba8Unorm)[..4]);

        var noMips = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        Assert.Throws<InvalidOperationException>(() => device.GenerateTextureMips(noMips));

        device.DestroyTexture(noMips);
        device.DestroyTexture(drawTarget);
        device.DestroyBuffer(cb);
        device.DestroySampler(sampler);
        device.DestroyBuffer(ib);
        device.DestroyBuffer(vb);
        device.DestroyGraphicsPipeline(drawPipeline);
        device.DestroyTexture(srvOnlyMips);
        device.DestroyTexture(volumeMip2);
        device.DestroyTexture(volumeTex);
        device.DestroyTexture(sliceCopy);
        device.DestroyTexture(arrayTex);
        device.DestroyTexture(srgbMip2);
        device.DestroyTexture(srgbTex);
        device.DestroyTexture(hdrMip2);
        device.DestroyTexture(hdrPyramid);
        device.DestroyTexture(hdrSrc);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void PersistentCrossFrameSrvTables_EliminateSteadyStateCreationsAndSafelyInvalidateOnDestroyAndUpdate(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        const int matCount = 8;
        const int stripW = 4;
        const int width = matCount * stripW;
        const int height = 4;

        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));

        // Verify disabled switch falls back cleanly to per-frame transient SRV tables.
        string? prevPersistent = Environment.GetEnvironmentVariable(D3D12OptimizationPolicy.EnvPersistentSrvTables);
        try
        {
            Environment.SetEnvironmentVariable(D3D12OptimizationPolicy.EnvPersistentSrvTables, "0");
            using var transientDev = new Device(forceSoftware: software, frameCount: 2);
            Assert.False(transientDev.PersistentSrvTablesEnabled);
            transientDev.ValidateMessages();
        }
        finally
        {
            Environment.SetEnvironmentVariable(D3D12OptimizationPolicy.EnvPersistentSrvTables, prevPersistent);
        }

        using var device = new Device(forceSoftware: software, frameCount: 2);
        Assert.True(device.PersistentSrvTablesEnabled);

        var pipeline = CreateTexturedPipeline(device);
        float[] vertices = [-1f, -1f, -1f, 3f, 3f, -1f];
        ushort[] indices = [0, 1, 2];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
        var sampler = device.CreateSampler(new(0, 1));
        var target = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
        var secondary = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource));
        float[] white = [1f, 1f, 1f, 1f];
        var cb = device.CreateBuffer(MemoryMarshal.AsBytes(white.AsSpan()), PreviewBufferKind.Constant);

        var textures = new GpuTextureHandle[matCount];
        for (int m = 0; m < matCount; m++)
        {
            byte r = (byte)(30 + m * 28);
            byte g = (byte)(240 - m * 25);
            byte b = (byte)((m * 53) & 0xFF);
            textures[m] = device.CreateTexture(
                new(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource, Mutable: true),
                [r, g, b, 255, r, g, b, 255, r, g, b, 255, r, g, b, 255]);
        }

        long createdAfterFrame0 = 0;
        long writesAfterFrame0 = 0;
        long persistentHitsAfterFrame0 = 0;

        for (int frame = 0; frame < 5; frame++)
        {
            device.ClearColor(target, new(0, 0, 0, 1));
            device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 0, 16);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            for (int m = 0; m < matCount; m++)
            {
                device.SetRenderPass(new(target, default, pipeline, m * stripW, 0, stripW, height));
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, textures[m]);
                device.DrawIndexed(3);
            }
            byte[] px = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
            for (int m = 0; m < matCount; m++)
            {
                int off = (m * stripW + 1) * 4;
                Assert.Equal((byte)(30 + m * 28), px[off]);
                Assert.Equal((byte)(240 - m * 25), px[off + 1]);
                Assert.Equal((byte)((m * 53) & 0xFF), px[off + 2]);
                Assert.Equal((byte)255, px[off + 3]);
            }

            if (frame == 0)
            {
                createdAfterFrame0 = device.DescriptorsCreated;
                writesAfterFrame0 = device.DescriptorWrites;
                persistentHitsAfterFrame0 = device.PersistentSrvTableHits;
                Assert.True(device.PersistentSrvActiveTables >= matCount);
            }
        }

        // Steady-state frames 1..4 must create ZERO new SRV descriptors while serving all 32 draws from persistent tables.
        Assert.Equal(0L, device.DescriptorsCreated - createdAfterFrame0);
        Assert.Equal(0L, device.DescriptorWrites - writesAfterFrame0);
        Assert.Equal(matCount * 4L, device.PersistentSrvTableHits - persistentHitsAfterFrame0);

        // In-place texture update transitions COPY_DEST -> SRV cleanly and reflects updated pixels with zero SRV recreation.
        long createdBeforeUpdate = device.DescriptorsCreated;
        device.UpdateTexture2D(textures[2], [11, 22, 233, 255, 11, 22, 233, 255, 11, 22, 233, 255, 11, 22, 233, 255], rowPitch: 8);
        device.SetRenderPass(new(target, default, pipeline, 2 * stripW, 0, stripW, height));
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 0, 16);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, textures[2]);
        device.DrawIndexed(3);
        byte[] afterUpdatePx = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
        int updatedOff = (2 * stripW + 1) * 4;
        Assert.Equal(new byte[] { 11, 22, 233, 255 }, afterUpdatePx[updatedOff..(updatedOff + 4)]);
        Assert.Equal(createdBeforeUpdate, device.DescriptorsCreated);

        // Destroying a cached texture while work is recording must evict & fence-retire its persistent table immediately.
        device.SetRenderPass(new(target, default, pipeline, 0, 0, stripW, height));
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, textures[0]);
        device.DrawIndexed(3);
        long evictionsBefore = device.PersistentSrvTableEvictions;
        device.DestroyTexture(textures[0]);
        Assert.True(device.PersistentSrvTableEvictions > evictionsBefore);

        // Replacement texture renders cleanly on the next frame with zero Debug Layer errors.
        textures[0] = device.CreateTexture(
            new(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            [200, 150, 50, 255, 200, 150, 50, 255, 200, 150, 50, 255, 200, 150, 50, 255]);
        device.SubmitOffscreenFrame();
        device.ClearColor(target, new(0, 0, 0, 1));
        device.SetRenderPass(new(target, default, pipeline, 0, 0, stripW, height));
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cb, 0, 16);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, textures[0]);
        device.DrawIndexed(3);
        byte[] replacementPx = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(new byte[] { 200, 150, 50, 255 }, replacementPx[0..4]);

        // Verify ValidateReadAccess fast-path still rejects active render target read-write overlaps even on cached SRVs.
        device.SetRenderPass(new(secondary, default, pipeline, 0, 0, width, height));
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, target);
        device.DrawIndexed(3); // Caches 'target' in persistent SRV table.
        device.SetRenderPass(new(target, default, pipeline, 0, 0, width, height));
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, target);
        Assert.Contains("both reading and writing", Assert.Throws<InvalidOperationException>(() => device.DrawIndexed(3)).Message);

        for (int m = 0; m < matCount; m++) device.DestroyTexture(textures[m]);
        device.DestroyTexture(secondary);
        device.DestroyTexture(target);
        device.DestroyBuffer(cb);
        device.DestroyBuffer(vb);
        device.DestroyBuffer(ib);
        device.DestroySampler(sampler);
        device.DestroyGraphicsPipeline(pipeline);
        device.ValidateMessages();
        output.WriteLine($"software={software}, persistentHits={device.PersistentSrvTableHits}, persistentMisses={device.PersistentSrvTableMisses}, evictions={device.PersistentSrvTableEvictions}");
    }
}
