using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12IndirectTests(ITestOutputHelper output)
{
    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void UavClearsDoNotUploadASecondBufferOrOverwriteAdjacentViews(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Verified D3D12 platform rejection. No GPU clears were recorded.");
        }
        else
        {
            using var device = new Device(forceSoftware: software) { UseGpuBufferClear = true };
            Assert.Equal(software, device.IsSoftware);
            using var scope = device.EnterContextScope();
            const int count = 4097, stride = 12;
            byte[] data = new byte[count * stride];
            Array.Fill(data, (byte)0x59);
            var one = device.CreateComputeBuffer(count, stride);
            var two = device.CreateComputeBuffer(count, stride);
            var marker = device.CreateComputeBuffer(count, stride);
            device.WriteComputeBuffer(one, data);
            device.WriteComputeBuffer(two, data);
            device.WriteComputeBuffer(marker, data);
            var before = device.CaptureDetailedMemoryMetrics().StagingBuffersBytes;
            device.ClearComputeOutput(one);
            device.ClearComputeOutput(two);
            device.ClearComputeOutput(one);
            Assert.Equal(3L * data.Length, device.GpuClearBytes);
            Assert.Equal(before, device.CaptureDetailedMemoryMetrics().StagingBuffersBytes);
            Assert.Equal(data, device.ReadComputeBuffer(marker));
            Array.Clear(data);
            Assert.Equal(data, device.ReadComputeBuffer(one));
            Assert.Equal(data, device.ReadComputeBuffer(two));
            device.DestroyComputeBuffer(marker);
            device.DestroyComputeBuffer(two);
            device.DestroyComputeBuffer(one);
            device.ValidateMessages();
        }
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void CompactedDrawsAndDirectInstancesPreserveTheSamePixelIds(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("Verified D3D12 platform rejection. No native ExecuteIndirect runs.");
        }
        else
        {
            using var route = GraphicsRouting.Push(new(ShaderPreviewBackendKind.Direct3D12, ShaderTranslationPolicy.Compatibility));
            using var device = new Device(forceSoftware: software);
            Assert.Equal(software, device.IsSoftware);
            Assert.Equal(ShaderPreviewBackendKind.Direct3D12, device.BackendKind);
            Assert.NotEqual(0L, device.AdapterLuid);
            using var scope = device.EnterContextScope();
            RenderAndCheck(device);
            device.ValidateMessages();
        }
    }

    private void RenderAndCheck(Device device)
    {
        const int width = 4096, capacity = width / 2;
        const string varying = """
            struct Varying { float4 position : SV_Position; nointerpolation uint objectId : TEXCOORD0; };
            """;
        const string vertex = varying + """
            Varying main(uint vertex : SV_VertexID, uint instance : SV_InstanceID) {
                Varying output;
                output.objectId = (vertex >> 2) + instance;
                float x = float(2 * output.objectId + (vertex & 1)) / 2048.0 - 1.0;
                output.position = float4(x, (vertex & 2) ? -1.0 : 1.0, 0.0, 1.0);
                return output;
            }
            """;
        const string pixel = varying + """
            float4 main(Varying input) : SV_Target {
                return float4(float(input.objectId & 255) / 255.0, float(input.objectId >> 8) / 255.0,
                              1, saturate(input.position.y * 2));
            }
            """;
        const string compute = """
            RWStructuredBuffer<uint> commands : register(u1);
            RWStructuredBuffer<uint> counts : register(u2);
            [numthreads(64,1,1)]
            void main(uint3 id : SV_DispatchThreadID) {
                if (id.x >= 4096 || (id.x & 1) != 0) return;
                uint record;
                InterlockedAdd(counts[1], 1, record);
                if (record >= 2048) return;
                uint base = (record + 1) * 5;
                commands[base] = 6;
                commands[base+1] = 1;
                commands[base+2] = 1 + (id.x >> 1) * 6;
                commands[base+3] = 0;
                commands[base+4] = 0;
            }
            """;
        var pipeline = device.CreateGraphicsPipeline(new(
            new(D3D11SourceCompiler.Compile(vertex, "vs_5_0"), [], []),
            new(D3D11SourceCompiler.Compile(pixel, "ps_5_0"), [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off }, [], 0));
        var kernel = SceneRendererBuiltinShaders.CreateComputeKernel("Compact",
            D3D11SourceCompiler.Compile(compute, "cs_5_0"), 64);
        var compact = device.CreateComputePipeline(new(kernel));
        var target = device.CreateTexture(new(width, 1, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var args = device.CreateIndirectArgumentsBuffer(capacity + 1);
        var counter = device.CreateComputeBuffer(3, 4);
        var indices = new ushort[1 + capacity * 6];
        var commands = new uint[capacity * 5];
        var expected = new byte[width * 4];
        for (int item = 0; item < capacity; ++item)
        {
            ReadOnlySpan<int> corners = [0, 1, 2, 2, 1, 3];
            for (int p = 0; p < 6; ++p) indices[1 + 6 * item + p] = (ushort)(4 * item + corners[p]);
            commands[item * 5] = 6;
            commands[item * 5 + 1] = 1;
            commands[item * 5 + 2] = (uint)(item * 6 + 1);
            expected[item * 8] = (byte)(item & 255);
            expected[item * 8 + 1] = (byte)(item >> 8);
            expected[item * 8 + 2] = expected[item * 8 + 3] = 255;
        }
        var ib = device.CreateBuffer(MemoryMarshal.AsBytes(indices.AsSpan()), PreviewBufferKind.Index16);
        device.SetVertexStreams([], ib);
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.SetRenderPass(new(target, default, pipeline, 0, 0, width, 1));
        Run("direct", () =>
        {
            for (int i = 0; i < capacity; ++i) device.DrawIndexed(6, 1 + i * 6);
        });
        Run("instanced", () => device.DrawIndexedInstanced(6, capacity, 1));
        Run("CPU commands", () =>
        {
            device.UpdateIndirectArgumentsBufferRange(args, 1, commands, false);
            device.MultiDrawIndexedIndirect(args, 20, capacity);
        });
        Array.Clear(commands);
        device.UpdateIndirectArgumentsBufferRange(args, 1, commands, false);
        WriteCount(0);
        Run("GPU commands", () =>
        {
            device.BindComputePipeline(compact);
            device.SetComputeOutputIndirect(1, args);
            device.SetComputeOutput(2, counter);
            device.Dispatch(width / 64, 1, 1);
            device.ClearBindings();
            device.MultiDrawIndexedIndirectCount(args, 20, counter, 4, capacity);
        });
        Assert.Equal(new uint[] { 0xface, capacity, 0xbeef }, MemoryMarshal.Cast<byte, uint>(device.ReadComputeBuffer(counter).AsSpan()).ToArray());
        WriteCount(uint.MaxValue);
        Run("clipped count", () => device.MultiDrawIndexedIndirectCount(args, 20, counter, 4, capacity));
        WriteCount(0);
        Run("zero count", () => device.MultiDrawIndexedIndirectCount(args, 20, counter, 4, capacity), empty: true);
        Assert.Throws<ArgumentOutOfRangeException>(() => device.MultiDrawIndexedIndirect(args, 20, capacity + 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.MultiDrawIndexedIndirectCount(args, 20, counter, 12, capacity));
        device.DestroyTexture(target);
        device.DestroyComputePipeline(compact);
        device.DestroyGraphicsPipeline(pipeline);
        device.DestroyBuffer(ib);
        device.DestroyIndirectArgumentsBuffer(args);
        device.DestroyComputeBuffer(counter);

        void WriteCount(uint value)
        {
            ReadOnlySpan<uint> words = [0xface, value, 0xbeef];
            device.WriteComputeBuffer(counter, MemoryMarshal.AsBytes(words));
        }

        void Run(string mode, Action draw, bool empty = false)
        {
            device.ClearColor(target, default);
            long start = Stopwatch.GetTimestamp();
            draw();
            long ready = Stopwatch.GetTimestamp();
            device.SubmitOffscreenFrame();
            long submitted = Stopwatch.GetTimestamp();
            var pixels = device.ReadPixels(target, width, 1, PreviewTextureFormat.Rgba8Unorm);
            output.WriteLine($"{device.Diagnostics} {mode}, commands={capacity}, record={Stopwatch.GetElapsedTime(start, ready).TotalMilliseconds}, " +
                $"submit={Stopwatch.GetElapsedTime(ready, submitted).TotalMilliseconds}, read={Stopwatch.GetElapsedTime(submitted).TotalMilliseconds} ms");
            Assert.Equal(empty ? new byte[expected.Length] : expected, pixels);
        }
    }
}
