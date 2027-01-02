#nullable enable
using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Pipelines;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsQuaternion = System.Numerics.Quaternion;
using NumericsVector2 = System.Numerics.Vector2;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.Services.D3D12;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12QueuesParallelAndPerfTests(ITestOutputHelper output)
{
    private const string TexturedQuadVs = """
        struct VsIn { float2 pos : POSITION; float2 uv : TEXCOORD0; };
        struct VsOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
        VsOut main(VsIn input) {
            VsOut o;
            o.pos = float4(input.pos, 0, 1);
            o.uv = input.uv;
            return o;
        }
        """;

    private const string TexturedStructuredPs = """
        Texture2D<float4> albedo : register(t0);
        StructuredBuffer<float4> tintBuf : register(t1);
        SamplerState pointSampler : register(s0);
        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
            return albedo.SampleLevel(pointSampler, uv, 0) * tintBuf[0];
        }
        """;

    private const string AsyncFillCs = """
        cbuffer FillParams : register(b0) { float4 baseColor; uint width; uint height; uint2 pad; };
        RWStructuredBuffer<float4> outBuf : register(u0);
        RWTexture2D<float4> outTex : register(u1);
        [numthreads(8, 8, 1)]
        void main(uint3 id : SV_DispatchThreadID) {
            if (id.x >= width || id.y >= height) return;
            float fx = (id.x + 0.5f) / (float)width;
            float fy = (id.y + 0.5f) / (float)height;
            float4 c = float4(saturate(baseColor.x * fx + 0.25f), saturate(baseColor.y * fy + 0.25f), baseColor.z, 1.0f);
            outTex[id.xy] = c;
            outBuf[id.y * width + id.x] = c;
        }
        """;

    private const string AsyncConsumeAndScaleCs = """
        cbuffer ScaleParams : register(b0) { uint width; uint height; float gain; uint pad; };
        Texture2D<float4> srcTex : register(t0);
        StructuredBuffer<float4> srcBuf : register(t1);
        RWStructuredBuffer<float4> dstBuf : register(u0);
        RWTexture2D<float4> dstTex : register(u1);
        [numthreads(8, 8, 1)]
        void main(uint3 id : SV_DispatchThreadID) {
            if (id.x >= width || id.y >= height) return;
            float4 t = srcTex.Load(int3(id.xy, 0));
            float4 b = srcBuf[id.y * width + id.x];
            float4 combined = saturate(0.5f * (t + b) * gain);
            combined.w = 1.0f;
            dstTex[id.xy] = combined;
            dstBuf[id.y * width + id.x] = combined;
        }
        """;

    private const string SampleComputePs = """
        Texture2D<float4> computeTex : register(t0);
        StructuredBuffer<float4> computeBuf : register(t1);
        SamplerState pointSampler : register(s0);
        float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
            float4 texVal = computeTex.SampleLevel(pointSampler, uv, 0);
            float4 bufVal = computeBuf[0];
            return float4(texVal.rg, bufVal.b, 1.0f);
        }
        """;

    private const string ColoredStripVs = """
        struct VsIn { float2 pos : POSITION; float4 color : COLOR0; };
        struct VsOut { float4 pos : SV_Position; float4 color : COLOR0; };
        VsOut main(VsIn input) {
            VsOut o;
            o.pos = float4(input.pos, 0, 1);
            o.color = input.color;
            return o;
        }
        """;

    private const string ColoredStripPs = """
        float4 main(float4 pos : SV_Position, float4 color : COLOR0) : SV_Target {
            return color;
        }
        """;

    private const string PacketQuadVs = """
        float4 main(float2 pos : POSITION) : SV_Position {
            return float4(pos, 0, 1);
        }
        """;

    private const string PacketTintPs = """
        cbuffer TintCb : register(b0) { float4 tint; };
        float4 main(float4 pos : SV_Position) : SV_Target {
            return tint;
        }
        """;

    private const string PacketTintAltPs = """
        cbuffer TintCb : register(b0) { float4 tint; };
        float4 main(float4 pos : SV_Position) : SV_Target {
            return float4(tint.rgb, tint.a);
        }
        """;

    private const string MrtThreeTargetPs = """
        cbuffer TintCb : register(b0) { float4 tint; };
        struct PsOut {
            float4 c0 : SV_Target0;
            float4 c1 : SV_Target1;
            float4 c2 : SV_Target2;
        };
        PsOut main(float4 pos : SV_Position) {
            PsOut o;
            o.c0 = float4(tint.r, 0, 0, 1);
            o.c1 = float4(0, tint.g, 0, 1);
            o.c2 = tint;
            return o;
        }
        """;

    private static IDisposable PushEnv(params (string Name, string? Value)[] pairs) => new EnvScope(pairs);

    private sealed class EnvScope : IDisposable
    {
        private readonly (string Name, string? Previous)[] _saved;

        public EnvScope((string Name, string? Value)[] pairs)
        {
            _saved = new (string, string?)[pairs.Length];
            for (int i = 0; i < pairs.Length; i++)
            {
                _saved[i] = (pairs[i].Name, Environment.GetEnvironmentVariable(pairs[i].Name));
                Environment.SetEnvironmentVariable(pairs[i].Name, pairs[i].Value);
            }
        }

        public void Dispose()
        {
            for (int i = _saved.Length - 1; i >= 0; i--)
            {
                Environment.SetEnvironmentVariable(_saved[i].Name, _saved[i].Previous);
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PosUvVertex(float x, float y, float u, float v)
    {
        public float X = x, Y = y, U = u, V = v;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PosColorVertex(float x, float y, float r, float g, float b, float a)
    {
        public float X = x, Y = y, R = r, G = g, B = b, A = a;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AsyncFillParams
    {
        public NumericsVector4 BaseColor;
        public uint Width;
        public uint Height;
        public uint Pad0;
        public uint Pad1;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AsyncScaleParams
    {
        public uint Width;
        public uint Height;
        public float Gain;
        public uint Pad;
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void DedicatedCopyQueue_UploadsBuffersAndTexturesWithExactParityAndOverlappingStreaming(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        const int width = 32;
        const int height = 32;
        PosUvVertex[] quadVerts =
        [
            new(-1f, -1f, 0f, 1f),
            new(-1f,  1f, 0f, 0f),
            new( 1f,  1f, 1f, 0f),
            new( 1f, -1f, 1f, 1f)
        ];
        ushort[] quadIndices = [0, 1, 2, 0, 2, 3];
        byte[] texDataA = BuildCheckerRgba(width, height, seed: 3);
        byte[] texDataB = BuildCheckerRgba(width, height, seed: 11);
        NumericsVector4[] tintA = [new(0.85f, 0.95f, 0.75f, 1f)];
        NumericsVector4[] tintB = [new(0.55f, 0.80f, 1.00f, 1f)];

        byte[] directBaselineA;
        byte[] directBaselineB;
        using (PushEnv(("ASSETSTUDIO_D3D12_COPY_QUEUE", "0"), ("ASSETSTUDIO_D3D12_ENHANCED_BARRIERS", "0")))
        using (var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12)))
        using (var device = new Device(forceSoftware: software))
        {
            Assert.False(device.Capabilities.SupportsDedicatedTransferQueue);
            Assert.False(device.CopyQueueEnabled);
            directBaselineA = RenderTexturedQuad(device, width, height, quadVerts, quadIndices, texDataA, tintA);
            directBaselineB = RenderTexturedQuad(device, width, height, quadVerts, quadIndices, texDataB, tintB);
            Assert.Equal(0L, device.CopyQueueSubmissions);
            device.ValidateMessages();
        }

        bool[] barrierModes = [false, true];
        foreach (bool enhanced in barrierModes)
        {
            using var env = PushEnv(
                ("ASSETSTUDIO_D3D12_COPY_QUEUE", "1"),
                ("ASSETSTUDIO_D3D12_ENHANCED_BARRIERS", enhanced ? "1" : "0"));
            using var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
            Device device;
            try
            {
                device = new Device(forceSoftware: software);
            }
            catch (NotSupportedException) when (enhanced)
            {
                continue;
            }

            using (device)
            {
                Assert.True(device.Capabilities.SupportsDedicatedTransferQueue);
                Assert.True(device.CopyQueueEnabled);

                var pipeline = CreateTexturedStructuredPipeline(device);
                var sampler = device.CreateSampler(new(0, 1));
                var target = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

                // Upload frame 1 assets via dedicated COPY queue.
                var vbA = device.CreateBuffer(MemoryMarshal.AsBytes(quadVerts.AsSpan()), PreviewBufferKind.Vertex, mutable: false);
                var ibA = device.CreateBuffer(MemoryMarshal.AsBytes(quadIndices.AsSpan()), PreviewBufferKind.Index16, mutable: false);
                var sbA = device.CreateDeviceLocalStructuredBuffer(MemoryMarshal.AsBytes(tintA.AsSpan()), 16);
                var texA = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), texDataA);

                device.ClearColor(target, new(0, 0, 0, 1));
                device.SetRenderPass(new(target, default, pipeline, 0, 0, width, height));
                device.SetGeometry(vbA, ibA, 16, PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, texA);
                device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 1, sbA);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
                device.DrawIndexed(6);
                device.Flush();

                // Overlap next-frame uploads on COPY queue and flush asynchronously while frame 1 executes on DIRECT.
                var texB = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), texDataB);
                var sbB = device.CreateDeviceLocalStructuredBuffer(MemoryMarshal.AsBytes(tintB.AsSpan()), 16);
                ulong streamedFence = device.FlushCopyQueue();
                Assert.True(streamedFence > 0);

                byte[] copyPixelsA = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
                Assert.Equal(directBaselineA, copyPixelsA);

                // Frame 2 consumes the overlapped COPY-queue assets via GPU-side fence wait.
                device.ClearColor(target, new(0, 0, 0, 1));
                device.SetRenderPass(new(target, default, pipeline, 0, 0, width, height));
                device.SetGeometry(vbA, ibA, 16, PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, texB);
                device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 1, sbB);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
                device.DrawIndexed(6);

                byte[] copyPixelsB = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
                Assert.Equal(directBaselineB, copyPixelsB);

                var snap = device.CaptureTelemetrySnapshot();
                output.WriteLine($"D3D12 COPY queue (software={software}, enhanced={enhanced}): subs={snap.CopyQueueSubmissions}, bytes={snap.CopyQueueBytesUploaded}, waits={snap.CrossQueueFenceWaits}");
                Assert.True(snap.CopyQueueSubmissions >= 2, $"Expected >= 2 COPY submissions, got {snap.CopyQueueSubmissions}.");
                Assert.True(snap.CopyQueueBytesUploaded >= texDataA.Length + texDataB.Length);
                Assert.True(snap.CrossQueueFenceWaits >= 2);

                device.DestroyTexture(texB);
                device.DestroyBuffer(sbB);
                device.DestroyTexture(texA);
                device.DestroyBuffer(sbA);
                device.DestroyBuffer(ibA);
                device.DestroyBuffer(vbA);
                device.DestroyTexture(target);
                device.DestroySampler(sampler);
                device.DestroyGraphicsPipeline(pipeline);

                device.TrimUnusedMemory();
                var mem = device.CaptureDetailedMemoryMetrics();
                Assert.Equal(0L, mem.StagingBuffersBytes);
                Assert.Equal(0L, mem.PersistentlyMappedBytes);
                device.ValidateMessages();
            }
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void DedicatedAsyncComputeQueue_DispatchesWithGpuFenceHandoffConsecutiveChainingAndSafeImmediateRetire(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        // Verify diagnostic switch disables async compute cleanly.
        using (PushEnv(("ASSETSTUDIO_D3D12_ASYNC_COMPUTE", "0")))
        using (var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12)))
        using (var disabled = new Device(forceSoftware: software))
        {
            Assert.False(disabled.Capabilities.SupportsAsyncCompute);
            Assert.False(disabled.Capabilities.SupportsDedicatedAsyncCompute);
            var topo = disabled.QueryComputeQueueTopology();
            Assert.Null(topo.DedicatedComputeQueueFamilyIndex);
            Assert.False(topo.HasAsyncComputeQueueOnDevice);
            Assert.Throws<NotSupportedException>(() => disabled.DispatchAsync(1, 1, 1));
            Assert.Throws<NotSupportedException>(() => disabled.WaitForCompute());
            disabled.ValidateMessages();
        }

        const int width = 32;
        const int height = 32;
        PosUvVertex[] quadVerts =
        [
            new(-1f, -1f, 0f, 1f),
            new(-1f,  1f, 0f, 0f),
            new( 1f,  1f, 1f, 0f),
            new( 1f, -1f, 1f, 1f)
        ];
        ushort[] quadIndices = [0, 1, 2, 0, 2, 3];

        // Immediate destruction of resources & compute pipeline after DispatchAsync with ZERO prior DIRECT submissions.
        using (PushEnv(("ASSETSTUDIO_D3D12_ASYNC_COMPUTE", "1"), ("ASSETSTUDIO_D3D12_ENHANCED_BARRIERS", "0")))
        using (var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12)))
        using (var retireDevice = new Device(forceSoftware: software))
        {
            var fillKernel = SceneRendererBuiltinShaders.CreateComputeKernel("AsyncFillRetire", D3D11SourceCompiler.Compile(AsyncFillCs, "cs_5_0"), 8, 8, 1);
            var fillPipe = retireDevice.CreateComputePipeline(new(fillKernel));
            var tex = retireDevice.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess));
            var buf = retireDevice.CreateComputeBuffer(width * height, 16);
            var cb = retireDevice.CreateBuffer(new byte[32], PreviewBufferKind.Constant, mutable: true);
            var p = new AsyncFillParams { BaseColor = new NumericsVector4(0.5f, 0.5f, 0.5f, 1f), Width = width, Height = height };
            retireDevice.UpdateBuffer(cb, MemoryMarshal.CreateReadOnlySpan(ref p, 1));
            retireDevice.BindComputePipeline(fillPipe);
            retireDevice.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, cb);
            retireDevice.SetComputeOutput(0, buf);
            retireDevice.SetComputeOutput(1, tex);
            retireDevice.DispatchAsync((width + 7u) / 8u, (height + 7u) / 8u, 1u);

            // Destroy immediately with no DIRECT submit in between; fences must guard COM lifetimes.
            retireDevice.DestroyComputeBuffer(buf);
            retireDevice.DestroyTexture(tex);
            retireDevice.DestroyBuffer(cb);
            retireDevice.DestroyComputePipeline(fillPipe);
            retireDevice.ValidateMessages();
        }

        // Table-bound immutable DEFAULT-heap CBV (ROOT_CBV=0) + TrimUnusedMemory right after DispatchAsync.
        using (PushEnv(("ASSETSTUDIO_D3D12_ASYNC_COMPUTE", "1"), ("ASSETSTUDIO_D3D12_ROOT_CBV", "0"), ("ASSETSTUDIO_D3D12_ENHANCED_BARRIERS", "0")))
        using (var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12)))
        using (var tableCbDevice = new Device(forceSoftware: software))
        {
            var fillKernel = SceneRendererBuiltinShaders.CreateComputeKernel("AsyncTableCbFill", D3D11SourceCompiler.Compile(AsyncFillCs, "cs_5_0"), 8, 8, 1);
            var fillPipe = tableCbDevice.CreateComputePipeline(new(fillKernel));
            var tex = tableCbDevice.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess));
            var buf = tableCbDevice.CreateComputeBuffer(width * height, 16);
            var immutableParams = new AsyncFillParams { BaseColor = new NumericsVector4(0.6f, 0.4f, 0.75f, 1f), Width = width, Height = height };
            var immutableCb = tableCbDevice.CreateBuffer(MemoryMarshal.CreateReadOnlySpan(ref immutableParams, 1), PreviewBufferKind.Constant, mutable: false);

            tableCbDevice.BindComputePipeline(fillPipe);
            tableCbDevice.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, immutableCb);
            tableCbDevice.SetComputeOutput(0, buf);
            tableCbDevice.SetComputeOutput(1, tex);
            tableCbDevice.DispatchAsync((width + 7u) / 8u, (height + 7u) / 8u, 1u);
            tableCbDevice.TrimUnusedMemory();
            tableCbDevice.WaitForCompute();

            byte[] outRaw = tableCbDevice.ReadComputeBuffer(buf);
            var outVals = MemoryMarshal.Cast<byte, NumericsVector4>(outRaw);
            Assert.InRange(MathF.Abs(outVals[0].Z - 0.75f), 0f, 1e-4f);

            tableCbDevice.DestroyComputeBuffer(buf);
            tableCbDevice.DestroyTexture(tex);
            tableCbDevice.DestroyBuffer(immutableCb);
            tableCbDevice.DestroyComputePipeline(fillPipe);
            tableCbDevice.ValidateMessages();
        }

        bool[] barrierModes = [false, true];
        foreach (bool enhanced in barrierModes)
        {
            using var env = PushEnv(
                ("ASSETSTUDIO_D3D12_ASYNC_COMPUTE", "1"),
                ("ASSETSTUDIO_D3D12_ENHANCED_BARRIERS", enhanced ? "1" : "0"));
            using var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
            Device device;
            try
            {
                device = new Device(forceSoftware: software);
            }
            catch (NotSupportedException) when (enhanced)
            {
                continue;
            }

            using (device)
            {
                Assert.True(device.Capabilities.SupportsAsyncCompute);
                Assert.True(device.Capabilities.SupportsDedicatedAsyncCompute);
                var topo = device.QueryComputeQueueTopology();
                Assert.Equal(2u, topo.DedicatedComputeQueueFamilyIndex);
                Assert.True(topo.HasAsyncComputeQueueOnDevice);
                Assert.Equal(2u, topo.ComputeCapableQueueCount);

                var csKernel = SceneRendererBuiltinShaders.CreateComputeKernel("AsyncFill", D3D11SourceCompiler.Compile(AsyncFillCs, "cs_5_0"), 8, 8, 1);
                var csPipe = device.CreateComputePipeline(new(csKernel));
                var scaleKernel = SceneRendererBuiltinShaders.CreateComputeKernel("AsyncScale", D3D11SourceCompiler.Compile(AsyncConsumeAndScaleCs, "cs_5_0"), 8, 8, 1);
                var scalePipe = device.CreateComputePipeline(new(scaleKernel));
                var gfxPipe = device.CreateGraphicsPipeline(new(
                    new(D3D11SourceCompiler.Compile(TexturedQuadVs, "vs_5_0"), [], []),
                    new(D3D11SourceCompiler.Compile(SampleComputePs, "ps_5_0"), [], []),
                    new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                    [new("POSITION", 0, 0, 2), new("TEXCOORD", 0, 8, 2)], 16));
                var sampler = device.CreateSampler(new(0, 1));
                var vb = device.CreateBuffer(MemoryMarshal.AsBytes(quadVerts.AsSpan()), PreviewBufferKind.Vertex);
                var ib = device.CreateBuffer(MemoryMarshal.AsBytes(quadIndices.AsSpan()), PreviewBufferKind.Index16);
                var uavTexA = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess));
                var uavBufA = device.CreateComputeBuffer(width * height, 16);
                var uavTexB = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource | PreviewTextureUsage.UnorderedAccess));
                var uavBufB = device.CreateComputeBuffer(width * height, 16);
                var target = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                var cbParams = device.CreateBuffer(new byte[32], PreviewBufferKind.Constant, mutable: true);
                var cbScale = device.CreateBuffer(new byte[16], PreviewBufferKind.Constant, mutable: true);

                var plan = new PreviewAsyncComputeSubmissionPlan(
                    topo, UsesAsyncComputeQueue: true, UsesQueueFamilyOwnershipTransfer: false, FellBackToSingleQueue: false,
                    [], [], [], [], []);

                for (int frame = 0; frame < 3; frame++)
                {
                    float blue = 0.20f + frame * 0.15f;
                    var p = new AsyncFillParams
                    {
                        BaseColor = new NumericsVector4(0.40f, 0.30f, blue, 1f),
                        Width = width,
                        Height = height
                    };
                    var sp = new AsyncScaleParams { Width = width, Height = height, Gain = 1.5f };
                    device.UpdateBuffer(cbParams, MemoryMarshal.CreateReadOnlySpan(ref p, 1));
                    device.UpdateBuffer(cbScale, MemoryMarshal.CreateReadOnlySpan(ref sp, 1));

                    // Back-to-back DispatchAsync #1 (UAV write) -> DispatchAsync #2 (SRV read + UAV write) on COMPUTE queue.
                    device.ClearBindings();
                    device.BindComputePipeline(csPipe);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, cbParams);
                    device.SetComputeOutput(0, uavBufA);
                    device.SetComputeOutput(1, uavTexA);
                    device.DispatchAsync((width + 7u) / 8u, (height + 7u) / 8u, 1u);

                    device.ClearBindings();
                    device.BindComputePipeline(scalePipe);
                    device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, cbScale);
                    device.SetTexture(ShaderPreviewProgramKind.Compute, 0, uavTexA);
                    device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 1, uavBufA);
                    device.SetComputeOutput(0, uavBufB);
                    device.SetComputeOutput(1, uavTexB);
                    device.DispatchAsync((width + 7u) / 8u, (height + 7u) / 8u, 1u);

                    device.WaitForCompute();
                    device.SubmitComputePlan(plan);

                    device.ClearBindings();
                    device.ClearColor(target, new(0, 0, 0, 1));
                    device.SetRenderPass(new(target, default, gfxPipe, 0, 0, width, height));
                    device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
                    device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, uavTexB);
                    device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 1, uavBufB);
                    device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
                    device.DrawIndexed(6);

                    byte[] pixels = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
                    byte[] rawBuf = device.ReadComputeBuffer(uavBufB);
                    var values = MemoryMarshal.Cast<byte, NumericsVector4>(rawBuf);

                    Assert.Equal(width * height, values.Length);
                    float expectedBlueF = Math.Clamp(blue * 1.5f, 0f, 1f);
                    Assert.InRange(MathF.Abs(values[0].Z - expectedBlueF), 0f, 0.02f);

                    byte expectedBlue = (byte)MathF.Round(expectedBlueF * 255f);
                    int centerOff = ((height / 2) * width + (width / 2)) * 4;
                    Assert.InRange(Math.Abs(pixels[centerOff + 2] - expectedBlue), 0, 3);
                    Assert.Equal((byte)255, pixels[centerOff + 3]);
                    Assert.True(pixels[centerOff] > 100 && pixels[centerOff + 1] > 80);
                }

                var snap = device.CaptureTelemetrySnapshot();
                output.WriteLine($"D3D12 ASYNC COMPUTE (software={software}, enhanced={enhanced}): subs={snap.AsyncComputeSubmissions}, dispatches={snap.AsyncComputeDispatches}, waits={snap.CrossQueueFenceWaits}");
                Assert.Equal(6L, snap.AsyncComputeSubmissions);
                Assert.Equal(6L, snap.AsyncComputeDispatches);
                Assert.True(snap.CrossQueueFenceWaits >= 3L);

                // Verify DispatchAsyncCompute increments _stateEpoch when resetting buffer CPU states
                // without submitting DIRECT, so a subsequent same-submission draw hitting PersistentSrvTableCache
                // still transitions the buffer out of COMMON without skipping barriers or recreating descriptors.
                const string bufOnlyComputeHlsl = """
                    StructuredBuffer<float4> _In : register(t0);
                    RWStructuredBuffer<float4> _Out : register(u0);
                    [numthreads(1, 1, 1)]
                    void main(uint3 id : SV_DispatchThreadID) {
                        _Out[0] = _In[0];
                    }
                    """;
                var bufOnlyPipe = device.CreateComputePipeline(new(SceneRendererBuiltinShaders.CreateComputeKernel("BufOnly", D3D11SourceCompiler.Compile(bufOnlyComputeHlsl, "cs_5_0"), 1, 1, 1)));

                // Draw #1 warms persistent SRV table MRU on current submission.
                device.ClearBindings();
                device.ClearColor(target, new(0, 0, 0, 1));
                device.SetRenderPass(new(target, default, gfxPipe, 0, 0, width, height));
                device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, uavTexB);
                device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 1, uavBufB);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
                device.DrawIndexed(6);

                // Buffer-only async compute flushes the open DIRECT draw, resets uavBufB.State = 0, and advances _stateEpoch.
                ulong subBeforeAsync = device.LastSubmission;
                device.BindComputePipeline(bufOnlyPipe);
                device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, uavBufB);
                device.SetComputeOutput(0, uavBufA);
                device.DispatchAsync(1, 1, 1);
                device.WaitForCompute();
                Assert.Equal(subBeforeAsync + 1UL, device.LastSubmission);

                // Subsequent draw must hit the persistent SRV table with 0 descriptor creations,
                // re-transition uavBufB out of COMMON cleanly, and pass Debug Layer.
                long createdBeforeDraw2 = device.DescriptorsCreated;
                long persistentHitsBeforeDraw2 = device.PersistentSrvTableHits;
                device.DrawIndexed(6);
                Assert.Equal(0L, device.DescriptorsCreated - createdBeforeDraw2);
                Assert.True(device.PersistentSrvTableHits > persistentHitsBeforeDraw2);
                byte[] afterSameSubPixels = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
                int cOff = ((height / 2) * width + (width / 2)) * 4;
                Assert.Equal((byte)255, afterSameSubPixels[cOff + 3]);
                device.DestroyComputePipeline(bufOnlyPipe);

                device.DestroyBuffer(cbScale);
                device.DestroyBuffer(cbParams);
                device.DestroyTexture(target);
                device.DestroyComputeBuffer(uavBufB);
                device.DestroyTexture(uavTexB);
                device.DestroyComputeBuffer(uavBufA);
                device.DestroyTexture(uavTexA);
                device.DestroyBuffer(ib);
                device.DestroyBuffer(vb);
                device.DestroySampler(sampler);
                device.DestroyGraphicsPipeline(gfxPipe);
                device.DestroyComputePipeline(scalePipe);
                device.DestroyComputePipeline(csPipe);
                device.ValidateMessages();
            }
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void ParallelCommandRecording_MatchesSerialDeterministicallySupportsMultiStreamIndexFormatsAndCancellation(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        // Verify diagnostic switch disables parallel recording cleanly.
        using (PushEnv(("ASSETSTUDIO_D3D12_PARALLEL_RECORD", "0")))
        using (var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12)))
        using (var disabled = new Device(forceSoftware: software))
        {
            Assert.False(disabled.Capabilities.SupportsParallelRecording);
            Assert.Equal(1, disabled.ComputeAdaptiveWorkerCount(256, 4));
            disabled.ValidateMessages();
        }

        using var env = PushEnv(("ASSETSTUDIO_D3D12_PARALLEL_RECORD", "1"));
        using var routeOn = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
        using var device = new Device(forceSoftware: software);

        Assert.True(device.Capabilities.SupportsParallelRecording);
        Assert.Equal(1, device.ComputeAdaptiveWorkerCount(3));
        Assert.Equal(1, device.ComputeAdaptiveWorkerCount(16));
        int minMultiWorkers = Environment.ProcessorCount >= 2 ? 2 : 1;
        Assert.True(device.ComputeAdaptiveWorkerCount(256, 4) >= minMultiWorkers);

        const int width = 64;
        const int height = 64;
        const int drawCount = 64;

        var blendState = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZWrite = false,
            ZTest = ShaderPreviewDepth.Off,
            Blend = true,
            Source = ShaderPreviewBlend.SrcAlpha,
            Destination = ShaderPreviewBlend.OneMinusSrcAlpha,
            SourceAlpha = ShaderPreviewBlend.One,
            DestinationAlpha = ShaderPreviewBlend.OneMinusSrcAlpha
        };

        var stripPipe = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(ColoredStripVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(ColoredStripPs, "ps_5_0"), [], []),
            blendState,
            [new("POSITION", 0, 0, 2), new("COLOR", 0, 8, 4)], 24));

        // Build 64 overlapping translucent triangles where execution order determines the final blended pixel.
        var verts = new PosColorVertex[drawCount * 3];
        var indices = new uint[drawCount * 3];
        var indirectArgs = new uint[drawCount * 5];
        for (int i = 0; i < drawCount; i++)
        {
            float shift = (i / (float)drawCount) * 0.6f - 0.3f;
            float r = ((i * 37) % 255) / 255f;
            float g = ((i * 73) % 255) / 255f;
            float b = ((i * 113) % 255) / 255f;
            float a = 0.22f;
            int v0 = i * 3;
            verts[v0] = new PosColorVertex(-0.9f + shift, -0.9f, r, g, b, a);
            verts[v0 + 1] = new PosColorVertex(0.0f + shift, 0.9f, r, g, b, a);
            verts[v0 + 2] = new PosColorVertex(0.9f + shift, -0.9f, r, g, b, a);
            indices[v0] = (uint)v0;
            indices[v0 + 1] = (uint)(v0 + 1);
            indices[v0 + 2] = (uint)(v0 + 2);

            int a0 = i * 5;
            indirectArgs[a0] = 3u;
            indirectArgs[a0 + 1] = 1u;
            indirectArgs[a0 + 2] = (uint)v0;
            indirectArgs[a0 + 3] = 0u;
            indirectArgs[a0 + 4] = 0u;
        }

        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index);
        var argsBuf = device.CreateIndirectArgumentsBuffer(drawCount);
        device.UpdateIndirectArgumentsBuffer(argsBuf, indirectArgs);
        var target = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

        // Serial indirect baseline
        device.ClearColor(target, new(0.1f, 0.1f, 0.1f, 1f));
        device.SetRenderPass(new(target, default, stripPipe, 0, 0, width, height));
        device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
        device.MultiDrawIndexedIndirect(argsBuf, 0, drawCount);
        byte[] serialIndirectPixels = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);

        // Parallel indirect across 4 worker command lists
        device.ClearColor(target, new(0.1f, 0.1f, 0.1f, 1f));
        device.SetRenderPass(new(target, default, stripPipe, 0, 0, width, height));
        device.SetGeometry(vb, ib, 24, PreviewPrimitiveTopology.TriangleList);
        device.DrawIndexedIndirectParallel(argsBuf, 0, drawCount, workers: 4);
        byte[] parallelIndirectPixels = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);

        Assert.Equal(serialIndirectPixels, parallelIndirectPixels);
        Assert.True(device.ParallelRecordPasses >= 1L);
        Assert.True(device.ParallelCommandListsSubmitted >= minMultiWorkers);

        // Multi-stream (InputSlot 0 + InputSlot 1 varying independently) + alternating 16-bit and 32-bit index formats.
        var multiStreamPipe = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(ColoredStripVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(ColoredStripPs, "ps_5_0"), [], []),
            blendState,
            [new("POSITION", 0, 0, 2, InputSlot: 0), new("COLOR", 0, 0, 4, InputSlot: 1)], 8));
        float[] triPos = [-1f, -1f, -1f, 3f, 3f, -1f];
        ushort[] triIdx16 = [0, 1, 2];
        uint[] triIdx32 = [0u, 1u, 2u];
        var posVb = device.CreateBuffer(MemoryMarshal.AsBytes(triPos.AsSpan()), PreviewBufferKind.Vertex);
        var triIb16 = device.CreateBuffer(MemoryMarshal.AsBytes(triIdx16.AsSpan()), PreviewBufferKind.Index16);
        var triIb32 = device.CreateBuffer(MemoryMarshal.AsBytes(triIdx32.AsSpan()), PreviewBufferKind.Index);
        var colorVbs = new GpuBufferHandle[drawCount];
        for (int i = 0; i < drawCount; i++)
        {
            NumericsVector4 c = new(((i * 29) % 255) / 255f, ((i * 59) % 255) / 255f, ((i * 89) % 255) / 255f, 0.14f);
            NumericsVector4[] triColors = [c, c, c];
            colorVbs[i] = device.CreateBuffer(MemoryMarshal.AsBytes(triColors.AsSpan()), PreviewBufferKind.Vertex);
        }

        byte[] RecordMultiStreamPackets(int requestedWorkers)
        {
            device.ClearColor(target, new(0.05f, 0.08f, 0.12f, 1f));
            device.SetRenderPass(new(target, default, multiStreamPipe, 0, 0, width, height));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.BeginParallelPacketCapture(drawCount, estimatedViewsPerPacket: 2);
            var packets = new Device.ParallelDrawPacket[drawCount];
            Span<GpuVertexStreamBinding> streams = stackalloc GpuVertexStreamBinding[2];
            for (int i = 0; i < drawCount; i++)
            {
                streams[0] = new(posVb, 8);
                streams[1] = new(colorVbs[i], 16);
                device.SetVertexStreams(streams, (i & 1) == 0 ? triIb16 : triIb32);
                packets[i] = device.CaptureCurrentDrawPacket(indexed: true, count: 3);
            }
            device.RecordDrawPacketsParallel(packets, requestedWorkers);
            return device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
        }

        byte[] serialPacketPixels = RecordMultiStreamPackets(requestedWorkers: 1);
        long passesBefore = device.ParallelRecordPasses;
        long listsBefore = device.ParallelCommandListsSubmitted;
        byte[] parallelPacketPixels = RecordMultiStreamPackets(requestedWorkers: 4);

        Assert.Equal(serialPacketPixels, parallelPacketPixels);
        Assert.Equal(passesBefore + 1L, device.ParallelRecordPasses);
        Assert.True(device.ParallelCommandListsSubmitted >= listsBefore + minMultiWorkers);

        // Cancellation safety: pre-cancelled token aborts cleanly without corrupting subsequent rendering.
        using var cts = new CancellationTokenSource();
        cts.Cancel();
        device.ClearColor(target, new(0.2f, 0.3f, 0.4f, 1f));
        device.SetRenderPass(new(target, default, multiStreamPipe, 0, 0, width, height));
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.BeginParallelPacketCapture(drawCount, estimatedViewsPerPacket: 2);
        var cancelPackets = new Device.ParallelDrawPacket[drawCount];
        Span<GpuVertexStreamBinding> cancelStreams = [new(posVb, 8), new(colorVbs[0], 16)];
        device.SetVertexStreams(cancelStreams, triIb16);
        for (int i = 0; i < drawCount; i++)
            cancelPackets[i] = device.CaptureCurrentDrawPacket(indexed: true, count: 3);
        Assert.Throws<OperationCanceledException>(() => device.RecordDrawPacketsParallel(cancelPackets, requestedWorkers: 4, cancellationToken: cts.Token));

        byte[] postCancelPixels = RecordMultiStreamPackets(requestedWorkers: 4);
        Assert.Equal(serialPacketPixels, postCancelPixels);

        // Deferred per-worker CBV descriptor writes (overflow CBV > 4 KiB -> TableKind.Cbv) + root-arg deduplication.
        const string overflowCbvPs = """
            cbuffer SharedTint : register(b0) { float4 _SharedTint; };
            cbuffer LargePalette : register(b1) { float4 _Palette[300]; };
            float4 main(float4 pos : SV_Position, float4 col : COLOR) : SV_Target {
                return col * _SharedTint + _Palette[299] * 0.25;
            }
            """;
        var overflowPipe = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(ColoredStripVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(overflowCbvPs, "ps_5_0"), [], []),
            blendState,
            [new("POSITION", 0, 0, 2, InputSlot: 0), new("COLOR", 0, 0, 4, InputSlot: 1)], 8));
        var sharedCb = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
        NumericsVector4 sharedTint = new(0.8f, 0.9f, 0.7f, 1f);
        device.UpdateBuffer(sharedCb, MemoryMarshal.CreateReadOnlySpan(ref sharedTint, 1));
        var paletteCbs = new GpuBufferHandle[4];
        for (int p = 0; p < paletteCbs.Length; p++)
        {
            byte[] palBytes = new byte[300 * 16];
            MemoryMarshal.Write(palBytes.AsSpan(299 * 16, 16), new NumericsVector4(0.1f * (p + 1), 0.2f * (p + 1), 0.15f * (p + 1), 0.1f));
            paletteCbs[p] = device.CreateBuffer(palBytes, PreviewBufferKind.Constant);
        }

        byte[] RecordOverflowCbvPackets(int requestedWorkers)
        {
            device.ClearColor(target, new(0.05f, 0.08f, 0.12f, 1f));
            device.SetRenderPass(new(target, default, overflowPipe, 0, 0, width, height));
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, sharedCb);
            device.BeginParallelPacketCapture(drawCount, estimatedViewsPerPacket: 4);
            var packets = new Device.ParallelDrawPacket[drawCount];
            Span<GpuVertexStreamBinding> streams = stackalloc GpuVertexStreamBinding[2];
            for (int i = 0; i < drawCount; i++)
            {
                streams[0] = new(posVb, 8);
                streams[1] = new(colorVbs[i], 16);
                device.SetVertexStreams(streams, triIb16);
                device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, paletteCbs[i % paletteCbs.Length]);
                packets[i] = device.CaptureCurrentDrawPacket(indexed: true, count: 3);
            }
            device.RecordDrawPacketsParallel(packets, requestedWorkers);
            return device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
        }

        byte[] serialOverflowPixels = RecordOverflowCbvPackets(requestedWorkers: 1);
        long workerDescsBefore = device.ParallelWorkerDescriptorsCreated;
        byte[] parallelOverflowPixels = RecordOverflowCbvPackets(requestedWorkers: 4);
        Assert.Equal(serialOverflowPixels, parallelOverflowPixels);
        Assert.True(device.ParallelWorkerDescriptorsCreated - workerDescsBefore >= drawCount,
            $"Expected workers to write >= {drawCount} deferred CBV descriptors in parallel, got {device.ParallelWorkerDescriptorsCreated - workerDescsBefore}.");

        // Verify workerCount <= 1 serial fallback cleanly invalidates compute root/heap state on the same submission.
        const string syncComputeHlsl = """
            cbuffer Scale : register(b0) { float4 _Value; };
            RWStructuredBuffer<float4> _Out : register(u0);
            [numthreads(1, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID) {
                _Out[id.x] = _Value;
            }
            """;
        var syncCsPipe = device.CreateComputePipeline(new(SceneRendererBuiltinShaders.CreateComputeKernel("SyncCs", D3D11SourceCompiler.Compile(syncComputeHlsl, "cs_5_0"), 1, 1, 1)));
        var syncCsOut = device.CreateComputeBuffer(4, 16);
        var syncCsCbA = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
        var syncCsCbB = device.CreateBuffer(new byte[256], PreviewBufferKind.Constant, mutable: true);
        NumericsVector4 valA = new(1f, 2f, 3f, 4f);
        NumericsVector4 valB = new(5f, 6f, 7f, 8f);
        device.UpdateBuffer(syncCsCbA, MemoryMarshal.CreateReadOnlySpan(ref valA, 1));
        device.UpdateBuffer(syncCsCbB, MemoryMarshal.CreateReadOnlySpan(ref valB, 1));

        device.BindComputePipeline(syncCsPipe);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, syncCsCbA);
        device.SetComputeOutput(0, syncCsOut);
        device.Dispatch(1, 1, 1);

        // Interleave workerCount <= 1 RecordDrawPacketsParallel on the SAME submission (calls SetDescriptorHeaps on ActiveCommands).
        device.ClearColor(target, new(0.05f, 0.08f, 0.12f, 1f));
        device.SetRenderPass(new(target, default, overflowPipe, 0, 0, width, height));
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, sharedCb);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 1, paletteCbs[0]);
        device.BeginParallelPacketCapture(4, estimatedViewsPerPacket: 4);
        var smallPkts = new Device.ParallelDrawPacket[4];
        Span<GpuVertexStreamBinding> sStreams = [new(posVb, 8), new(colorVbs[0], 16)];
        device.SetVertexStreams(sStreams, triIb16);
        for (int i = 0; i < 4; i++)
            smallPkts[i] = device.CaptureCurrentDrawPacket(indexed: true, count: 3);
        device.RecordDrawPacketsParallel(smallPkts, requestedWorkers: 1);

        // Subsequent compute dispatch on the same submission must rebind compute root signature & tables cleanly.
        device.BindComputePipeline(syncCsPipe);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Compute, 0, syncCsCbB);
        device.SetComputeOutput(0, syncCsOut);
        device.Dispatch(1, 1, 1);
        var csOutValues = MemoryMarshal.Cast<byte, NumericsVector4>(device.ReadComputeBuffer(syncCsOut));
        Assert.Equal(valB, csOutValues[0]);

        // Verify multi-packet parallel capture rejects graphics passes with append/UAV targets.
        var appendBuf = device.CreateAppendBuffer(4, 16);
        device.SetRenderPass(new(target, default, multiStreamPipe, 0, 0, width, height, AppendTarget: appendBuf));
        device.SetVertexStreams(sStreams, triIb16);
        device.BeginParallelPacketCapture(1, estimatedViewsPerPacket: 2);
        Assert.Throws<InvalidOperationException>(() => device.CaptureCurrentDrawPacket(indexed: true, count: 3));
        device.AbortParallelPacketCapture();
        device.DestroyAppendBuffer(appendBuf);

        device.DestroyBuffer(syncCsCbB);
        device.DestroyBuffer(syncCsCbA);
        device.DestroyComputeBuffer(syncCsOut);
        device.DestroyComputePipeline(syncCsPipe);

        for (int p = 0; p < paletteCbs.Length; p++) device.DestroyBuffer(paletteCbs[p]);
        device.DestroyBuffer(sharedCb);
        device.DestroyGraphicsPipeline(overflowPipe);

        output.WriteLine($"D3D12 Parallel Recording (software={software}): passes={device.ParallelRecordPasses}, workerCmdLists={device.ParallelCommandListsSubmitted}, workerDescs={device.ParallelWorkerDescriptorsCreated}");

        for (int i = 0; i < drawCount; i++) device.DestroyBuffer(colorVbs[i]);
        device.DestroyBuffer(triIb32);
        device.DestroyBuffer(triIb16);
        device.DestroyBuffer(posVb);
        device.DestroyGraphicsPipeline(multiStreamPipe);
        device.DestroyTexture(target);
        device.DestroyIndirectArgumentsBuffer(argsBuf);
        device.DestroyBuffer(ib);
        device.DestroyBuffer(vb);
        device.DestroyGraphicsPipeline(stripPipe);
        device.ValidateMessages();
    }

    [Fact]
    public void SimdInstancePackingAabbBoundsAndFrustumCulling_MatchScalarReferenceWithinTolerance()
    {
        const int instCount = 129;
        var draws = new Scene3DShaderDraw[instCount];
        for (int i = 0; i < instCount; i++)
        {
            NumericsMatrix4x4 world;
            if (i == 0)
            {
                world = NumericsMatrix4x4.Identity;
            }
            else if (i == 1)
            {
                world = NumericsMatrix4x4.CreateScale(0f, 1f, 1f);
            }
            else if (i == 2)
            {
                world = NumericsMatrix4x4.CreateScale(-2.5f, 1.3f, 0.7f)
                    * NumericsMatrix4x4.CreateFromYawPitchRoll(0.4f, -0.3f, 0.9f)
                    * NumericsMatrix4x4.CreateTranslation(12f, -4f, 7.5f);
            }
            else if (i == 3)
            {
                world = NumericsMatrix4x4.CreatePerspectiveFieldOfView(1.0f, 1.5f, 0.1f, 50f);
            }
            else
            {
                float a = i * 0.17f;
                var rot = NumericsMatrix4x4.CreateFromQuaternion(NumericsQuaternion.Normalize(
                    NumericsQuaternion.CreateFromYawPitchRoll(a, a * 0.7f, -a * 0.3f)));
                var scale = NumericsMatrix4x4.CreateScale(0.25f + (i % 7) * 0.4f, (i % 2 == 0 ? 1f : -1f) * (0.5f + (i % 5) * 0.3f), 0.8f + (i % 3) * 0.5f);
                var shear = NumericsMatrix4x4.Identity;
                if (i % 5 == 0) shear.M12 = 0.25f;
                var tr = NumericsMatrix4x4.CreateTranslation(MathF.Sin(a) * 20f, MathF.Cos(a) * 10f, (i - 64) * 0.5f);
                world = scale * shear * rot * tr;
            }

            NumericsVector4 lmSt = (i % 3 == 0)
                ? NumericsVector4.Zero
                : new NumericsVector4(0.5f, 0.25f, (i % 4) * 0.25f, (i % 2) * 0.5f);

            draws[i] = new Scene3DShaderDraw(
                ItemIndex: i,
                MaterialKey: 1,
                MeshKey: 1,
                WorldUnity: world,
                ViewDepth: 1f,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0,
                LightmapScaleOffset: lmSt);
        }

        var scalarOut = new FallbackInstanceData[instCount];
        var simdOut = new FallbackInstanceData[instCount];
        foreach (bool hasLightmap in new[] { false, true })
        {
            ShaderPreviewRenderer.SceneRenderer.PackFallbackInstancesScalar(draws, hasLightmap, scalarOut);
            ShaderPreviewRenderer.SceneRenderer.PackFallbackInstancesSimd(draws, hasLightmap, simdOut);

            for (int i = 0; i < instCount; i++)
            {
                AssertMatrixClose(scalarOut[i].ObjectToWorld, simdOut[i].ObjectToWorld, 1e-6f);
                AssertMatrixClose(scalarOut[i].WorldToObject, simdOut[i].WorldToObject, 5e-6f);
                AssertVector4Close(scalarOut[i].LightmapST, simdOut[i].LightmapST, 1e-6f);
            }
        }

        const int boxCount = 131;
        var centers = new NumericsVector3[boxCount];
        var extents = new NumericsVector3[boxCount];
        var scalarMins = new NumericsVector3[boxCount];
        var scalarMaxs = new NumericsVector3[boxCount];
        var simdMins = new NumericsVector3[boxCount];
        var simdMaxs = new NumericsVector3[boxCount];
        for (int i = 0; i < boxCount; i++)
        {
            centers[i] = new NumericsVector3((i - 65) * 0.75f, MathF.Sin(i) * 15f, MathF.Cos(i * 0.3f) * 30f);
            extents[i] = new NumericsVector3((i % 2 == 0 ? 1f : -1f) * (0.1f + i * 0.02f), 0.5f, (i % 3 == 0 ? -1f : 1f) * 1.25f);
        }

        ShaderPreviewRenderer.SceneRenderer.ComputeConservativeAabbBatchScalar(centers, extents, 1e-4f, scalarMins, scalarMaxs);
        ShaderPreviewRenderer.SceneRenderer.ComputeConservativeAabbBatchSimd(centers, extents, 1e-4f, simdMins, simdMaxs);
        for (int i = 0; i < boxCount; i++)
        {
            AssertVector3Close(scalarMins[i], simdMins[i], 1e-6f);
            AssertVector3Close(scalarMaxs[i], simdMaxs[i], 1e-6f);
        }

        const int cullCount = 259;
        var cullMins = new NumericsVector3[cullCount];
        var cullMaxs = new NumericsVector3[cullCount];
        for (int i = 0; i < cullCount; i++)
        {
            float x = ((i % 17) - 8) * 3.5f;
            float y = (((i / 17) % 15) - 7) * 3.0f;
            float z = -((i % 23) * 4.0f - 8.0f);
            float r = (i % 5) * 0.45f;
            cullMins[i] = new NumericsVector3(x - r, y - r, z - r);
            cullMaxs[i] = new NumericsVector3(x + r, y + r, z + r);
        }

        var view = NumericsMatrix4x4.CreateLookAt(new NumericsVector3(0f, 0f, 5f), new NumericsVector3(0f, 0f, -10f), NumericsVector3.UnitY);
        var proj = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 16f / 9f, 0.5f, 60f);
        var vp = view * proj;
        var planes = new NumericsVector4[6];
        SceneVisibility.ExtractFrustumPlanes6(in vp, reversedZ: false, planes);

        var scalarVis = new byte[cullCount];
        var simdVis = new byte[cullCount];
        ShaderPreviewRenderer.SceneRenderer.CullAabbBatchAgainstFrustum6Scalar(cullMins, cullMaxs, planes, scalarVis);
        ShaderPreviewRenderer.SceneRenderer.CullAabbBatchAgainstFrustum6Simd(cullMins, cullMaxs, planes, simdVis);

        Assert.Equal(scalarVis, simdVis);
        int visibleTotal = 0;
        for (int i = 0; i < cullCount; i++) visibleTotal += simdVis[i];
        Assert.InRange(visibleTotal, 1, cullCount - 1);
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void HotPathOptimizations_PreserveStateCacheGuardScopeConcurrencyAndPersistGpuCullBuffers(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        using var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
        using (var device = new Device(forceSoftware: software))
        {
            bool dxcAvailable = D3D12ShaderCompiler.IsAvailable;
            Assert.Equal(device.ShaderModel >= 0x60 && dxcAvailable, device.CanCompileGpuDrivenShaders);
            Assert.Equal(device.BindlessEnabled && device.ShaderModel >= 0x66 && dxcAvailable, device.CanCompileBindlessShaders);

            // Zero-allocation EnterContextScope reuse + double-dispose & cross-thread non-owner duplicate dispose safety.
            using (device.EnterContextScope()) { }
            long allocBefore = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < 100; i++)
            {
                using (device.EnterContextScope()) { }
            }
            long allocAfter = GC.GetAllocatedBytesForCurrentThread();
            Assert.Equal(0L, allocAfter - allocBefore);

            var scope = device.EnterContextScope();
            Exception? crossThreadError = null;
            var nonOwnerThread = new Thread(() =>
            {
                try { scope.Dispose(); }
                catch (Exception ex) { crossThreadError = ex; }
            }) { IsBackground = true };
            nonOwnerThread.Start();
            Assert.True(nonOwnerThread.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(crossThreadError);
            scope.Dispose();
            scope.Dispose();

            Exception? reacquireError = null;
            var reacquireThread = new Thread(() =>
            {
                try
                {
                    using (device.EnterContextScope()) { }
                }
                catch (Exception ex) { reacquireError = ex; }
            }) { IsBackground = true };
            reacquireThread.Start();
            Assert.True(reacquireThread.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(reacquireError);

            // Smart SetRenderPass avoids invalidation when only pipeline changes, AND detects in-place mutated AdditionalColorTargets.
            var pipeA = device.CreateGraphicsPipeline(new(
                new(D3D11SourceCompiler.Compile(PacketQuadVs, "vs_5_0"), [], []),
                new(D3D11SourceCompiler.Compile(PacketTintPs, "ps_5_0"), [], []),
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                [new("POSITION", 0, 0, 2)], 8));
            var pipeB = device.CreateGraphicsPipeline(new(
                new(D3D11SourceCompiler.Compile(PacketQuadVs, "vs_5_0"), [], []),
                new(D3D11SourceCompiler.Compile(PacketTintAltPs, "ps_5_0"), [], []),
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                [new("POSITION", 0, 0, 2)], 8));
            var mrtPipe = device.CreateGraphicsPipeline(new(
                new(D3D11SourceCompiler.Compile(PacketQuadVs, "vs_5_0"), [], []),
                new(D3D11SourceCompiler.Compile(MrtThreeTargetPs, "ps_5_0"), [], []),
                new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                [new("POSITION", 0, 0, 2)], 8));
            float[] triVerts = [-1f, -1f, -1f, 3f, 3f, -1f];
            ushort[] triIndices = [0, 1, 2];
            var vb = device.CreateBuffer(MemoryMarshal.AsBytes(triVerts.AsSpan()), PreviewBufferKind.Vertex);
            var ib = device.CreateBuffer(MemoryMarshal.AsBytes(triIndices.AsSpan()), PreviewBufferKind.Index16);
            var cb = device.CreateBuffer(new byte[32], PreviewBufferKind.Constant, mutable: true);
            var target = device.CreateTexture(new(16, 16, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            var rt1 = device.CreateTexture(new(16, 16, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            var rtExtraA = device.CreateTexture(new(16, 16, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
            var rtExtraB = device.CreateTexture(new(16, 16, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));

            NumericsVector4 green = new(0f, 1f, 0.25f, 1f);
            device.UpdateBuffer(cb, MemoryMarshal.CreateReadOnlySpan(ref green, 1));
            device.ClearColor(target, new(0, 0, 0, 1));
            device.SetRenderPass(new(target, default, pipeA, 0, 0, 16, 16));
            device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
            device.DrawIndexed(3);
            long passCallsAfterFirst = device.PassStateCalls;
            for (int i = 0; i < 6; i++)
            {
                device.SetRenderPass(new(target, default, (i & 1) == 0 ? pipeB : pipeA, 0, 0, 16, 16));
                device.DrawIndexed(3);
            }
            Assert.Equal(passCallsAfterFirst, device.PassStateCalls);
            Assert.True(device.PassStateReuses >= 24L);

            byte[] frame0 = device.ReadPixels(target, 16, 16, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(new byte[] { 0, 255, 64, 255 }, frame0[..4]);

            // Frame 1 reads the same CB without re-updating (triggers cross-frame promotion via CpuShadow).
            device.ClearColor(target, new(0, 0, 0, 1));
            device.SetRenderPass(new(target, default, pipeA, 0, 0, 16, 16));
            device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
            device.DrawIndexed(3);
            byte[] frame1 = device.ReadPixels(target, 16, 16, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(new byte[] { 0, 255, 64, 255 }, frame1[..4]);

            // In-place mutated AdditionalColorTargets array must invalidate render pass targets cleanly.
            device.ClearColor(target, new(0, 0, 0, 1));
            device.ClearColor(rt1, new(0, 0, 0, 1));
            device.ClearColor(rtExtraA, new(0, 0, 0, 1));
            device.ClearColor(rtExtraB, new(0, 0, 0, 1));
            GpuTextureHandle[] sharedAdditional = [rtExtraA];
            NumericsVector4 colorA = new(1f, 0.25f, 0.5f, 1f);
            device.UpdateBuffer(cb, MemoryMarshal.CreateReadOnlySpan(ref colorA, 1));
            device.SetRenderPass(new(target, default, mrtPipe, 0, 0, 16, 16, SecondaryColorTarget: rt1, AdditionalColorTargets: sharedAdditional));
            device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
            device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, cb);
            device.DrawIndexed(3);

            // Mutate sharedAdditional[0] in place to rtExtraB with same array reference.
            sharedAdditional[0] = rtExtraB;
            NumericsVector4 colorB = new(0.25f, 0.5f, 1f, 1f);
            device.UpdateBuffer(cb, MemoryMarshal.CreateReadOnlySpan(ref colorB, 1));
            device.SetRenderPass(new(target, default, mrtPipe, 0, 0, 16, 16, SecondaryColorTarget: rt1, AdditionalColorTargets: sharedAdditional));
            device.DrawIndexed(3);

            byte[] extraAPixels = device.ReadPixels(rtExtraA, 16, 16, PreviewTextureFormat.Rgba8Unorm);
            byte[] extraBPixels = device.ReadPixels(rtExtraB, 16, 16, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(new byte[] { 255, 64, 128, 255 }, extraAPixels[..4]);
            Assert.Equal(new byte[] { 64, 128, 255, 255 }, extraBPixels[..4]);

            // Lazy bindless seeding: without Fallback PBR draws, no global bindless view slots are registered.
            Assert.Equal(0, device.BindlessActiveViewSlots);

            device.DestroyTexture(rtExtraB);
            device.DestroyTexture(rtExtraA);
            device.DestroyTexture(rt1);
            device.DestroyTexture(target);
            device.DestroyBuffer(cb);
            device.DestroyBuffer(ib);
            device.DestroyBuffer(vb);
            device.DestroyGraphicsPipeline(mrtPipe);
            device.DestroyGraphicsPipeline(pipeB);
            device.DestroyGraphicsPipeline(pipeA);
            device.ValidateMessages();
        }

        // Persistent static GPU-cull buffers avoid per-frame instance upload on steady GPU-culled frames.
        if (!D3D12ShaderCompiler.IsAvailable)
        {
            Assert.Throws<NotSupportedException>(() =>
                D3D12ShaderCompiler.Compile(
                    "[numthreads(1,1,1)] void main() {}",
                    "main",
                    ShaderPreviewProgramKind.Compute,
                    0x60,
                    CancellationToken.None));
            using var fallbackProbe = new Device(forceSoftware: software);
            Assert.False(fallbackProbe.CanCompileGpuDrivenShaders);
            fallbackProbe.ValidateMessages();
            return;
        }
        using (var cullDevice = new Device(forceSoftware: software))
        using (var sr = new ShaderPreviewRenderer.SceneRenderer(cullDevice))
        {
            Assert.True(cullDevice.Capabilities.SupportsMultiDrawIndirect);
            const int w = 128;
            const int h = 96;
            const int drawCount = 64;
            UploadSimpleFallbackScene(sr, drawCount, out var draws, out var view, out var proj, out var eye);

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

            var refFrame = sr.Render(draws, view, proj, eye, w, h, 0f, CancellationToken.None, unculledOpts, null, 0.2f, 120f);
            byte[] refPixels = refFrame.RgbaPixels.AsSpan().ToArray();

            sr.Render(draws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f);
            sr.Render(draws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f);
            var steadyCulled = sr.Render(draws, view, proj, eye, w, h, 0f, CancellationToken.None, culledOpts, null, 0.2f, 120f);

            Assert.True(sr.LastFramePersistentSceneHit, "Expected steady GPU-culled frame to hit persistent scene buffers.");
            Assert.Equal(0L, sr.LastFramePersistentSceneUploadBytes);

            byte[] culledPixels = steadyCulled.RgbaPixels.AsSpan().ToArray();
            long diffSum = 0;
            for (int i = 0; i < refPixels.Length; i++) diffSum += Math.Abs(refPixels[i] - culledPixels[i]);
            double mae = diffSum / (double)refPixels.Length;
            output.WriteLine($"D3D12 Persistent Static GPU Cull (software={software}): hit={sr.LastFramePersistentSceneHit}, uploadB={sr.LastFramePersistentSceneUploadBytes}, MAE={mae:F4}");
            Assert.True(mae <= 1.0, $"Expected persistent static GPU-cull parity MAE <= 1.0, got {mae:F4}.");

            // Validate before sr.Dispose() disposes cullDevice.
            cullDevice.ValidateMessages();
        }
    }

    private static GpuGraphicsPipelineHandle CreateTexturedStructuredPipeline(Device device) =>
        device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(TexturedQuadVs, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(TexturedStructuredPs, "ps_5_0"), [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
            [new("POSITION", 0, 0, 2), new("TEXCOORD", 0, 8, 2)], 16));

    private static byte[] RenderTexturedQuad(
        Device device,
        int width,
        int height,
        PosUvVertex[] verts,
        ushort[] indices,
        byte[] texData,
        NumericsVector4[] tint)
    {
        var pipeline = CreateTexturedStructuredPipeline(device);
        var sampler = device.CreateSampler(new(0, 1));
        var target = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(verts.AsSpan()), PreviewBufferKind.Vertex, mutable: false);
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16, mutable: false);
        var sb = device.CreateDeviceLocalStructuredBuffer(MemoryMarshal.AsBytes(tint.AsSpan()), 16);
        var tex = device.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource), texData);

        device.ClearColor(target, new(0, 0, 0, 1));
        device.SetRenderPass(new(target, default, pipeline, 0, 0, width, height));
        device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, tex);
        device.SetStructuredBuffer(ShaderPreviewProgramKind.Pixel, 1, sb);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
        device.DrawIndexed(6);
        byte[] pixels = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);

        device.DestroyTexture(tex);
        device.DestroyBuffer(sb);
        device.DestroyBuffer(ib);
        device.DestroyBuffer(vb);
        device.DestroyTexture(target);
        device.DestroySampler(sampler);
        device.DestroyGraphicsPipeline(pipeline);
        return pixels;
    }

    private static byte[] BuildCheckerRgba(int width, int height, int seed)
    {
        byte[] data = new byte[width * height * 4];
        byte r1 = (byte)(60 + (seed * 41) % 180);
        byte g1 = (byte)(60 + (seed * 83) % 180);
        byte b1 = (byte)(60 + (seed * 127) % 180);
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                bool odd = (((x >> 2) + (y >> 2)) & 1) != 0;
                int off = (y * width + x) * 4;
                data[off] = odd ? r1 : (byte)(255 - r1 / 2);
                data[off + 1] = odd ? g1 : (byte)(255 - g1 / 2);
                data[off + 2] = odd ? b1 : (byte)(255 - b1 / 2);
                data[off + 3] = 255;
            }
        }
        return data;
    }

    private static void UploadSimpleFallbackScene(
        ShaderPreviewRenderer.SceneRenderer renderer,
        int drawCount,
        out Scene3DShaderDraw[] draws,
        out NumericsMatrix4x4 view,
        out NumericsMatrix4x4 proj,
        out NumericsVector3 eye)
    {
        var s0 = new List<ShaderPreviewRenderer.PositionUv0Vertex>();
        var s1 = new List<ShaderPreviewRenderer.ShadingVertex>();
        var indices = new List<uint>();

        s0.Add(new(new(-0.5f, -0.5f, 0f), new(0f, 1f)));
        s0.Add(new(new(-0.5f,  0.5f, 0f), new(0f, 0f)));
        s0.Add(new(new( 0.5f,  0.5f, 0f), new(1f, 0f)));
        s0.Add(new(new( 0.5f, -0.5f, 0f), new(1f, 1f)));
        for (int i = 0; i < 4; i++)
            s1.Add(new(new(0f, 0f, 1f), new(1f, 0f, 0f, 1f), 0xFFFFFFFFu, s0[i].Uv0));
        indices.AddRange([0u, 1u, 2u, 0u, 2u, 3u]);

        var slice = new ShaderPreviewRenderer.SceneRenderer.SharedMeshSliceDesc(
            100, 0, 6, new(-0.5f, -0.5f, -0.05f), new(0.5f, 0.5f, 0.05f));
        renderer.AddSharedVertexMeshSlices(s0.ToArray(), s1.ToArray(), null, indices.ToArray(), [slice]);

        const int matCount = 4;
        for (int m = 0; m < matCount; m++)
        {
            byte[] px = BuildCheckerRgba(16, 16, m + 1);
            var tex = new ShaderPreviewTexture(16, 16, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, px, Filter: 2, Wrap: 0, Anisotropy: 1, MipBias: 0f, Srgb: true);
            renderer.UploadFallbackSceneTexture(m, tex, srgb: true);
            renderer.SetFallbackMaterial(m + 1, new FallbackPbrMaterialData(
                BaseColorLinear: new NumericsVector4(0.3f + m * 0.2f, 0.8f - m * 0.15f, 0.4f + (m % 2) * 0.4f, 1f),
                EmissionColorLinear: NumericsVector4.Zero,
                UvScaleOffset: new NumericsVector4(1f, 1f, 0f, 0f),
                Metallic: 0.1f,
                Smoothness: 0.5f,
                BaseMapTextureIndex: m));
        }

        draws = new Scene3DShaderDraw[drawCount];
        for (int i = 0; i < drawCount; i++)
        {
            int gx = i % 8;
            int gy = i / 8;
            float wx = (gx - 3.5f) * 0.9f;
            float wy = (gy - 3.5f) * 0.9f;
            float wz = -2.0f - (i % 3) * 0.8f;
            draws[i] = new Scene3DShaderDraw(
                ItemIndex: i,
                MaterialKey: 1 + (i % matCount),
                MeshKey: 100,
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

    private static void AssertMatrixClose(in NumericsMatrix4x4 expected, in NumericsMatrix4x4 actual, float tol)
    {
        static void CheckElem(float exp, float act, float t) =>
            Assert.InRange(MathF.Abs(exp - act), 0f, MathF.Max(t, MathF.Abs(exp) * t));

        CheckElem(expected.M11, actual.M11, tol);
        CheckElem(expected.M12, actual.M12, tol);
        CheckElem(expected.M13, actual.M13, tol);
        CheckElem(expected.M14, actual.M14, tol);
        CheckElem(expected.M21, actual.M21, tol);
        CheckElem(expected.M22, actual.M22, tol);
        CheckElem(expected.M23, actual.M23, tol);
        CheckElem(expected.M24, actual.M24, tol);
        CheckElem(expected.M31, actual.M31, tol);
        CheckElem(expected.M32, actual.M32, tol);
        CheckElem(expected.M33, actual.M33, tol);
        CheckElem(expected.M34, actual.M34, tol);
        CheckElem(expected.M41, actual.M41, tol);
        CheckElem(expected.M42, actual.M42, tol);
        CheckElem(expected.M43, actual.M43, tol);
        CheckElem(expected.M44, actual.M44, tol);
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void Scene3DOpaquePass_ParallelRecordingMatchesSerialExactlyPreservesSingleSubmitProfilerAndBypassesIneligiblePasses(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            return;
        }

        const int width = 128;
        const int height = 96;
        const int drawCount = 80;
        const int matVariants = 16;

        byte[] serialPixels;
        using (PushEnv(("ASSETSTUDIO_D3D12_PARALLEL_RECORD", "0"), ("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0")))
        using (var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12)))
        using (var serialDevice = new Device(forceSoftware: software, frameCount: 2))
        using (var serialRenderer = new ShaderPreviewRenderer.SceneRenderer(serialDevice))
        {
            SetupHeterogeneousRealOpaqueScene(serialRenderer, drawCount, matVariants, out var draws, out var view, out var proj, out var eye);
            var opts = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false,
                EnableSkybox = false,
                EnableFog = false,
                EnableGpuOcclusionCulling = false,
                RequireCpuReadback = true,
                ReuseReadbackBuffer = true,
                MeasureGpuTime = false
            };
            serialRenderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 120f, drawListRevision: 1);
            serialPixels = serialRenderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, opts, null, 0.2f, 120f, drawListRevision: 1).RgbaPixels.AsSpan().ToArray();
            Assert.Equal(0L, serialDevice.ParallelRecordPasses);
            Assert.Equal(0L, serialDevice.ParallelDrawPacketsRecorded);
            serialDevice.ValidateMessages();
        }

        using (PushEnv(("ASSETSTUDIO_D3D12_PARALLEL_RECORD", "1"), ("ASSETSTUDIO_D3D12_PIPELINE_LIBRARY", "0")))
        using (var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12)))
        using (var parallelDevice = new Device(forceSoftware: software, frameCount: 2))
        using (var parallelRenderer = new ShaderPreviewRenderer.SceneRenderer(parallelDevice))
        {
            parallelRenderer.SetRetainCompletedGpuSamples(true);
            SetupHeterogeneousRealOpaqueScene(parallelRenderer, drawCount, matVariants, out var draws, out var view, out var proj, out var eye);

            var timedOpts = Scene3DShaderRenderOptions.UnifiedDefault with
            {
                EnableShadows = false,
                EnableSkybox = false,
                EnableFog = false,
                EnableGpuOcclusionCulling = false,
                RequireCpuReadback = true,
                ReuseReadbackBuffer = true,
                MeasureGpuTime = true
            };

            // Warmup frame 0 (builds persistent SRV tables & PSOs)
            parallelRenderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, timedOpts, null, 0.2f, 120f, drawListRevision: 1);
            int minParallelWorkers = Environment.ProcessorCount >= 2 ? 2 : 1;
            if (minParallelWorkers >= 2)
            {
                Assert.True(parallelDevice.ParallelRecordPasses >= 1L, "Expected Scene3D heterogeneous opaque pass to activate parallel recording.");
                Assert.True(parallelDevice.ParallelDrawPacketsRecorded >= drawCount);
                Assert.True(parallelDevice.LastParallelActiveWorkers >= 2);
            }
            else
            {
                Assert.Equal(1, parallelDevice.ComputeAdaptiveWorkerCount(drawCount));
            }

            // Steady-state frames 1 & 2: verify SINGLE submit per frame, exact DirectFrameProfiler timestamps, pixel-exact parity, and ~0 steady-state SRV creation.
            ulong submissionBefore = parallelDevice.LastSubmission;
            long createdBeforeSteady = parallelDevice.DescriptorsCreated;
            long passesBeforeSteady = parallelDevice.ParallelRecordPasses;
            long packetsBeforeSteady = parallelDevice.ParallelDrawPacketsRecorded;

            var frame1 = parallelRenderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, timedOpts, null, 0.2f, 120f, drawListRevision: 1);
            ulong submissionAfter1 = parallelDevice.LastSubmission;
            Assert.Equal(submissionBefore + 1UL, submissionAfter1);

            var frame2 = parallelRenderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, timedOpts, null, 0.2f, 120f, drawListRevision: 1);
            ulong submissionAfter2 = parallelDevice.LastSubmission;
            Assert.Equal(submissionAfter1 + 1UL, submissionAfter2);

            if (minParallelWorkers >= 2)
            {
                Assert.Equal(passesBeforeSteady + 2L, parallelDevice.ParallelRecordPasses);
                Assert.Equal(packetsBeforeSteady + drawCount * 2L, parallelDevice.ParallelDrawPacketsRecorded);
            }
            Assert.Equal(0L, parallelDevice.DescriptorsCreated - createdBeforeSteady);

            byte[] parallelPixels = frame2.RgbaPixels.AsSpan().ToArray();
            Assert.Equal(serialPixels, parallelPixels);

            var gpuSamples = new List<GpuFrameMetrics>();
            parallelRenderer.DrainCompletedGpuSamples(gpuSamples, waitPending: true);
            Assert.True(gpuSamples.Count >= 3, $"Expected >= 3 completed GPU timing samples, got {gpuSamples.Count}.");
            for (int i = 0; i < gpuSamples.Count; i++)
            {
                Assert.True(gpuSamples[i].HasFreshTimestamps);
                Assert.True(double.IsFinite(gpuSamples[i].DrawMilliseconds) && gpuSamples[i].DrawMilliseconds >= 0.0);
                if (i > 0)
                    Assert.Equal(gpuSamples[i - 1].SourceSubmission + 1UL, gpuSamples[i].SourceSubmission);
            }

            // Below threshold (< 64 draws): must bypass parallel recording cleanly.
            var smallDraws = draws[..32];
            long passesBeforeSmall = parallelDevice.ParallelRecordPasses;
            parallelRenderer.Render(smallDraws, view, proj, eye, width, height, 0f, CancellationToken.None, timedOpts, null, 0.2f, 120f, drawListRevision: 2);
            Assert.Equal(passesBeforeSmall, parallelDevice.ParallelRecordPasses);

            // Ineligible pass (stencil / depth-equal): must bypass parallel recording cleanly.
            SetupHeterogeneousRealOpaqueScene(parallelRenderer, drawCount, 4, out var depthEqualDraws, out _, out _, out _,
                materialKeyOffset: 500, meshKeyOffset: 500, depthEqual: true);
            long passesBeforeDepthEqual = parallelDevice.ParallelRecordPasses;
            parallelRenderer.Render(depthEqualDraws, view, proj, eye, width, height, 0f, CancellationToken.None, timedOpts, null, 0.2f, 120f, drawListRevision: 3);
            Assert.Equal(passesBeforeDepthEqual, parallelDevice.ParallelRecordPasses);

            // Cancellation safety: pre-cancelled token aborts cleanly and subsequent render matches serial pixels identically.
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            Assert.Throws<OperationCanceledException>(() =>
                parallelRenderer.Render(draws, view, proj, eye, width, height, 0f, cts.Token, timedOpts, null, 0.2f, 120f, drawListRevision: 4));

            var postCancelFrame = parallelRenderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, timedOpts, null, 0.2f, 120f, drawListRevision: 4);
            Assert.Equal(serialPixels, postCancelFrame.RgbaPixels.AsSpan().ToArray());

            // Tight transient view slice budget: splits run into parallel sub-chunk + serial tail with zero dropped draws and pixel-exact parity.
            try
            {
                parallelDevice.TestMaxTransientViewsPerParallelBatchOverride = 260;
                long passesBeforeSplit = parallelDevice.ParallelRecordPasses;
                var splitFrame = parallelRenderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, timedOpts, null, 0.2f, 120f, drawListRevision: 5);
                Assert.Equal(passesBeforeSplit + 1L, parallelDevice.ParallelRecordPasses);
                Assert.Equal(drawCount, parallelRenderer.LastFrameDrawCallCount);
                Assert.Equal(serialPixels, splitFrame.RgbaPixels.AsSpan().ToArray());

                // Ultra-tight budget below a single 64-draw batch: falls back cleanly to serial with zero exceptions and zero dropped draws.
                parallelDevice.TestMaxTransientViewsPerParallelBatchOverride = 20;
                long passesBeforeTightFallback = parallelDevice.ParallelRecordPasses;
                var tightFrame = parallelRenderer.Render(draws, view, proj, eye, width, height, 0f, CancellationToken.None, timedOpts, null, 0.2f, 120f, drawListRevision: 6);
                Assert.Equal(passesBeforeTightFallback, parallelDevice.ParallelRecordPasses);
                Assert.Equal(drawCount, parallelRenderer.LastFrameDrawCallCount);
                Assert.Equal(serialPixels, tightFrame.RgbaPixels.AsSpan().ToArray());
            }
            finally
            {
                parallelDevice.TestMaxTransientViewsPerParallelBatchOverride = null;
            }

            output.WriteLine($"D3D12 Scene3D Parallel Opaque (software={software}): passes={parallelDevice.ParallelRecordPasses}, packets={parallelDevice.ParallelDrawPacketsRecorded}, lists={parallelDevice.ParallelCommandListsSubmitted}, workers={parallelDevice.LastParallelActiveWorkers}, capMs={parallelDevice.ParallelCaptureMilliseconds:F3}, recMs={parallelDevice.ParallelRecordMilliseconds:F3}, joinMs={parallelDevice.ParallelJoinMilliseconds:F3}");
            parallelDevice.ValidateMessages();
        }
    }

    private static void SetupHeterogeneousRealOpaqueScene(
        ShaderPreviewRenderer.SceneRenderer renderer,
        int drawCount,
        int matVariants,
        out Scene3DShaderDraw[] draws,
        out NumericsMatrix4x4 view,
        out NumericsMatrix4x4 proj,
        out NumericsVector3 eye,
        int materialKeyOffset = 1,
        int meshKeyOffset = 1,
        bool depthEqual = false)
    {
        const string vsHlsl = """
            cbuffer UnityPerDraw : register(b0) {
                row_major float4x4 unity_ObjectToWorld;
                row_major float4x4 unity_WorldToObject;
            };
            cbuffer UnityPerFrame : register(b1) {
                row_major float4x4 unity_MatrixVP;
            };
            struct VsIn { float3 pos : POSITION; float2 uv : TEXCOORD0; };
            struct VsOut { float4 pos : SV_Position; float2 uv : TEXCOORD0; };
            VsOut main(VsIn input) {
                VsOut o;
                float4 worldPos = mul(float4(input.pos, 1.0), unity_ObjectToWorld);
                o.pos = mul(worldPos, unity_MatrixVP);
                o.uv = input.uv;
                return o;
            }
            """;

        const string psHlsl = """
            Texture2D<float4> _MainTex : register(t0);
            SamplerState sampler_MainTex : register(s0);
            cbuffer MaterialTint : register(b0) { float4 _Color; };
            float4 main(float4 pos : SV_Position, float2 uv : TEXCOORD0) : SV_Target {
                return _MainTex.Sample(sampler_MainTex, uv) * _Color;
            }
            """;

        byte[] vsBytes = D3D11SourceCompiler.Compile(vsHlsl, "vs_5_0");
        byte[] psBytes = D3D11SourceCompiler.Compile(psHlsl, "ps_5_0");
        var state = new ShaderPreviewState
        {
            Cull = ShaderPreviewCull.Off,
            ZTest = depthEqual ? ShaderPreviewDepth.Equal : ShaderPreviewDepth.LEqual,
            ZWrite = !depthEqual,
            Blend = false
        };

        var vsBuffers = new[]
        {
            new ShaderPreviewBuffer("UnityPerDraw", 0, 128,
                [
                    new ShaderPreviewParameter("unity_ObjectToWorld", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0),
                    new ShaderPreviewParameter("unity_WorldToObject", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 64)
                ]),
            new ShaderPreviewBuffer("UnityPerFrame", 1, 64,
                [new ShaderPreviewParameter("unity_MatrixVP", Type: 0, Rows: 4, Columns: 4, IsMatrix: true, ArraySize: 1, Offset: 0)])
        };
        var psBuffers = new[]
        {
            new ShaderPreviewBuffer("MaterialTint", 0, 16,
                [new ShaderPreviewParameter("_Color", Type: 0, Rows: 1, Columns: 4, IsMatrix: false, ArraySize: 1, Offset: 0)])
        };
        var psTextures = new[] { new ShaderPreviewTextureBinding("_MainTex", 0, 0, ShaderPreviewTextureDimension.Texture2D) };

        for (int m = 0; m < matVariants; m++)
        {
            byte[] texPx = BuildCheckerRgba(8, 8, seed: m + 5 + materialKeyOffset);
            var tex = new ShaderPreviewTexture(8, 8, 1, PreviewTextureFormat.Rgba8Unorm, 4, false, texPx, Filter: 1, Wrap: 0, Anisotropy: 1, MipBias: 0f, Srgb: false);
            var pass = new LegacyShaderPreviewPass(
                $"HeteroOpaque_{materialKeyOffset + m}", "Main", "Always", [], state,
                new ShaderPreviewStage(vsBytes, vsBuffers, []),
                new ShaderPreviewStage(psBytes, psBuffers, psTextures));
            var drawOp = new ShaderPreviewDraw(pass, new ShaderPreviewLight(NumericsVector3.UnitY, NumericsVector3.One));
            var values = new Dictionary<string, NumericsVector4>(StringComparer.Ordinal)
            {
                ["_Color"] = new NumericsVector4(0.35f + (m % 4) * 0.2f, 0.9f - (m % 5) * 0.14f, 0.3f + ((m * 3) % 7) * 0.1f, 1f)
            };
            var textures = new Dictionary<string, ShaderPreviewTexture>(StringComparer.Ordinal)
            {
                ["_MainTex"] = tex
            };
            var scene = new ShaderPreviewScene(
                ShaderName: $"HeteroOpaque_{materialKeyOffset + m}",
                Geometry: ShaderPreviewGeometry.Plane,
                IsAnimated: false,
                Operations: [drawOp],
                AmbientLinear: NumericsVector3.Zero,
                Lights: [drawOp.Light],
                Values: values,
                Textures: textures,
                UnusedMaterialKeywords: [],
                LightingPass: BuiltInLightingPass.None,
                ImageEffect: null,
                CameraTextures: new HashSet<string>(StringComparer.Ordinal))
            {
                PipelineKind = RenderPipelineKind.BuiltIn,
                PipelineProvider = BuiltInRenderPipelineProvider.Instance,
                LinearColorSpace = true
            };
            renderer.AddMaterial(materialKeyOffset + m, scene);
        }

        // Distinct individual non-shared meshes so heterogeneous draws cannot collapse into instanced/MDI runs.
        for (int i = 0; i < drawCount; i++)
        {
            float half = 0.35f + (i % 4) * 0.04f;
            var verts = new ShaderPreviewRenderer.Vertex[]
            {
                new(new(-half, -half, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 1f, 0f, 0f)),
                new(new(-half,  half, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(0f, 0f, 0f, 0f)),
                new(new( half,  half, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 0f, 0f, 0f)),
                new(new( half, -half, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), NumericsVector4.One, new(1f, 1f, 0f, 0f))
            };
            renderer.AddMesh(meshKeyOffset + i, verts, [0u, 1u, 2u, 0u, 2u, 3u]);
        }

        draws = new Scene3DShaderDraw[drawCount];
        for (int i = 0; i < drawCount; i++)
        {
            int gx = i % 10;
            int gy = i / 10;
            float wx = (gx - 4.5f) * 0.85f;
            float wy = (gy - 3.5f) * 0.85f;
            float wz = -2.0f - (i % 5) * 0.6f;
            draws[i] = new Scene3DShaderDraw(
                ItemIndex: i,
                MaterialKey: materialKeyOffset + (i % matVariants),
                MeshKey: meshKeyOffset + i,
                WorldUnity: NumericsMatrix4x4.CreateTranslation(wx, wy, wz),
                ViewDepth: 12f - wz,
                IsFallbackPbr: false,
                CastShadows: 0,
                ReceiveShadows: 0,
                WorldCenterUnity: new NumericsVector3(wx, wy, wz),
                WorldBoundsExtentUnity: new NumericsVector3(0.5f, 0.5f, 0.1f));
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

    private static void AssertVector3Close(in NumericsVector3 expected, in NumericsVector3 actual, float tol)
    {
        Assert.InRange(MathF.Abs(expected.X - actual.X), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Y - actual.Y), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Z - actual.Z), 0f, tol);
    }

    private static void AssertVector4Close(in NumericsVector4 expected, in NumericsVector4 actual, float tol)
    {
        Assert.InRange(MathF.Abs(expected.X - actual.X), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Y - actual.Y), 0f, tol);
        Assert.InRange(MathF.Abs(expected.Z - actual.Z), 0f, tol);
        Assert.InRange(MathF.Abs(expected.W - actual.W), 0f, tol);
    }
}
