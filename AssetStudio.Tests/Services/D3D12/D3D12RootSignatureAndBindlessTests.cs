using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;

namespace AssetStudio.Tests.Services.D3D12;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12RootSignatureAndBindlessTests(ITestOutputHelper output)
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

    private const string AlternateTexturedPs = """
        cbuffer MaterialData : register(b0) { float4 tint; };
        Texture2D<float4> albedo : register(t0);
        SamplerState linearSampler : register(s0);
        float4 main(float4 pos : SV_Position) : SV_Target {
            float4 c = albedo.SampleLevel(linearSampler, float2(0.5, 0.5), 0);
            return saturate(c * tint);
        }
        """;

    [StructLayout(LayoutKind.Sequential)]
    private struct BindlessDrawEntry
    {
        public uint TexIdx;
        public uint SampIdx;
        public float U;
        public float V;
    }

    [Fact]
    public void ProfileAndBindlessSwitchSelectionValidateInputs()
    {
        Assert.Equal("ps_6_6", D3D12ShaderCompiler.Profile(ShaderPreviewProgramKind.Pixel, 0x66, 0x66));
        Assert.Equal("cs_6_6", D3D12ShaderCompiler.Profile(ShaderPreviewProgramKind.Compute, 0x68, 0x66));
        Assert.Equal("vs_6_0", D3D12ShaderCompiler.Profile(ShaderPreviewProgramKind.Vertex, 0x68));
        Assert.Throws<NotSupportedException>(() => D3D12ShaderCompiler.Profile(ShaderPreviewProgramKind.Pixel, 0x65, 0x66));
        Assert.True(D3D12ShaderCompiler.UsesDynamicResources("Texture2D<float4> t = ResourceDescriptorHeap[0];"));
        Assert.True(D3D12ShaderCompiler.UsesDynamicResources("SamplerState s = SamplerDescriptorHeap[0];"));
        Assert.False(D3D12ShaderCompiler.UsesDynamicResources("Texture2D<float4> t : register(t0);"));

        Assert.True(Device.SelectBindless(null, hardwareSupported: true));
        Assert.False(Device.SelectBindless(null, hardwareSupported: false));
        Assert.False(Device.SelectBindless("0", hardwareSupported: true));
        Assert.True(Device.SelectBindless("1", hardwareSupported: true));
        Assert.Throws<NotSupportedException>(() => Device.SelectBindless("1", hardwareSupported: false));
        Assert.Throws<ArgumentException>(() => Device.SelectBindless("invalid", hardwareSupported: true));
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void RootCbvsAndSplitSrvTablesReuseDescriptorsWhenOnlyPerDrawConstantsChange(bool software)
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

        byte[] rootCbvPixels = RunStripScene(software, useRootCbvs: true, out long rootCalls, out long rootReuses,
            out long tableMisses, out long tableHits, out long descReuses, out long writesDuringDraws);
        byte[] tableCbvPixels = RunStripScene(software, useRootCbvs: false, out long fallbackRootCalls, out _,
            out _, out _, out _, out _);

        Assert.Equal(tableCbvPixels, rootCbvPixels);
        Assert.Equal(0L, fallbackRootCalls);
        Assert.True(rootCalls >= 16L);
        Assert.True(rootReuses >= 3L);
        Assert.Equal(1L, tableMisses);
        Assert.True(tableHits >= 18L);
        Assert.True(descReuses >= 18L);
        Assert.Equal(0L, writesDuringDraws);

        static byte[] RunStripScene(
            bool forceSoftware,
            bool useRootCbvs,
            out long rootCbvCalls,
            out long rootCbvReuses,
            out long tableMisses,
            out long tableHits,
            out long descReuses,
            out long writesDuringChangedCbDraws)
        {
            using var device = new Device(forceSoftware: forceSoftware) { UseRootCbvs = useRootCbvs };
            Assert.Equal(forceSoftware, device.IsSoftware);

            var pipeline = device.CreateGraphicsPipeline(new(
                new(D3D11SourceCompiler.Compile(QuadVs, "vs_5_0"), [], []),
                new(D3D11SourceCompiler.Compile(TexturedPs, "ps_5_0"), [], []),
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                [new("POSITION", 0, 0, 2)], 8));

            const int stripCount = 16;
            const int stripWidth = 4;
            int width = (stripCount + 1) * stripWidth;
            float[] vertices = [-1f, -1f, -1f, 3f, 3f, -1f];
            ushort[] indices = [0, 1, 2];
            var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
            var tex = device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), [255, 255, 255, 255]);
            var sampler = device.CreateSampler(new(0, 1));
            var target = device.CreateTexture(new(width, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

            byte[] ringBytes = new byte[stripCount * 256];
            for (int i = 0; i < stripCount; i++)
            {
                var slice = MemoryMarshal.Cast<byte, float>(ringBytes.AsSpan(i * 256, 16));
                slice[0] = i / 15f;
                slice[1] = (15 - i) / 15f;
                slice[2] = (i % 4) / 3f;
                slice[3] = 1f;
            }
            var cbRing = device.CreateBuffer(ringBytes, PreviewBufferKind.Constant);

            device.ClearColor(target, new(0.5f, 0.5f, 0.5f, 1f));
            device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);

            long writesAfterFirstDraw = 0;
            for (int i = 0; i < stripCount; i++)
            {
                device.SetRenderPass(new(target, default, pipeline, i * stripWidth, 0, stripWidth, 2));
                device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, cbRing, i * 256, 16);
                device.DrawIndexed(3);
                if (i == 0) writesAfterFirstDraw = device.DescriptorWrites;
            }
            writesDuringChangedCbDraws = device.DescriptorWrites - writesAfterFirstDraw;

            for (int r = 0; r < 3; r++)
                device.DrawIndexed(3);

            // Unbound CBV must resolve safely to a zeroed constant buffer with no page fault or Debug Layer error.
            device.SetRenderPass(new(target, default, pipeline, stripCount * stripWidth, 0, stripWidth, 2));
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, default);
            device.DrawIndexed(3);

            byte[] pixels = device.ReadPixels(target, width, 2, PreviewTextureFormat.Rgba8Unorm);
            for (int i = 0; i < stripCount; i++)
            {
                int px = (i * stripWidth + 1) * 4;
                Assert.Equal((byte)MathF.Round(i / 15f * 255f), pixels[px]);
                Assert.Equal((byte)MathF.Round((15 - i) / 15f * 255f), pixels[px + 1]);
                Assert.Equal((byte)MathF.Round((i % 4) / 3f * 255f), pixels[px + 2]);
                Assert.Equal((byte)255, pixels[px + 3]);
            }
            int nullStripPx = (stripCount * stripWidth + 1) * 4;
            Assert.Equal(new byte[] { 0, 0, 0, 0 }, pixels[nullStripPx..(nullStripPx + 4)]);

            rootCbvCalls = device.RootCbvCalls;
            rootCbvReuses = device.RootCbvReuses;
            tableMisses = device.TableCacheMisses;
            tableHits = device.TableCacheHits;
            descReuses = device.DescriptorReuses;

            device.DestroyTexture(target);
            device.DestroyBuffer(cbRing);
            device.DestroySampler(sampler);
            device.DestroyTexture(tex);
            device.DestroyBuffer(ib);
            device.DestroyBuffer(vb);
            device.DestroyGraphicsPipeline(pipeline);
            device.ValidateMessages();
            return pixels;
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void RootSignatureCacheMultiSpaceAndBudgetOverflowFallbackWorkCleanly(bool software)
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

        var vs = D3D11SourceCompiler.Compile(QuadVs, "vs_5_0");
        var ps1 = D3D11SourceCompiler.Compile(TexturedPs, "ps_5_0");
        var ps2 = D3D11SourceCompiler.Compile(AlternateTexturedPs, "ps_5_0");
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off };

        var pipe1 = device.CreateGraphicsPipeline(new(new(vs, [], []), new(ps1, [], []), state, [new("POSITION", 0, 0, 2)], 8));
        long missesAfterFirst = device.RootSignatureCacheMisses;
        long hitsBeforeSecond = device.RootSignatureCacheHits;
        var pipe2 = device.CreateGraphicsPipeline(new(new(vs, [], []), new(ps2, [], []), state, [new("POSITION", 0, 0, 2)], 8));
        Assert.Equal(missesAfterFirst, device.RootSignatureCacheMisses);
        Assert.Equal(hitsBeforeSecond + 1L, device.RootSignatureCacheHits);
        device.DestroyGraphicsPipeline(pipe2);
        device.DestroyGraphicsPipeline(pipe1);

        if (!D3D12ShaderCompiler.IsAvailable)
        {
            Assert.Throws<NotSupportedException>(() =>
                D3D12ShaderCompiler.Compile(
                    "[numthreads(1,1,1)] void main() {}",
                    "main",
                    ShaderPreviewProgramKind.Compute,
                    device.ShaderModel,
                    default));
            Assert.False(device.CanCompileGpuDrivenShaders);
            device.ValidateMessages();
            return;
        }

        const string multiSpaceCs = """
            cbuffer LeftCb : register(b0, space1) { uint leftMul; uint leftAdd; };
            cbuffer RightCb : register(b0, space2) { uint rightMul; uint rightAdd; };
            StructuredBuffer<uint> leftIn : register(t0, space1);
            StructuredBuffer<uint> rightIn : register(t0, space2);
            RWStructuredBuffer<uint> dst : register(u0, space1);
            [numthreads(4, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID) {
                dst[id.x] = (leftIn[id.x] * leftMul + leftAdd) + (rightIn[id.x] * rightMul + rightAdd);
            }
            """;
        byte[] msCode = D3D12ShaderCompiler.Compile(multiSpaceCs, "main", ShaderPreviewProgramKind.Compute, device.ShaderModel, default);
        var msKernel = new ShaderPreviewComputeKernel("MultiSpaceRootCbv", "main",
            new ShaderPreviewStage(msCode, [], []), 4, 1, 1, []) { IrFormat = ShaderIrFormat.Dxil };
        var msPipe = device.CreateComputePipeline(new(msKernel));

        var cbLeft = device.CreateBuffer(MemoryMarshal.AsBytes(new uint[] { 3u, 5u, 0u, 0u }.AsSpan()), PreviewBufferKind.Constant);
        var cbRight = device.CreateBuffer(MemoryMarshal.AsBytes(new uint[] { 7u, 11u, 0u, 0u }.AsSpan()), PreviewBufferKind.Constant);
        var inLeft = device.CreateComputeBuffer(4, sizeof(uint));
        var inRight = device.CreateComputeBuffer(4, sizeof(uint));
        var outBuf = device.CreateComputeBuffer(4, sizeof(uint));
        device.WriteComputeBuffer(inLeft, MemoryMarshal.AsBytes(new uint[] { 1u, 2u, 3u, 4u }.AsSpan()));
        device.WriteComputeBuffer(inRight, MemoryMarshal.AsBytes(new uint[] { 10u, 20u, 30u, 40u }.AsSpan()));

        const int space1Slot0 = (1 << 16) | 0;
        const int space2Slot0 = (2 << 16) | 0;
        device.ClearBindings();
        device.BindComputePipeline(msPipe);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, space1Slot0, cbLeft);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, space2Slot0, cbRight);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, space1Slot0, inLeft);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, space2Slot0, inRight);
        device.SetComputeOutput(space1Slot0, outBuf);
        device.Dispatch(1, 1, 1);

        var msResult = MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(outBuf).AsSpan()).ToArray();
        Assert.Equal(new uint[] { 89u, 162u, 235u, 308u }, msResult);

        // 34 scalar CBVs exceed 64 root DWORDs (68 > 64), verifying partial promotion + overflow CBV table.
        const int cbvCount = 34;
        var sb = new StringBuilder();
        for (int i = 0; i < cbvCount; i++)
            sb.Append($"cbuffer C{i} : register(b{i}) {{ float4 v{i}; }};\n");
        sb.Append("float4 main(float4 pos : SV_Position) : SV_Target {\n    float4 acc = float4(0, 0, 0, 0);\n");
        for (int i = 0; i < cbvCount; i++)
            sb.Append($"    acc += v{i};\n");
        sb.Append("    return acc;\n}\n");

        byte[] overflowVs = D3D12ShaderCompiler.Compile(
            "float4 main(uint id : SV_VertexID) : SV_Position { return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1); }",
            "main", ShaderPreviewProgramKind.Vertex, device.ShaderModel, default);
        byte[] overflowPs = D3D12ShaderCompiler.Compile(sb.ToString(), "main", ShaderPreviewProgramKind.Pixel, device.ShaderModel, default);
        var overflowPipe = device.CreateGraphicsPipeline(new(
            new(overflowVs, [], []), new(overflowPs, [], []), state, [], 0));

        var overflowTarget = device.CreateTexture(new(4, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        var cbs = new GpuBufferHandle[cbvCount];
        device.ClearBindings();
        device.SetRenderPass(new(overflowTarget, default, overflowPipe, 0, 0, 4, 4));
        for (int i = 0; i < cbvCount; i++)
        {
            float[] val = [1f / 68f, 2f / 68f, i == cbvCount - 1 ? 0.5f : 0f, 1f / 34f];
            cbs[i] = device.CreateBuffer(MemoryMarshal.AsBytes(val.AsSpan()), PreviewBufferKind.Constant);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, i, cbs[i]);
        }
        device.DrawVertices(3);
        byte[] overflowPixels = device.ReadPixels(overflowTarget, 4, 4, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(overflowPixels[0], (byte)125, (byte)130);
        Assert.InRange(overflowPixels[1], (byte)252, (byte)255);
        Assert.InRange(overflowPixels[2], (byte)125, (byte)130);
        Assert.InRange(overflowPixels[3], (byte)252, (byte)255);

        for (int i = 0; i < cbvCount; i++) device.DestroyBuffer(cbs[i]);
        device.DestroyTexture(overflowTarget);
        device.DestroyGraphicsPipeline(overflowPipe);
        device.DestroyComputeBuffer(outBuf);
        device.DestroyComputeBuffer(inRight);
        device.DestroyComputeBuffer(inLeft);
        device.DestroyBuffer(cbRight);
        device.DestroyBuffer(cbLeft);
        device.DestroyComputePipeline(msPipe);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void RootConstantsWorkInGraphicsComputeAndExecuteIndirectWithConstantArguments(bool software)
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
        Assert.True(device.Capabilities.SupportsPushConstants);

        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetPushConstants(new byte[4], byteOffset: -4));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetPushConstants(new byte[4], byteOffset: 2));
        Assert.Throws<ArgumentException>(() => device.SetPushConstants(new byte[3], byteOffset: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetPushConstants(new byte[260], byteOffset: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.SetPushConstants(ReadOnlySpan<byte>.Empty, byteOffset: 260));

        if (!D3D12ShaderCompiler.IsAvailable)
        {
            Assert.Throws<NotSupportedException>(() =>
                D3D12ShaderCompiler.Compile(
                    "[numthreads(1,1,1)] void main() {}",
                    "main",
                    ShaderPreviewProgramKind.Compute,
                    device.ShaderModel,
                    default));
            Assert.False(device.CanCompileGpuDrivenShaders);
            device.ValidateMessages();
            return;
        }

        const string pushComputeHlsl = """
            cbuffer Push : register(b0, space999) { uint scale; uint bias; };
            RWStructuredBuffer<uint> dst : register(u0);
            [numthreads(4, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID) {
                dst[id.x] = id.x * scale + bias;
            }
            """;
        byte[] pushCsBytes = D3D12ShaderCompiler.Compile(pushComputeHlsl, "main", ShaderPreviewProgramKind.Compute, device.ShaderModel, default);
        var pushKernel = new ShaderPreviewComputeKernel("PushCompute", "main",
            new ShaderPreviewStage(pushCsBytes, [], []), 4, 1, 1, []) { IrFormat = ShaderIrFormat.Dxil };
        var pushCsPipe = device.CreateComputePipeline(new(pushKernel));
        var csOut = device.CreateComputeBuffer(4, sizeof(uint));

        device.ClearBindings();
        device.BindComputePipeline(pushCsPipe);
        device.SetComputeOutput(0, csOut);
        device.SetPushConstants(MemoryMarshal.AsBytes(new uint[] { 5u, 10u }.AsSpan()));
        device.Dispatch(1, 1, 1);
        Assert.Equal(new uint[] { 10u, 15u, 20u, 25u }, MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(csOut).AsSpan()).ToArray());

        // Partial offset update changes only bias while keeping scale intact.
        device.SetPushConstants(MemoryMarshal.AsBytes(new uint[] { 100u }.AsSpan()), byteOffset: 4);
        device.Dispatch(1, 1, 1);
        Assert.Equal(new uint[] { 100u, 105u, 110u, 115u }, MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(csOut).AsSpan()).ToArray());
        Assert.True(device.RootConstantCalls >= 2L);

        const string indirectConstVs = """
            cbuffer DrawPush : register(b0, space999) { uint drawIndex; };
            struct VsOut { float4 pos : SV_Position; nointerpolation uint drawId : TEXCOORD0; };
            VsOut main(float2 pos : POSITION) {
                VsOut o;
                float xMin = -1.0 + (float)drawIndex * 0.25;
                float xMax = xMin + 0.25;
                float x = pos.x < 0.0 ? xMin : xMax;
                o.pos = float4(x, pos.y, 0.0, 1.0);
                o.drawId = drawIndex;
                return o;
            }
            """;
        const string indirectConstPs = """
            StructuredBuffer<float4> palette : register(t0);
            struct VsOut { float4 pos : SV_Position; nointerpolation uint drawId : TEXCOORD0; };
            float4 main(VsOut input) : SV_Target {
                return palette[input.drawId];
            }
            """;

        byte[] indVsBytes = D3D12ShaderCompiler.Compile(indirectConstVs, "main", ShaderPreviewProgramKind.Vertex, device.ShaderModel, default);
        byte[] indPsBytes = D3D12ShaderCompiler.Compile(indirectConstPs, "main", ShaderPreviewProgramKind.Pixel, device.ShaderModel, default);
        var indPipe = device.CreateGraphicsPipeline(new(
            new(indVsBytes, [], []), new(indPsBytes, [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            [new("POSITION", 0, 0, 2)], 8));

        const int drawCount = 8;
        const int stripW = 4;
        const int targetW = drawCount * stripW;
        float[] quadVerts = [-1f, -1f, -1f, 1f, 1f, 1f, 1f, -1f];
        ushort[] quadIdx = [0, 1, 2, 0, 2, 3];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(quadVerts.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(quadIdx.AsSpan()), PreviewBufferKind.Index16);

        float[] paletteData = new float[drawCount * 4];
        for (int i = 0; i < drawCount; i++)
        {
            paletteData[i * 4 + 0] = (i + 1) / 8f;
            paletteData[i * 4 + 1] = (8 - i) / 8f;
            paletteData[i * 4 + 2] = (i & 1) == 0 ? 1f : 0.25f;
            paletteData[i * 4 + 3] = 1f;
        }
        var palette = device.CreateBuffer(MemoryMarshal.AsBytes(paletteData.AsSpan()), PreviewBufferKind.StructuredShaderResource, structureStride: 16);
        var target = device.CreateTexture(new(targetW, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

        const int cmdStride = 24;
        var args = device.CreateIndirectArgumentsBufferWithStride(drawCount, cmdStride);
        uint[] cmdWords = new uint[drawCount * 6];
        for (int i = 0; i < drawCount; i++)
        {
            cmdWords[i * 6 + 0] = (uint)i; // root constant drawIndex
            cmdWords[i * 6 + 1] = 6u;      // IndexCountPerInstance
            cmdWords[i * 6 + 2] = 1u;      // InstanceCount
            cmdWords[i * 6 + 3] = 0u;      // StartIndexLocation
            cmdWords[i * 6 + 4] = 0u;      // BaseVertexLocation
            cmdWords[i * 6 + 5] = 0u;      // StartInstanceLocation
        }
        device.UpdateIndirectArgumentsBufferBytes(args, 0, cmdWords);

        device.ClearBindings();
        device.ClearColor(target, new(0, 0, 0, 1));
        device.SetRenderPass(new(target, default, indPipe, 0, 0, targetW, 4));
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 0, palette);
        device.MultiDrawIndexedIndirectWithRootConstants(args, 0, drawCount, num32BitConstants: 1);

        byte[] allStrips = device.ReadPixels(target, targetW, 4, PreviewTextureFormat.Rgba8Unorm);
        for (int i = 0; i < drawCount; i++)
        {
            int px = (i * stripW + 1) * 4;
            Assert.InRange(Math.Abs(allStrips[px] - (int)MathF.Round(paletteData[i * 4] * 255f)), 0, 1);
            Assert.InRange(Math.Abs(allStrips[px + 1] - (int)MathF.Round(paletteData[i * 4 + 1] * 255f)), 0, 1);
            Assert.InRange(Math.Abs(allStrips[px + 2] - (int)MathF.Round(paletteData[i * 4 + 2] * 255f)), 0, 1);
            Assert.Equal((byte)255, allStrips[px + 3]);
        }

        // Count-buffered indirect root-constant draws + immediate post-indirect CPU SetPushConstants draw.
        var counterBuf = device.CreateComputeBuffer(1, sizeof(uint));
        device.WriteComputeBuffer(counterBuf, MemoryMarshal.AsBytes(new uint[] { 5u }.AsSpan()));
        device.ClearColor(target, new(0, 0, 0, 1));
        device.SetPushConstants(MemoryMarshal.AsBytes(new uint[] { 7u }.AsSpan()));
        device.MultiDrawIndexedIndirectCountWithRootConstants(args, 0, counterBuf, 0, drawCount, num32BitConstants: 1);
        // After ExecuteIndirect overwrote root constants on GPU, a direct draw must re-emit CPU push constant 7.
        device.DrawIndexed(6);

        byte[] partialStrips = device.ReadPixels(target, targetW, 4, PreviewTextureFormat.Rgba8Unorm);
        for (int i = 0; i < 5; i++)
        {
            int px = (i * stripW + 1) * 4;
            Assert.InRange(Math.Abs(partialStrips[px] - (int)MathF.Round(paletteData[i * 4] * 255f)), 0, 1);
        }
        // Strips 5 and 6 were skipped by count=5 and remain black.
        for (int i = 5; i < 7; i++)
        {
            int px = (i * stripW + 1) * 4;
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, partialStrips[px..(px + 4)]);
        }
        // Strip 7 was drawn by the direct DrawIndexed with CPU push constant 7.
        int strip7Px = (7 * stripW + 1) * 4;
        Assert.InRange(Math.Abs(partialStrips[strip7Px] - (int)MathF.Round(paletteData[7 * 4] * 255f)), 0, 1);

        device.DestroyComputeBuffer(counterBuf);
        device.DestroyIndirectArgumentsBuffer(args);
        device.DestroyTexture(target);
        device.DestroyBuffer(palette);
        device.DestroyBuffer(ib);
        device.DestroyBuffer(vb);
        device.DestroyGraphicsPipeline(indPipe);
        device.DestroyComputeBuffer(csOut);
        device.DestroyComputePipeline(pushCsPipe);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void LinearUploadArenaSuballocatesDynamicConstantUpdatesWithoutSteadyStateCreations(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Direct3D 12 is unavailable on this platform.");
            return;
        }

        const string sumPs = """
            cbuffer PerFrame : register(b0) { float4 dynamicTint; float4 extra; };
            cbuffer Persistent : register(b1) { float4 baseOffset; };
            float4 main(float4 pos : SV_Position) : SV_Target {
                return saturate(dynamicTint + extra + baseOffset);
            }
            """;

        using var route = GraphicsRouting.Push(new GraphicsRoute(
            ShaderPreviewBackendKind.Direct3D12,
            ShaderTranslationPolicy.Compatibility,
            RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
        using var device = new Device(forceSoftware: software, frameCount: 2);

        var pipeline = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(QuadVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(sumPs, "ps_5_0"), [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            [new("POSITION", 0, 0, 2)], 8));

        float[] vertices = [-1f, -1f, -1f, 3f, 3f, -1f];
        ushort[] indices = [0, 1, 2];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
        var target = device.CreateTexture(new(48, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

        const int cbCount = 12;
        var dynamicCbs = new GpuBufferHandle[cbCount];
        for (int i = 0; i < cbCount; i++)
            dynamicCbs[i] = device.CreateBuffer(new byte[32], PreviewBufferKind.Constant, mutable: true);

        var persistentCb = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);
        device.UpdateBuffer(persistentCb, MemoryMarshal.AsBytes(new float[] { 0f, 0.25f, 0f, 0f }.AsSpan()));

        long dynCreationsAfterWarmup = 0;
        long arenaAllocsAfterWarmup = 0;

        for (int frame = 0; frame < 8; frame++)
        {
            device.ClearColor(target, new(0, 0, 0, 1));
            device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, persistentCb);
            for (int i = 0; i < cbCount; i++)
            {
                // Write only first 16 bytes so trailing 16 bytes ("extra") must stay zeroed.
                float[] tint = [(i + 1) / 12f, 0f, ((frame + i) % 4) / 3f, 1f];
                device.UpdateBuffer(dynamicCbs[i], MemoryMarshal.AsBytes(tint.AsSpan()));
                device.SetRenderPass(new(target, default, pipeline, i * 4, 0, 4, 2));
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, dynamicCbs[i]);
                device.DrawIndexed(3);
            }
            byte[] pixels = device.ReadPixels(target, 48, 2, PreviewTextureFormat.Rgba8Unorm);
            for (int i = 0; i < cbCount; i++)
            {
                int px = (i * 4 + 1) * 4;
                Assert.InRange(Math.Abs(pixels[px] - (int)MathF.Round((i + 1) / 12f * 255f)), 0, 1);
                Assert.InRange(Math.Abs(pixels[px + 1] - 64), 0, 1);
                Assert.InRange(Math.Abs(pixels[px + 2] - (int)MathF.Round(((frame + i) % 4) / 3f * 255f)), 0, 1);
                Assert.Equal((byte)255, pixels[px + 3]);
            }
            if (frame == 2)
            {
                dynCreationsAfterWarmup = device.DynamicUploadCreations;
                arenaAllocsAfterWarmup = device.ArenaAllocations;
            }
        }

        Assert.Equal(dynCreationsAfterWarmup, device.DynamicUploadCreations);
        Assert.True(device.ArenaAllocations >= arenaAllocsAfterWarmup + 5L * cbCount);

        for (int i = 0; i < cbCount; i++) device.DestroyBuffer(dynamicCbs[i]);
        device.DestroyBuffer(persistentCb);
        device.DestroyTexture(target);
        device.DestroyBuffer(ib);
        device.DestroyBuffer(vb);
        device.DestroyGraphicsPipeline(pipeline);
        Assert.True(device.TrimUnusedMemory().ReclaimedBytes > 0);
        var metrics = device.CaptureDetailedMemoryMetrics();
        Assert.Equal(0L, metrics.PersistentlyMappedBytes);
        Assert.Equal(0L, metrics.StagingBuffersBytes);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void ShaderModel66BindlessHeapsSampleDivergentTexturesRecycleSlotsSafelyAndMatchTraditionalPath(bool software)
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

        if (!device.BindlessEnabled || !D3D12ShaderCompiler.IsAvailable)
        {
            output.WriteLine($"{device.Diagnostics}: bindless={device.BindlessEnabled}, dxc={D3D12ShaderCompiler.IsAvailable}.");
            if (!device.BindlessEnabled)
            {
                Assert.False(device.Capabilities.SupportsGlobalBindlessHeap);
                Assert.Equal(0, device.Capabilities.MaxBindlessTextures);
            }
            device.ValidateMessages();
            return;
        }

        Assert.True(device.Capabilities.SupportsGlobalBindlessHeap);
        Assert.True(device.Capabilities.SupportsPartiallyBoundDescriptors);
        Assert.True(device.Capabilities.SupportsUpdateAfterBindDescriptors);
        Assert.True(device.Capabilities.MaxBindlessTextures > 65536);

        // Exercise dynamic heap growth across both persistent view and sampler heaps.
        device.InitialBindlessViewCapacity = 4;
        device.InitialBindlessSamplerCapacity = 4;

        const string bindlessVs = """
            float4 main(uint id : SV_VertexID) : SV_Position {
                return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1);
            }
            """;
        const string bindlessPs = """
            cbuffer Push : register(b0, space999) {
                uint metaBufIdx;
                uint columnCount;
                uint pad0;
                uint pad1;
            };
            struct Entry {
                uint texIdx;
                uint sampIdx;
                float2 uv;
            };
            float4 main(float4 pos : SV_Position) : SV_Target {
                uint col = min((uint)pos.x / 4u, columnCount - 1u);
                StructuredBuffer<Entry> entries = ResourceDescriptorHeap[metaBufIdx];
                Entry e = entries[col];
                Texture2D<float4> tex = ResourceDescriptorHeap[NonUniformResourceIndex(e.texIdx)];
                SamplerState samp = SamplerDescriptorHeap[NonUniformResourceIndex(e.sampIdx)];
                return tex.SampleLevel(samp, e.uv, 0);
            }
            """;

        byte[] blVsBytes = D3D12ShaderCompiler.Compile(bindlessVs, "main", ShaderPreviewProgramKind.Vertex, device.ShaderModel, 0x66, default);
        byte[] blPsBytes = D3D12ShaderCompiler.Compile(bindlessPs, "main", ShaderPreviewProgramKind.Pixel, device.ShaderModel, 0x66, default);
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off };
        var bindlessPipe = device.CreateGraphicsPipeline(new(new(blVsBytes, [], []), new(blPsBytes, [], []), state, [], 0));

        const string tradPs = """
            Texture2D<float4> tex : register(t0);
            SamplerState samp : register(s0);
            cbuffer UvCb : register(b0) { float4 uvData; };
            float4 main(float4 pos : SV_Position) : SV_Target {
                return tex.SampleLevel(samp, uvData.xy, 0);
            }
            """;
        var tradPipe = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(bindlessVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(tradPs, "ps_5_0"), [], []), state, [], 0));

        const int texCount = 8;
        const int colCount = texCount + 1; // last column tests fallback slot 0
        const int colWidth = 4;
        const int targetW = colCount * colWidth;

        byte[][] texColors =
        [
            [255, 0, 0, 255],
            [0, 255, 0, 255],
            [0, 0, 255, 255],
            [255, 255, 0, 255],
            [255, 0, 255, 255],
            [0, 255, 255, 255],
            [192, 64, 32, 255],
            [64, 192, 128, 255]
        ];
        var textures = new GpuTextureHandle[texCount];
        var texHandles = new Device.BindlessHandle[texCount];
        for (int i = 0; i < texCount; i++)
        {
            byte[] data = new byte[2 * 2 * 4];
            for (int p = 0; p < 4; p++) texColors[i].CopyTo(data, p * 4);
            textures[i] = device.CreateTexture(new(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), data);
            texHandles[i] = device.RegisterBindlessTexture(textures[i]);
            Assert.True(device.IsBindlessHandleValid(texHandles[i]));
            Assert.Equal(texHandles[i].Index, device.AllocateGlobalBindlessTextureIndex(textures[i]));
        }

        PreviewSamplerDesc[] samplerDescs =
        [
            new(0, 1),
            new(1, 1),
            new(0, 0),
            new(1, 0),
            new(2, 1)
        ];
        var samplers = new GpuSamplerHandle[samplerDescs.Length];
        var samplerHandles = new Device.BindlessHandle[samplerDescs.Length];
        for (int i = 0; i < samplerDescs.Length; i++)
        {
            samplers[i] = device.CreateSampler(samplerDescs[i]);
            samplerHandles[i] = device.RegisterBindlessSampler(samplers[i]);
            Assert.True(device.IsBindlessHandleValid(samplerHandles[i], isSampler: true));
        }

        Assert.True(device.BindlessHeapGrows >= 2L);
        Assert.Equal(0u, device.AllocateGlobalBindlessTextureIndex(default));
        Assert.Equal(0u, device.AllocateGlobalBindlessSamplerIndex(default));

        var entries = new BindlessDrawEntry[colCount];
        for (int i = 0; i < texCount; i++)
        {
            entries[i] = new BindlessDrawEntry
            {
                TexIdx = texHandles[i].Index,
                SampIdx = i == 0 ? 0u : samplerHandles[i % samplerHandles.Length].Index,
                U = 0.5f,
                V = 0.5f
            };
        }
        entries[texCount] = new BindlessDrawEntry { TexIdx = 0u, SampIdx = 0u, U = 0.5f, V = 0.5f };

        var metaBuf = device.CreateComputeBuffer(colCount, Marshal.SizeOf<BindlessDrawEntry>());
        device.WriteComputeBuffer(metaBuf, MemoryMarshal.AsBytes(entries.AsSpan()));
        var metaHandle = device.RegisterBindlessBuffer(metaBuf);

        var bindlessTarget = device.CreateTexture(new(targetW, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        var tradTarget = device.CreateTexture(new(targetW, 4, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

        device.ClearBindings();
        device.ClearColor(bindlessTarget, new(0, 0, 0, 0));
        device.SetRenderPass(new(bindlessTarget, default, bindlessPipe, 0, 0, targetW, 4));
        device.SetPushConstants(MemoryMarshal.AsBytes(new uint[] { metaHandle.Index, colCount, 0u, 0u }.AsSpan()));
        device.DrawVertices(3);
        byte[] bindlessPixels = device.ReadPixels(bindlessTarget, targetW, 4, PreviewTextureFormat.Rgba8Unorm);

        // Render the exact same scene via traditional descriptor tables and verify exact pixel parity.
        var uvCb = device.CreateBuffer(MemoryMarshal.AsBytes(new float[] { 0.5f, 0.5f, 0f, 0f }.AsSpan()), PreviewBufferKind.Constant);
        device.ClearBindings();
        device.ClearColor(tradTarget, new(0, 0, 0, 0));
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, uvCb);
        for (int i = 0; i < texCount; i++)
        {
            device.SetRenderPass(new(tradTarget, default, tradPipe, i * colWidth, 0, colWidth, 4));
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, textures[i]);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, i == 0 ? samplers[1] : samplers[i % samplerHandles.Length]);
            device.DrawVertices(3);
        }
        byte[] tradPixels = device.ReadPixels(tradTarget, targetW, 4, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(tradPixels, bindlessPixels);

        int fallbackPx = (texCount * colWidth + 1) * 4;
        Assert.Equal(new byte[] { 0, 0, 0, 0 }, bindlessPixels[fallbackPx..(fallbackPx + 4)]);

        // Live UpdateTexture2D on an existing bindless texture is immediately reflected without re-registration.
        byte[] updatedColor = [32, 224, 240, 255];
        byte[] updatedData = new byte[2 * 2 * 4];
        for (int p = 0; p < 4; p++) updatedColor.CopyTo(updatedData, p * 4);
        device.UpdateTexture2D(textures[3], updatedData, 2 * 4);

        device.ClearBindings();
        device.SetRenderPass(new(bindlessTarget, default, bindlessPipe, 0, 0, targetW, 4));
        device.SetPushConstants(MemoryMarshal.AsBytes(new uint[] { metaHandle.Index, colCount, 0u, 0u }.AsSpan()));
        device.DrawVertices(3);
        byte[] afterUpdate = device.ReadPixels(bindlessTarget, targetW, 4, PreviewTextureFormat.Rgba8Unorm);
        int col3Px = (3 * colWidth + 1) * 4;
        Assert.Equal(updatedColor, afterUpdate[col3Px..(col3Px + 4)]);

        // Fence-safe generational slot recycling after texture destruction.
        var retiredHandle = texHandles[2];
        device.DestroyTexture(textures[2]);
        textures[2] = default;
        Assert.False(device.IsBindlessHandleValid(retiredHandle));

        // Drain GPU completion so the retired slot becomes eligible for safe recycling.
        device.ClearColor(bindlessTarget, new(0, 0, 0, 1));
        _ = device.ReadPixels(bindlessTarget, targetW, 4, PreviewTextureFormat.Rgba8Unorm);

        byte[] replacementColor = [240, 48, 192, 255];
        byte[] replacementData = new byte[2 * 2 * 4];
        for (int p = 0; p < 4; p++) replacementColor.CopyTo(replacementData, p * 4);
        var replacementTex = device.CreateTexture(new(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), replacementData);
        var recycledHandle = device.RegisterBindlessTexture(replacementTex);
        Assert.True(device.BindlessSlotReuses > 0L);
        Assert.Equal(retiredHandle.Index, recycledHandle.Index);
        Assert.NotEqual(retiredHandle.Generation, recycledHandle.Generation);
        Assert.True(device.IsBindlessHandleValid(recycledHandle));
        Assert.False(device.IsBindlessHandleValid(retiredHandle));

        device.ClearBindings();
        device.SetRenderPass(new(bindlessTarget, default, bindlessPipe, 0, 0, targetW, 4));
        device.SetPushConstants(MemoryMarshal.AsBytes(new uint[] { metaHandle.Index, colCount, 0u, 0u }.AsSpan()));
        device.DrawVertices(3);
        byte[] afterRecycle = device.ReadPixels(bindlessTarget, targetW, 4, PreviewTextureFormat.Rgba8Unorm);
        int col2Px = (2 * colWidth + 1) * 4;
        Assert.Equal(replacementColor, afterRecycle[col2Px..(col2Px + 4)]);

        // SM 6.6 bindless compute shader reading from ResourceDescriptorHeap.
        const string bindlessCs = """
            cbuffer Push : register(b0, space999) {
                uint srcBufIdx;
                uint addend;
            };
            RWStructuredBuffer<uint> dst : register(u0);
            [numthreads(4, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID) {
                StructuredBuffer<uint> src = ResourceDescriptorHeap[srcBufIdx];
                dst[id.x] = src[id.x] * 3u + addend;
            }
            """;
        byte[] blCsBytes = D3D12ShaderCompiler.Compile(bindlessCs, "main", ShaderPreviewProgramKind.Compute, device.ShaderModel, 0x66, default);
        var blCsKernel = new ShaderPreviewComputeKernel("BindlessCompute", "main",
            new ShaderPreviewStage(blCsBytes, [], []), 4, 1, 1, []) { IrFormat = ShaderIrFormat.Dxil };
        var blCsPipe = device.CreateComputePipeline(new(blCsKernel));
        var csIn = device.CreateComputeBuffer(4, sizeof(uint));
        var csOut = device.CreateComputeBuffer(4, sizeof(uint));
        device.WriteComputeBuffer(csIn, MemoryMarshal.AsBytes(new uint[] { 2u, 4u, 6u, 8u }.AsSpan()));
        var csInHandle = device.RegisterBindlessBuffer(csIn);

        device.ClearBindings();
        device.BindComputePipeline(blCsPipe);
        device.SetComputeOutput(0, csOut);
        device.SetPushConstants(MemoryMarshal.AsBytes(new uint[] { csInHandle.Index, 7u }.AsSpan()));
        device.Dispatch(1, 1, 1);
        Assert.Equal(new uint[] { 13u, 19u, 25u, 31u }, MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(csOut).AsSpan()).ToArray());

        // Cross-submission bindless DEFAULT buffer read followed by a write in the same submission.
        device.Dispatch(1, 1, 1);
        device.WriteComputeBuffer(csIn, MemoryMarshal.AsBytes(new uint[] { 10u, 20u, 30u, 40u }.AsSpan()));
        device.Dispatch(1, 1, 1);
        Assert.Equal(new uint[] { 37u, 67u, 97u, 127u }, MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(csOut).AsSpan()).ToArray());

        device.DestroyComputeBuffer(csOut);
        device.DestroyComputeBuffer(csIn);
        device.DestroyComputePipeline(blCsPipe);
        device.DestroyTexture(replacementTex);
        device.DestroyBuffer(uvCb);
        device.DestroyTexture(tradTarget);
        device.DestroyTexture(bindlessTarget);
        device.DestroyComputeBuffer(metaBuf);
        for (int i = 0; i < samplers.Length; i++) device.DestroySampler(samplers[i]);
        for (int i = 0; i < texCount; i++)
            if (textures[i].IsValid) device.DestroyTexture(textures[i]);
        device.DestroyGraphicsPipeline(tradPipe);
        device.DestroyGraphicsPipeline(bindlessPipe);
        device.ValidateMessages();
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void RootCbvPaddingComputeHazardAndBindlessMutationGuardsEnforceSafety(bool software)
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

        // Oversized cbuffer declaration (336 bytes) bound with a 16-byte DEFAULT and 16-byte arena CBV.
        const string bigCbPs = """
            cbuffer BigCb : register(b0) { float4 baseColor; float4 tail[20]; };
            float4 main(float4 pos : SV_Position) : SV_Target {
                return saturate(baseColor + tail[19]);
            }
            """;
        var padPipe = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(QuadVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(bigCbPs, "ps_5_0"), [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            [new("POSITION", 0, 0, 2)], 8));

        float[] vertices = [-1f, -1f, -1f, 3f, 3f, -1f];
        ushort[] indices = [0, 1, 2];
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(vertices.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
        var target = device.CreateTexture(new(8, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        var smallDefaultCb = device.CreateBuffer(MemoryMarshal.AsBytes(new float[] { 0.5f, 0.25f, 0.75f, 1f }.AsSpan()), PreviewBufferKind.Constant, mutable: false);
        var smallArenaCb = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);
        device.UpdateBuffer(smallArenaCb, MemoryMarshal.AsBytes(new float[] { 0.25f, 0.75f, 0.5f, 1f }.AsSpan()));

        device.ClearColor(target, new(0, 0, 0, 1));
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.SetRenderPass(new(target, default, padPipe, 0, 0, 4, 2));
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, smallDefaultCb);
        device.DrawIndexed(3);

        // Repeat draw with the same small CBV must reuse the cached padded address with zero extra barriers.
        long barriersAfterFirstPad = device.LegacyBarrierCount + device.EnhancedBarrierCount;
        long rootReusesBeforeRepeat = device.RootCbvReuses;
        device.DrawIndexed(3);
        Assert.Equal(barriersAfterFirstPad, device.LegacyBarrierCount + device.EnhancedBarrierCount);
        Assert.True(device.RootCbvReuses > rootReusesBeforeRepeat);

        device.SetRenderPass(new(target, default, padPipe, 4, 0, 4, 2));
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, smallArenaCb);
        device.DrawIndexed(3);

        byte[] padPixels = device.ReadPixels(target, 8, 2, PreviewTextureFormat.Rgba8Unorm);
        Assert.InRange(Math.Abs(padPixels[4] - 128), 0, 1);
        Assert.InRange(Math.Abs(padPixels[5] - 64), 0, 1);
        Assert.InRange(Math.Abs(padPixels[6] - 191), 0, 1);
        Assert.Equal((byte)255, padPixels[7]);
        Assert.InRange(Math.Abs(padPixels[20] - 64), 0, 1);
        Assert.InRange(Math.Abs(padPixels[21] - 191), 0, 1);
        Assert.InRange(Math.Abs(padPixels[22] - 128), 0, 1);
        Assert.Equal((byte)255, padPixels[23]);

        // Large (> 4 KiB) array constant buffer bound with partial slices stays in the CBV table
        // with zero GPU padding copies and zero mid-pass barriers across changing slices.
        const string largeArrayCbPs = """
            cbuffer InstArray : register(b0) { float4 entries[512]; };
            float4 main(float4 pos : SV_Position) : SV_Target {
                return saturate(entries[0] + entries[511]);
            }
            """;
        var largeCbPipe = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(QuadVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(largeArrayCbPs, "ps_5_0"), [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            [new("POSITION", 0, 0, 2)], 8));
        byte[] ringSliceData = new byte[4 * 256];
        for (int s = 0; s < 4; s++)
        {
            var color = MemoryMarshal.Cast<byte, float>(ringSliceData.AsSpan(s * 256, 16));
            color[0] = (s + 1) * 0.25f;
            color[1] = 0.5f;
            color[2] = 1f - s * 0.25f;
            color[3] = 1f;
        }
        var largeRing = device.CreateBuffer(ringSliceData, PreviewBufferKind.Constant, mutable: false);
        device.ClearColor(target, new(0, 0, 0, 1));
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.SetRenderPass(new(target, default, largeCbPipe, 0, 0, 2, 2));
        device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, largeRing, 0, 256);
        device.DrawIndexed(3);
        long barriersAfterFirstLargeSlice = device.LegacyBarrierCount + device.EnhancedBarrierCount;
        for (int s = 1; s < 4; s++)
        {
            device.SetRenderPass(new(target, default, largeCbPipe, s * 2, 0, 2, 2));
            device.SetConstantBufferRange(ShaderPreviewProgramKind.Pixel, 0, largeRing, s * 256, 256);
            device.DrawIndexed(3);
        }
        Assert.Equal(barriersAfterFirstLargeSlice, device.LegacyBarrierCount + device.EnhancedBarrierCount);
        byte[] largeSlicePixels = device.ReadPixels(target, 8, 2, PreviewTextureFormat.Rgba8Unorm);
        for (int s = 0; s < 4; s++)
        {
            int px = (s * 2) * 4;
            Assert.InRange(Math.Abs(largeSlicePixels[px] - (int)MathF.Round((s + 1) * 0.25f * 255f)), 0, 1);
            Assert.InRange(Math.Abs(largeSlicePixels[px + 1] - 128), 0, 1);
            Assert.InRange(Math.Abs(largeSlicePixels[px + 2] - (int)MathF.Round((1f - s * 0.25f) * 255f)), 0, 1);
            Assert.Equal((byte)255, largeSlicePixels[px + 3]);
        }
        device.DestroyBuffer(largeRing);
        device.DestroyGraphicsPipeline(largeCbPipe);

        // Compute SRV/UAV read-write hazard detection must fire even when the SRV table MRU is warm.
        const string copyCs = """
            StructuredBuffer<uint> src : register(t0);
            RWStructuredBuffer<uint> dst : register(u0);
            [numthreads(4, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID) {
                dst[id.x] = src[id.x] + 1u;
            }
            """;
        var csKernel = new ShaderPreviewComputeKernel("HazardCheck", "main",
            new ShaderPreviewStage(D3D11SourceCompiler.Compile(copyCs, "cs_5_0"), [], []), 4, 1, 1, []);
        var csPipe = device.CreateComputePipeline(new(csKernel));
        var bufA = device.CreateComputeBuffer(4, sizeof(uint));
        var bufB = device.CreateComputeBuffer(4, sizeof(uint));
        device.WriteComputeBuffer(bufA, MemoryMarshal.AsBytes(new uint[] { 1u, 2u, 3u, 4u }.AsSpan()));

        device.ClearBindings();
        device.BindComputePipeline(csPipe);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, bufA);
        device.SetComputeOutput(0, bufB);
        device.Dispatch(1, 1, 1);
        // Repeat once to warm the SRV table MRU cache before aliasing u0 to bufA without rebinding t0.
        device.Dispatch(1, 1, 1);
        device.SetComputeOutput(0, bufA);
        Assert.Throws<InvalidOperationException>(() => device.Dispatch(1, 1, 1));
        device.SetComputeOutput(0, bufB);
        device.Dispatch(1, 1, 1);
        Assert.Equal(new uint[] { 2u, 3u, 4u, 5u }, MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(bufB).AsSpan()).ToArray());

        // Bindless buffer registration rejects constant buffers and blocks live rename until freed.
        if (device.BindlessEnabled)
        {
            Assert.Throws<InvalidDataException>(() => device.RegisterBindlessBuffer(smallDefaultCb));
            Assert.Throws<InvalidDataException>(() => device.RegisterBindlessBuffer(smallArenaCb));

            var dynSrv = device.CreateBuffer(new byte[16], PreviewBufferKind.StructuredShaderResource, mutable: true, structureStride: 4);
            var handle = device.RegisterBindlessBuffer(dynSrv);
            Assert.True(device.IsBindlessHandleValid(handle));
            Assert.Throws<InvalidOperationException>(() => device.UpdateBuffer(dynSrv, new byte[16]));
            Assert.Throws<InvalidOperationException>(() => device.MapDynamicBuffer(dynSrv, noOverwrite: false));
            nint mapped = device.MapDynamicBuffer(dynSrv, noOverwrite: true);
            Assert.NotEqual(nint.Zero, mapped);
            device.UnmapDynamicBuffer(dynSrv);
            device.FreeGlobalBindlessBufferIndex(dynSrv);
            Assert.False(device.IsBindlessHandleValid(handle));
            device.UpdateBuffer(dynSrv, new byte[16]);
            device.DestroyBuffer(dynSrv);
        }

        device.DestroyComputeBuffer(bufB);
        device.DestroyComputeBuffer(bufA);
        device.DestroyComputePipeline(csPipe);
        device.DestroyBuffer(smallArenaCb);
        device.DestroyBuffer(smallDefaultCb);
        device.DestroyTexture(target);
        device.DestroyBuffer(ib);
        device.DestroyBuffer(vb);
        device.DestroyGraphicsPipeline(padPipe);
        device.ValidateMessages();
    }
}
