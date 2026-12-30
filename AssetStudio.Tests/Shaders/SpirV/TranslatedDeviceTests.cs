using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Diagnostics;
using NumericsVector4 = System.Numerics.Vector4;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class TranslatedDeviceTests(ITestOutputHelper output)
{
    public static IEnumerable<object[]> Devices()
    {
        yield return [ShaderPreviewBackendKind.OpenGL];
        if (OperatingSystem.IsWindows()) yield return [ShaderPreviewBackendKind.Direct3D11];
    }

    private static IShaderPreviewDevice Create(ShaderPreviewBackendKind backend) => backend switch
    {
        ShaderPreviewBackendKind.OpenGL => new OpenGlPreviewDevice(null, false, null, enableProgramBinaryDiskCache: false),
        ShaderPreviewBackendKind.Direct3D11 => new D3D11PreviewDevice(),
        _ => throw new ArgumentOutOfRangeException(nameof(backend))
    };

    [Fact]
    public void GenerationSharesInspectionAndIsolatesSpecializationsAndEntries()
    {
        var stage = new ShaderPreviewStage(ShaderSamples.Specialized(), [], []) { EntryPoint = "first" };
        var inspector = new ShaderInspectionService(ShaderArtifactShareHub.Default);
        DeviceShaderSource Prepare(uint n) => inspector.PrepareDeviceShader(stage, ShaderPreviewProgramKind.Compute,
            ShaderTarget.Glsl, [PreviewSpecializationConstantOverride.FromUInt32(0, n)]);
        var small = Prepare(2);
        var large = Prepare(8);
        Assert.ThrowsAny<Exception>(() => Prepare(0));
        Assert.Same(small.Generated, Prepare(2).Generated);
        Assert.NotEqual(small.Key.Values, large.Key.Values);
        Assert.Equal(2u, small.Query.Interface.WorkgroupSize[0]);
        Assert.Equal(8u, large.Query.Interface.WorkgroupSize[0]);
        var second = inspector.PrepareDeviceShader(stage with { EntryPoint = "second" },
            ShaderPreviewProgramKind.Compute, ShaderTarget.Glsl);
        Assert.Equal(0, small.InputSlot(small.Resource(10)));
        Assert.Equal(1 << 16, second.InputSlot(second.Resource(17)));
        Assert.NotEqual(new OpenGlSourceBindings([small]).Digest, new OpenGlSourceBindings([second]).Digest);
        var study = inspector.Inspect(new InspectionInput("Kernel", "main", ShaderStageKind.Compute,
            ShaderIrFormat.SpirV, stage.Bytecode, "first"), InspectionOutput.Glsl, "first", default,
            new Dictionary<uint, ulong> { [0] = 2 });
        Assert.Equal(small.Generated.Text, study.Document!.Text);
    }

    [Theory]
    [MemberData(nameof(Devices))]
    [Trait("Category", "Graphics")]
    public void ComputeUsesActualPipelineAndPreservesEverySentinelByte(ShaderPreviewBackendKind backend)
    {
        var route = new GraphicsRoute(backend, ShaderTranslationPolicy.Require);
        using var selection = GraphicsRouting.Push(route);
        using var device = Create(backend);
        using var scope = device.EnterContextScope();
        var io = Assert.IsAssignableFrom<IPreviewComputeReadback>(device);
        var stage = new ShaderPreviewStage(ShaderSamples.Kernel(), [], []);
        var kernel = new ShaderPreviewComputeKernel("Arithmetic", "main", stage, 1, 1, 1, [])
            { IrFormat = ShaderIrFormat.SpirV };
        var desc = new PreviewComputePipelineDesc(kernel);
        if (OperatingSystem.IsMacOS() && backend == ShaderPreviewBackendKind.OpenGL)
        {
            Assert.False(device.TranslatesSpirvCompute);
            Assert.Throws<NotSupportedException>(() => device.CreateComputePipeline(desc));
            output.WriteLine("OpenGL 4.1 on macOS does not offer compute.");
            return;
        }
        Assert.True(device.TranslatesSpirvCompute);
        var pipeline = device.CreateComputePipeline(desc);
        uint[] input = [0, 1, 7, 15, 0x12345678, 0xAABBCCDD];
        uint[] expected = [1, 4, 22, 46, 0x12345678, 0xAABBCCDD];
        var shaderOutput = device.CreateComputeBuffer(input.Length, sizeof(uint));
        try
        {
            io.WriteComputeBuffer(shaderOutput, MemoryMarshal.AsBytes(input.AsSpan()));
            device.BindComputePipeline(pipeline);
            device.SetComputeOutput(0, shaderOutput);
            device.Dispatch(4, 1, 1);
            device.SetComputeOutput(0, default(GpuComputeBufferHandle));
            var actual = io.ReadComputeBuffer(shaderOutput);
            Assert.Equal(MemoryMarshal.AsBytes(expected.AsSpan()).ToArray(), actual);
            Assert.True(route.LastExecution!.Translated);
            Assert.Equal(backend, route.LastExecution.Backend);
            var profile = backend == ShaderPreviewBackendKind.OpenGL ? ShaderTarget.Glsl : ShaderTarget.Hlsl;
            string text = PreviewSpirv.Resolve(stage, ShaderPreviewProgramKind.Compute).Emit(profile).Value.Text;
            Assert.Equal(ShaderContentDigest.ComputeUtf8(text).ToString(), route.LastExecution.CompiledSourceDigest);
            output.WriteLine($"{device.BackendName} {route.LastExecution.Profile}: {Convert.ToHexString(actual)}");
        }
        finally
        {
            device.DestroyComputeBuffer(shaderOutput);
            device.DestroyComputePipeline(pipeline);
        }
    }

    [Theory]
    [MemberData(nameof(Devices))]
    [Trait("Category", "Graphics")]
    public void TwoSamplerSlotsReachTheSameTextureThroughBothCallPaths(ShaderPreviewBackendKind backend)
    {
        var route = new GraphicsRoute(backend, ShaderTranslationPolicy.Require);
        using var selection = GraphicsRouting.Push(route);
        using var device = Create(backend);
        using var scope = device.EnterContextScope();
        var vertex = new ShaderPreviewStage(ShaderSamples.Position(), [], []);
        var state = new ShaderPreviewState { ZWrite = false, ZTest = ShaderPreviewDepth.Off, Cull = ShaderPreviewCull.Off };
        PreviewGraphicsPipelineDesc Pair(ShaderPreviewStage pixel) => new(vertex, pixel, state,
            [new PreviewVertexAttribute("POSITION", 0, 0, 4) { Location = 0 }], 16,
            ColorTargetFormats: [PreviewTextureFormat.Rgba8Unorm]);
        var fragment = new ShaderPreviewStage(FlowAndTextureTests.TwoFilters(), [],
            [new ShaderPreviewTextureBinding("map", 0, 1, ShaderPreviewTextureDimension.Texture2D)])
            { EntryPoint = "filters" };
        Assert.Throws<NotSupportedException>(() => device.CreateGraphicsPipeline(Pair(fragment)));
        Assert.True(route.LastExecution!.Rejected);
        if (OperatingSystem.IsMacOS() && backend == ShaderPreviewBackendKind.OpenGL)
        {
            Assert.False(device.TranslatesSpirvGraphics);
            output.WriteLine("OpenGL 4.1 on macOS does not support the generated GLSL 450 profile.");
            return;
        }
        var positions = device.CreateBuffer<NumericsVector4>([new(-1, -1, 0.5f, 1), new(3, -1, 0.5f, 1), new(-1, 3, 0.5f, 1)],
            PreviewBufferKind.Vertex);
        byte[] colors = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255];
        var texture = device.CreateTexture(new(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            colors, [new PreviewTextureSubresource(0, 16, 8, 16)]);
        var nearest = device.CreateSampler(new(0, 1));
        var linear = device.CreateSampler(new(1, 1));
        var target = device.CreateTexture(new(8, 8, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        foreach (bool indirect in new[] { false, true })
        {
            var pixel = fragment with { Bytecode = FlowAndTextureTests.TwoFilters(indirect), InlineSamplers = [new(2, 1, 1)] };
            var pipeline = device.CreateGraphicsPipeline(Pair(pixel));
            try
            {
                device.ClearColor(target, NumericsVector4.Zero);
                device.SetRenderPass(new(target, default, pipeline, 0, 0, 8, 8));
                device.SetVertexStreams([new(positions, 16)], default);
                device.SetTopology(PreviewPrimitiveTopology.TriangleList);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, texture);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, nearest);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, linear);
                device.DrawVertices(3);
                var pixels = device.ReadPixels(target, 8, 8, PreviewTextureFormat.Rgba8Unorm);
                Assert.Equal(256, pixels.Length);
                byte[] expected = [207, 32, 32, 255];
                for (int i = 0; i < pixels.Length; i++)
                    Assert.InRange(Math.Abs(pixels[i] - expected[i % 4]), 0, 1);
                Assert.True(route.LastExecution!.Translated);
                Assert.False(route.LastExecution.Rejected);
                output.WriteLine($"{device.BackendName} {route.LastExecution.Profile}, indirect={indirect}, RGBA {Convert.ToHexString(pixels.AsSpan(0, 4))}");
            }
            finally
            {
                device.ClearBindings();
                device.DestroyGraphicsPipeline(pipeline);
            }
        }
        // The second image uses the same numeric binding as the first, in a different set.
        var shared = FlowAndTextureTests.FilteredImage(1, false, sharedSampler: true);
        for (int cursor = 20; cursor < shared.Length;)
        {
            uint header = BinaryPrimitives.ReadUInt32LittleEndian(shared.AsSpan(cursor));
            if ((header & 0xffff) == 71 && BinaryPrimitives.ReadUInt32LittleEndian(shared.AsSpan(cursor + 4)) == 15)
            {
                uint decoration = BinaryPrimitives.ReadUInt32LittleEndian(shared.AsSpan(cursor + 8));
                if (decoration is 33 or 34)
                    BinaryPrimitives.WriteUInt32LittleEndian(shared.AsSpan(cursor + 12), decoration == 34 ? 1u : 0u);
            }
            cursor += checked((int)(header >> 16) * 4);
        }
        const int otherSlot = 1 << 16;
        var other = device.CreateTexture(new(1, 1, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            [0, 0, 255, 255], [new PreviewTextureSubresource(0, 4, 4, 4)]);
        var twoSets = fragment with
        {
            Bytecode = shared,
            Textures = [fragment.Textures[0], new ShaderPreviewTextureBinding("second", otherSlot, 1,
                ShaderPreviewTextureDimension.Texture2D) { DescriptorSet = 1 }]
        };
        var sharedPipeline = device.CreateGraphicsPipeline(Pair(twoSets));
        device.SetRenderPass(new(target, default, sharedPipeline, 0, 0, 8, 8));
        device.SetVertexStreams([new(positions, 16)], default);
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, texture);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, otherSlot, other);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, nearest);
        device.DrawVertices(3);
        var purple = device.ReadPixels(target, 8, 8, PreviewTextureFormat.Rgba8Unorm);
        Assert.Equal(256, purple.Length);
        for (int i = 0; i < purple.Length; i += 4)
        {
            Assert.InRange(purple[i], (byte)127, (byte)128);
            Assert.Equal(0, purple[i + 1]);
            Assert.InRange(purple[i + 2], (byte)127, (byte)128);
            Assert.Equal(255, purple[i + 3]);
        }
        output.WriteLine($"{device.BackendName} shared sampler, set 0/1: {Convert.ToHexString(purple.AsSpan(0, 4))}");
        device.ClearBindings();
        device.DestroyGraphicsPipeline(sharedPipeline);
        device.DestroyTexture(other);
        device.DestroyTexture(target);
        device.DestroyTexture(texture);
        device.DestroySampler(nearest);
        device.DestroySampler(linear);
        device.DestroyBuffer(positions);
    }

    [Fact]
    [Trait("Category", "Direct3D11")]
    public void RecompiledAndDirectDxbcKeepTheirResidentProgramsAcrossRepeatedDraws()
    {
        if (OperatingSystem.IsWindows())
        {
            const string vs = "float4 main(float4 p : POSITION) : SV_Position { return p; }";
            const string ps = "float4 main() : SV_Target0 { return float4(1,0,0,1); }";
            var vertex = new ShaderPreviewStage(D3D11SourceCompiler.Compile(vs, "vs_5_0"), [], []);
            var fragment = new ShaderPreviewStage(D3D11SourceCompiler.Compile(ps, "ps_5_0"), [], []);
            var state = new ShaderPreviewState { ZTest = ShaderPreviewDepth.Off, ZWrite = false, Cull = ShaderPreviewCull.Off };
            var pair = new PreviewGraphicsPipelineDesc(vertex, fragment, state,
                [new PreviewVertexAttribute("POSITION", 0, 0, 4)], 16);
            Measure(pair, ShaderTranslationPolicy.Compatibility);
            Measure(pair, ShaderTranslationPolicy.Require);
            VerifyUnusedRasterPosition(pair);
            byte[] original = AsymmetricTriangle(pair, ShaderTranslationPolicy.Compatibility);
            byte[] translated = AsymmetricTriangle(pair, ShaderTranslationPolicy.Require);
            Assert.Equal(original, translated);
            Assert.NotEqual(original[0], original[^32]);
        }
        else
        {
            Assert.Throws<PlatformNotSupportedException>(() => D3D11SourceCompiler.Compile("", "ps_5_0"));
            output.WriteLine("D3D11 execution unavailable outside Windows.");
        }
    }

    private static void VerifyUnusedRasterPosition(PreviewGraphicsPipelineDesc pair)
    {
        const string vertex = """
            struct Out { float4 position : SV_Position; float4 uv : TEXCOORD0; };
            Out main(float4 p : POSITION) {
                Out result; result.position = p; result.uv = p * 0.5 + 0.5; return result;
            }
            """;
        const string pixel = """
            float4 main(float4 pos : SV_Position, float4 uv : TEXCOORD0) : SV_Target {
                return float4(uv.xy, 0, 1);
            }
            """;
        var vs = D3D11SourceCompiler.Compile(vertex, "vs_5_0");
        var ps = D3D11SourceCompiler.Compile(pixel, "ps_5_0");
        var compact = D3D11SourceCompiler.Compile(pixel.Replace("float4 pos : SV_Position, ", ""), "ps_5_0");
        Assert.Throws<NotSupportedException>(() => D3D11PreviewDevice.ValidateLinkage(vs, compact));
        D3D11PreviewDevice.ValidateLinkage(vs, ps);
        var linked = pair with { Vertex = pair.Vertex with { Bytecode = vs }, Fragment = pair.Fragment! with { Bytecode = ps } };
        var expected = AsymmetricTriangle(linked, ShaderTranslationPolicy.Compatibility, ShaderPreviewBackendKind.Direct3D11);
        var actual = AsymmetricTriangle(linked, ShaderTranslationPolicy.Require, ShaderPreviewBackendKind.Direct3D11);
        Assert.Equal(expected, actual);
        Assert.Equal(16, actual[7 * 32]);
        Assert.Equal(16, actual[7 * 32 + 1]);
        Assert.Equal(207, actual[7 * 32 + 6 * 4]);
        var twoComponents = D3D11SourceCompiler.Compile(vertex.Replace("float4 p : POSITION", "float2 xy : POSITION")
            .Replace("Out result;", "float4 p = float4(xy, 0.25, 1); Out result;"), "vs_5_0");
        var narrow = linked with
        {
            Vertex = linked.Vertex with { Bytecode = twoComponents },
            VertexAttributes = [new PreviewVertexAttribute("POSITION", 0, 0, 2)]
        };
        Assert.Equal(expected, AsymmetricTriangle(narrow, ShaderTranslationPolicy.Require, ShaderPreviewBackendKind.Direct3D11));
        var truncated = narrow with { VertexAttributes = [new PreviewVertexAttribute("POSITION", 0, 0, 1)] };
        Assert.Throws<System.IO.InvalidDataException>(() =>
            AsymmetricTriangle(truncated, ShaderTranslationPolicy.Require, ShaderPreviewBackendKind.Direct3D11));
    }

    private static byte[] AsymmetricTriangle(PreviewGraphicsPipelineDesc pair, ShaderTranslationPolicy policy,
        ShaderPreviewBackendKind backend = ShaderPreviewBackendKind.OpenGL)
    {
        var route = new GraphicsRoute(backend, policy);
        using var selection = GraphicsRouting.Push(route);
        using var device = Create(backend);
        using var scope = device.EnterContextScope();
        var pipeline = device.CreateGraphicsPipeline(pair);
        Assert.Equal(policy == ShaderTranslationPolicy.Require, route.LastExecution!.Translated);
        var vertices = device.CreateBuffer<NumericsVector4>(
            [new(-1, -1, 0.25f, 1), new(1, -1, 0.25f, 1), new(-1, 0.25f, 0.25f, 1)], PreviewBufferKind.Vertex);
        var target = device.CreateTexture(new(8, 8, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        device.ClearColor(target, NumericsVector4.Zero);
        device.SetRenderPass(new(target, default, pipeline, 0, 0, 8, 8));
        device.SetVertexStreams([new(vertices, 16)], default);
        device.SetTopology(PreviewPrimitiveTopology.TriangleList);
        device.DrawVertices(3);
        return device.ReadPixels(target, 8, 8, PreviewTextureFormat.Rgba8Unorm);
    }

    private void Measure(PreviewGraphicsPipelineDesc pair, ShaderTranslationPolicy policy)
    {
        var route = new GraphicsRoute(ShaderPreviewBackendKind.Direct3D11, policy);
        using var selection = GraphicsRouting.Push(route);
        using var device = new D3D11PreviewDevice();
        using var scope = device.EnterContextScope();
        using var profiler = device.CreateFrameProfiler();
        long start = Stopwatch.GetTimestamp();
        var pipeline = device.CreateGraphicsPipeline(pair);
        double create = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var vertices = device.CreateBuffer<NumericsVector4>(
            [new(-1, -1, 0.5f, 1), new(3, -1, 0.5f, 1), new(-1, 3, 0.5f, 1)], PreviewBufferKind.Vertex);
        var target = device.CreateTexture(new(8, 8, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var pass = new PreviewRenderPassDesc(target, default, pipeline, 0, 0, 8, 8);
        var pixels = new byte[8 * 8 * 4];
        double Frame()
        {
            profiler.Begin().BeginDraw();
            device.ClearColor(target, NumericsVector4.Zero);
            device.SetRenderPass(pass);
            device.SetVertexStreams([new(vertices, 16)], default);
            device.SetTopology(PreviewPrimitiveTopology.TriangleList);
            device.DrawVertices(3);
            profiler.BeginPostProcessing();
            profiler.BeginOutput();
            device.ReadPixelsInto(target, 8, 8, PreviewTextureFormat.Rgba8Unorm, pixels);
            var metrics = profiler.Complete();
            GraphicsConfigurationProbe.Verify(pixels);
            return metrics.DrawMilliseconds;
        }

        Frame();
        double first = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        Assert.Equal(policy == ShaderTranslationPolicy.Require, route.LastExecution!.Translated);
        long created = device.ShadersCreated;
        start = Stopwatch.GetTimestamp();
        for (int i = 0; i < 24; i++) Frame();
        double warm = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        var samples = new double[1000];
        using var process = Process.GetCurrentProcess();
        var cpu = process.TotalProcessorTime;
        long before = device.TrackedGpuMemoryBytes;
        double gpu = 0;
        long allocated = GC.GetAllocatedBytesForCurrentThread();
        for (int i = 0; i < samples.Length; i++)
        {
            long frame = Stopwatch.GetTimestamp();
            gpu += Frame();
            samples[i] = Stopwatch.GetElapsedTime(frame).TotalMilliseconds;
        }
        allocated = GC.GetAllocatedBytesForCurrentThread() - allocated;
        process.Refresh();
        double cpuMs = (process.TotalProcessorTime - cpu).TotalMilliseconds;
        Array.Sort(samples);
        Assert.Equal(created, device.ShadersCreated);
        Assert.Equal(before, device.TrackedGpuMemoryBytes);
        output.WriteLine(FormattableString.Invariant(
            $"{device.AdapterName} {policy} DXBC 8x8 ms pipeline={create:F4} first={first:F4} warm24={warm:F4} p50={samples[499]:F4} p95={samples[949]:F4} p99={samples[989]:F4} cpu/frame={cpuMs / samples.Length:F5} gpuDraw/frame={gpu / samples.Length:F5} bytes alloc={allocated} RAM={process.WorkingSet64} VRAM={device.QueryMemoryBudget().LocalUsageBytes} tracked={before} shaders={created} extra=0"));
    }
}
