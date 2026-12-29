using System;
using System.Collections.Generic;
using System.Linq;
using NumericsVector4 = System.Numerics.Vector4;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using AssetStudio.Shaders.SpirV;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class FlowAndTextureTests(ITestOutputHelper output)
{
    // SPIR-V 1.3, fragment shader with one loop iteration. Initial red and green lanes are exchanged.
    internal static byte[] SwapChannels()
    {
        var w = new SampleWords(25);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(4, 13, "swap", 8);
        w.Op(16, 13, 7);
        w.Op(71, 8, 30, 0);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(20, 3);
        w.Op(21, 4, 32, 0);
        w.Op(22, 5, 32);
        w.Op(23, 6, 5, 4);
        w.Op(32, 7, 3, 6);
        w.Op(59, 7, 8, 3);
        w.Op(43, 5, 9, 0);
        w.Op(43, 5, 10, 0x3f800000);
        w.Op(43, 4, 11, 0);
        w.Op(43, 4, 12, 1);
        w.Op(54, 1, 13, 0, 2);
        w.Op(248, 14);
        w.Op(249, 15);
        w.Op(248, 15);
        w.Op(245, 5, 16, 10, 14, 17, 21);
        w.Op(245, 5, 17, 9, 14, 16, 21);
        w.Op(245, 4, 18, 11, 14, 22, 21);
        w.Op(176, 3, 19, 18, 12);
        w.Op(246, 23, 21, 0);
        w.Op(250, 19, 20, 23);
        w.Op(248, 20);
        w.Op(249, 21);
        w.Op(248, 21);
        w.Op(128, 4, 22, 18, 12);
        w.Op(249, 15);
        w.Op(248, 23);
        w.Op(80, 6, 24, 16, 17, 9, 10);
        w.Op(62, 8, 24);
        w.Op(253);
        w.Op(56);
        return w.Bytes();
    }

    // At (3/8,3/8) in a 2x2 image, the linear weights are 9,3,3,1 over 16.
    // The nearest texel is red. Averaging both results gives (13/16, 1/8, 1/8, 1).
    internal static byte[] TwoFilters(bool indirect = false) => FilteredImage(1, indirect);

    internal static byte[] FilteredImage(uint dimension, bool indirect, bool sharedSampler = false)
    {
        var w = new SampleWords(indirect ? 37u : 30u);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(4, 19, "filters", 7);
        w.Op(16, 19, 7);
        w.Op(71, 7, 30, 0);
        for (uint resource = 13; resource <= 15; ++resource)
        {
            w.Op(71, resource, 34, 0);
            w.Op(71, resource, 33, resource - 13);
        }
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(22, 3, 32);
        w.Op(23, 4, 3, dimension == 1 ? 2u : 3u);
        w.Op(23, 5, 3, 4);
        w.Op(32, 6, 3, 5);
        w.Op(59, 6, 7, 3);
        w.Op(25, 8, 3, dimension, 0, 0, 0, 1, 0);
        w.Op(26, 9);
        w.Op(27, 10, 8);
        w.Op(32, 11, 0, 8);
        w.Op(32, 12, 0, 9);
        w.Op(59, 11, 13, 0);
        w.Op(59, 12, 14, 0);
        w.Op(59, sharedSampler ? 11u : 12u, 15, 0);
        w.Op(43, 3, 16, 0x3ec00000);
        if (dimension == 1)
            w.Op(44, 4, 17, 16, 16);
        else
            w.Op(44, 4, 17, 16, 16, 16);
        w.Op(43, 3, 18, 0x3f000000);
        if (indirect)
            w.Op(33, 30, 5);
        w.Op(54, 1, 19, 0, 2);
        w.Op(248, 20);
        if (indirect)
        {
            w.Op(57, 5, 31, 32);
            w.Op(62, 7, 31);
            w.Op(253);
            w.Op(56);
            w.Op(54, 5, 32, 0, 30);
            w.Op(248, 33);
            w.Op(57, 5, 34, 35);
            w.Op(254, 34);
            w.Op(56);
            w.Op(54, 5, 35, 0, 30);
            w.Op(248, 36);
        }
        w.Op(61, 8, 21, 13);
        w.Op(61, 9, 22, 14);
        w.Op(61, sharedSampler ? 8u : 9u, 23, 15);
        w.Op(86, 10, 24, 21, 22);
        w.Op(86, 10, 25, sharedSampler ? 23u : 21u, sharedSampler ? 22u : 23u);
        w.Op(87, 5, 26, 24, 17);
        w.Op(87, 5, 27, 25, 17);
        w.Op(129, 5, 28, 26, 27);
        w.Op(142, 5, 29, 28, 18);
        if (indirect)
            w.Op(254, 29);
        else
        {
            w.Op(62, 7, 29);
            w.Op(253);
        }
        w.Op(56);
        return w.Bytes();
    }

    [Fact]
    public void SharedSamplerKeepsEachImageOnItsOwnTextureUnit()
    {
        var query = Query(FilteredImage(1, false, sharedSampler: true));
        foreach (var target in new[] { ShaderTarget.Glsl, ShaderTarget.GlslEs })
        {
            var shader = Emit(query, target);
            var units = shader.Bindings.Where(b => b.Id == 14).ToArray();
            Assert.Equal(new uint?[] { 13, 15 }, units.Select(b => b.PairedImageId));
            Assert.NotEqual(units[0].Slot, units[1].Slot);
            Assert.NotEqual(shader.Names[24], shader.Names[25]);
            foreach (uint op in new uint[] { 24, 25 })
                Assert.Contains("texture(" + shader.Names[op] + ",", shader.Text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(2u, "3D")]
    [InlineData(3u, "Cube")]
    public void ThreeCoordinateSamplesKeepTheirTextureDimension(uint dimension, string suffix)
    {
        var query = Query(FilteredImage(dimension, false));
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            string type = target switch
            {
                ShaderTarget.Msl => "texture" + suffix.ToLowerInvariant(),
                ShaderTarget.Hlsl => "Texture" + suffix,
                _ => "sampler" + suffix
            };
            Assert.Contains(type, Emit(query, target).Text, StringComparison.Ordinal);
        }
    }

    private static ShaderQuery Query(byte[] source)
    {
        var module = SpirvProgram.Read(source);
        Assert.True(module.IsSuccess, module.Error?.Message);
        var query = module.Value.Select(null, null);
        Assert.True(query.IsSuccess, query.Error?.Message);
        return query.Value;
    }

    private static GeneratedShader Emit(ShaderQuery query, ShaderTarget target)
    {
        var result = query.Emit(target);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    [Fact]
    public void LoopBackEdgeReadsBothLanesBeforeEitherAssignment()
    {
        var query = Query(SwapChannels());
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            var text = Emit(query, target).Text;
            var edge = text.IndexOf(target == ShaderTarget.Hlsl ? "if (activeBlock == 21u)" : "case 21u:", StringComparison.Ordinal);
            Assert.True(edge >= 0);
            var body = text[edge..];
            int red = body.IndexOf("edge16 = v17;", StringComparison.Ordinal);
            int green = body.IndexOf("edge17 = v16;", StringComparison.Ordinal);
            int firstWrite = body.IndexOf("v16 = edge16;", StringComparison.Ordinal);
            Assert.True(red >= 0 && green >= 0 && firstWrite > red && firstWrite > green, body);
            Assert.Contains("v17 = edge17;", body, StringComparison.Ordinal);
            Assert.Contains("if (v19)", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void OneImageUsesTwoIndependentSamplerBindings()
    {
        var query = Query(TwoFilters());
        Assert.Single(query.Interface.Resources, static r => r.Kind == ResourceKind.Image);
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            var shader = Emit(query, target);
            var samplers = shader.Bindings.Where(static b => b.Id is 14 or 15).ToArray();
            Assert.Equal(2, samplers.Length);
            Assert.NotEqual(samplers[0].Slot, samplers[1].Slot);
            var plan = query.Bindings(target);
            foreach (var sampler in samplers)
            {
                Assert.Equal(sampler, Assert.Single(plan, b => b.Id == sampler.Id));
                if (target is ShaderTarget.Glsl or ShaderTarget.GlslEs)
                {
                    Assert.Equal(13u, sampler.PairedImageId);
                    string precision = target == ShaderTarget.GlslEs ? "highp " : "";
                    Assert.Contains($"layout(binding = {sampler.Slot}) uniform {precision}sampler2D {shader.Names[sampler.Id]};",
                        shader.Text, StringComparison.Ordinal);
                }
                else
                    Assert.Null(sampler.PairedImageId);
            }
            string method = target switch
            {
                ShaderTarget.Hlsl => ".Sample(",
                ShaderTarget.Msl => ".sample(",
                _ => "texture("
            };
            Assert.Equal(2, shader.Text.Split(method, StringSplitOptions.None).Length - 1);
            Assert.Contains(shader.Names[14], shader.Text, StringComparison.Ordinal);
            Assert.Contains(shader.Names[15], shader.Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ShaderModelFiveUsesAnSrvForReadOnlyStorageAndAUavForWrites()
    {
        var query = Query(StorageTransfer());
        var hlsl = Emit(query, ShaderTarget.Hlsl);
        var source = Assert.Single(hlsl.Bindings, static b => b.Id == 9);
        var destination = Assert.Single(hlsl.Bindings, static b => b.Id == 10);
        Assert.Equal(("t", 0u, ShaderAccess.Read), (source.Register, source.Slot, source.Access));
        Assert.Equal(("u", 0u, ShaderAccess.Write), (destination.Register, destination.Slot, destination.Access));
        Assert.Contains("Texture2D<float4> r9 : register(t0);", hlsl.Text, StringComparison.Ordinal);
        Assert.DoesNotContain("RWTexture2D<float4> r9", hlsl.Text, StringComparison.Ordinal);
        Assert.Contains("RWTexture2D<float4> r10 : register(u0);", hlsl.Text, StringComparison.Ordinal);
        Assert.Contains("v17 = r9[", hlsl.Text, StringComparison.Ordinal);
        Assert.Contains("] = v17;", hlsl.Text, StringComparison.Ordinal);
    }

    private static byte[] StorageTransfer()
    {
        var w = new SampleWords(18);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(5, 13, "transfer");
        w.Op(16, 13, 17, 1, 1, 1);
        w.Op(71, 9, 34, 0);
        w.Op(71, 9, 33, 5);
        w.Op(71, 9, 24);
        w.Op(71, 10, 34, 0);
        w.Op(71, 10, 33, 6);
        w.Op(71, 10, 25);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(22, 3, 32);
        w.Op(23, 4, 3, 4);
        w.Op(21, 5, 32, 0);
        w.Op(23, 6, 5, 2);
        w.Op(25, 7, 3, 1, 0, 0, 0, 2, 1);
        w.Op(32, 8, 0, 7);
        w.Op(59, 8, 9, 0);
        w.Op(59, 8, 10, 0);
        w.Op(43, 5, 11, 0);
        w.Op(44, 6, 12, 11, 11);
        w.Op(54, 1, 13, 0, 2);
        w.Op(248, 14);
        w.Op(61, 7, 15, 9);
        w.Op(61, 7, 16, 10);
        w.Op(98, 4, 17, 15, 12);
        w.Op(99, 16, 12, 17);
        w.Op(253);
        w.Op(56);
        return w.Bytes();
    }

    [Fact]
    public void HelpersReceiveTheSameTwoSamplersThroughBothCalls()
    {
        var query = Query(TwoFilters(indirect: true));
        Assert.Equal(new uint[] { 35, 32, 19 }, query.Functions.Select(static f => f.Id).ToArray());
        var metal = Emit(query, ShaderTarget.Msl);
        var calls = metal.Text.Split('\n').Where(static s => s.Contains(" = fn", StringComparison.Ordinal)).ToArray();
        Assert.Equal(2, calls.Length);
        Assert.All(calls, call => Assert.Contains("r13, r14, r15", call, StringComparison.Ordinal));
        Assert.Contains("r13.sample(r14,", metal.Text, StringComparison.Ordinal);
        Assert.Contains("r13.sample(r15,", metal.Text, StringComparison.Ordinal);
        Assert.Equal(3, metal.Bindings.Count);
    }

    [Fact]
    [Trait("Category", "Direct3D11")]
    public void ShaderModelFiveCompilesGeneratedVertexFragmentAndCompute()
    {
        foreach (byte[] source in new[] { ShaderSamples.Position(), ShaderSamples.Colors(), ShaderSamples.Kernel(),
            SwapChannels(), TwoFilters(), TwoFilters(indirect: true), StorageTransfer() })
        {
            var shader = Emit(Query(source), ShaderTarget.Hlsl);
            if (OperatingSystem.IsWindows())
            {
                var dxbc = Compile(shader.Text, shader.Profile);
                Assert.True(dxbc.AsSpan().StartsWith("DXBC"u8));
                output.WriteLine($"D3DCompile {shader.Profile} produced {dxbc.Length} bytes.");
            }
            else
            {
                Assert.Throws<PlatformNotSupportedException>(() => Compile(shader.Text, shader.Profile));
                output.WriteLine($"D3DCompile {shader.Profile} unavailable on {RuntimeInformation.OSDescription}.");
            }
        }
    }

    [Fact]
    [Trait("Category", "Direct3D11")]
    public void D3D11DrawVerifiesLoopSwapAndTwoTextureFilters()
    {
        var vertex = Emit(Query(ShaderSamples.Position()), ShaderTarget.Hlsl);
        var swapped = Emit(Query(SwapChannels()), ShaderTarget.Hlsl);
        var filtered = Emit(Query(TwoFilters()), ShaderTarget.Hlsl);
        if (OperatingSystem.IsWindows())
        {
            using var device = new D3D11PreviewDevice();
            using var context = device.EnterContextScope();
            var position = new ShaderPreviewStage(Compile(vertex.Text, vertex.Profile), [], []);
            var green = Draw(device, position, Compile(swapped.Text, swapped.Profile), swapped.Bindings);
            var weighted = Draw(device, position, Compile(filtered.Text, filtered.Profile), filtered.Bindings);
            Assert.Equal(new float[] { 0, 1, 0, 1 }, green);
            Assert.Equal(new float[] { 13f / 16, 1f / 8, 1f / 8, 1 }, weighted);
            output.WriteLine("D3D11 verified the loop back-edge and the nearest/linear texture samples.");
        }
        else
        {
            Assert.Throws<PlatformNotSupportedException>(() => Compile(vertex.Text, vertex.Profile));
            output.WriteLine($"D3D11 draw unavailable on {RuntimeInformation.OSDescription}.");
        }
    }

    internal static float[] Draw(IShaderPreviewDevice device, ShaderPreviewStage position, byte[] pixel,
        IReadOnlyList<ShaderBinding> bindings)
    {
        var state = new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Always };
        var fragment = new ShaderPreviewStage(pixel, [], []);
        var pipeline = device.CreateGraphicsPipeline(new PreviewGraphicsPipelineDesc(position, fragment, state,
            [new PreviewVertexAttribute("TEXCOORD", 0, 0, 4)], 16, ColorTargetFormats: [PreviewTextureFormat.Rgba32Float]));
        var target = device.CreateTexture(new PreviewTextureDesc(1, 1, PreviewTextureFormat.Rgba32Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        var vertices = device.CreateBuffer<NumericsVector4>([new(-1, -1, 0.5f, 1), new(3, -1, 0.5f, 1), new(-1, 3, 0.5f, 1)], PreviewBufferKind.Vertex);
        var indices = device.CreateBuffer<uint>([0, 1, 2], PreviewBufferKind.Index);
        GpuTextureHandle map = default;
        GpuSamplerHandle nearest = default, linear = default;
        try
        {
            device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipeline, 0, 0, 1, 1));
            if (bindings.Count != 0)
            {
                float[] texels = [1, 0, 0, 1, 0, 1, 0, 1, 0, 0, 1, 1, 1, 1, 1, 1];
                map = device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba32Float, PreviewTextureUsage.ShaderResource),
                    MemoryMarshal.AsBytes(texels.AsSpan()), [new PreviewTextureSubresource(0, 64, 32, 64)]);
                nearest = device.CreateSampler(new PreviewSamplerDesc(0, 1));
                linear = device.CreateSampler(new PreviewSamplerDesc(1, 1));
                int Slot(uint id) => checked((int)bindings.Single(b => b.Id == id).Slot);
                device.SetTexture(ShaderPreviewProgramKind.Pixel, Slot(13), map);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, Slot(14), nearest);
                device.SetSampler(ShaderPreviewProgramKind.Pixel, Slot(15), linear);
            }
            device.SetGeometry(vertices, indices, 16, PreviewPrimitiveTopology.TriangleList);
            device.DrawIndexed(3);
            return MemoryMarshal.Cast<byte, float>(device.ReadPixels(target, 1, 1, PreviewTextureFormat.Rgba32Float).AsSpan()).ToArray();
        }
        finally
        {
            device.ClearBindings();
            if (nearest.IsValid) device.DestroySampler(nearest);
            if (linear.IsValid) device.DestroySampler(linear);
            if (map.IsValid) device.DestroyTexture(map);
            device.DestroyBuffer(vertices);
            device.DestroyBuffer(indices);
            device.DestroyTexture(target);
            device.DestroyGraphicsPipeline(pipeline);
        }
    }

    [Fact]
    [Trait("Category", "Direct3D11")]
    public void D3D11DispatchPreservesSentinelsOutsideFourInvocations()
    {
        var compute = Emit(Query(ShaderSamples.Kernel()), ShaderTarget.Hlsl);
        Assert.Equal(0u, Assert.Single(compute.Bindings, static b => b.Register == "u").Slot);
        if (OperatingSystem.IsWindows())
        {
            var actual = RunKernel(Compile(compute.Text, compute.Profile));
            Assert.Equal(new uint[] { 1, 4, 22, 46, 0x12AB34CD, 0xAADD5522 }, actual);
            output.WriteLine("D3D11 dispatch and readback verified four integers and two untouched sentinels.");
        }
        else
        {
            Assert.Throws<PlatformNotSupportedException>(() => Compile(compute.Text, compute.Profile));
            output.WriteLine($"D3D11 dispatch unavailable on {RuntimeInformation.OSDescription}.");
        }
    }

    private static uint[] RunKernel(byte[] shader)
    {
        const string initialize = """
            RWStructuredBuffer<uint> values : register(u0);
            [numthreads(1, 1, 1)]
            void main() {
                values[0] = 0u; values[1] = 1u; values[2] = 7u; values[3] = 15u;
                values[4] = 0x12AB34CDu; values[5] = 0xAADD5522u;
            }
            """;
        const string inspect = """
            StructuredBuffer<uint> values : register(t0);
            RWTexture2D<float4> result : register(u0);
            [numthreads(1, 1, 1)]
            void main(uint3 id : SV_DispatchThreadID) {
                uint v = values[id.x];
                result[id.xy] = float4(v & 0xffffu, v >> 16u, 0.0, 1.0);
            }
            """;
        using var device = new D3D11PreviewDevice();
        using var context = device.EnterContextScope();
        var buffer = device.CreateComputeBuffer(6, sizeof(uint));
        var texture = device.CreateTexture(new PreviewTextureDesc(6, 1, PreviewTextureFormat.Rgba32Float,
            PreviewTextureUsage.UnorderedAccess | PreviewTextureUsage.CopySource));
        try
        {
            device.SetComputeOutput(0, buffer);
            Dispatch(Compile(initialize, "cs_5_0"), 1);
            Dispatch(shader, 4);
            device.SetComputeOutput(0, default(GpuComputeBufferHandle));
            device.SetStructuredBuffer(ShaderPreviewProgramKind.Compute, 0, buffer);
            device.SetComputeOutput(0, texture);
            Dispatch(Compile(inspect, "cs_5_0"), 6);
            device.ClearBindings();
            var pixels = MemoryMarshal.Cast<byte, float>(device.ReadPixels(texture, 6, 1, PreviewTextureFormat.Rgba32Float).AsSpan());
            var values = new uint[6];
            for (int i = 0; i < values.Length; i++)
                values[i] = checked((uint)pixels[i * 4]) | (checked((uint)pixels[i * 4 + 1]) << 16);
            return values;
        }
        finally
        {
            device.DestroyTexture(texture);
            device.DestroyComputeBuffer(buffer);
        }

        void Dispatch(byte[] bytecode, uint groups)
        {
            var kernel = new ShaderPreviewComputeKernel("Arithmetic", "main", new ShaderPreviewStage(bytecode, [], []), 1, 1, 1, []);
            var pipeline = device.CreateComputePipeline(new PreviewComputePipelineDesc(kernel));
            try
            {
                device.BindComputePipeline(pipeline);
                device.Dispatch(groups, 1, 1);
            }
            finally
            {
                device.DestroyComputePipeline(pipeline);
            }
        }
    }

    [DllImport("d3dcompiler_47.dll", ExactSpelling = true, CharSet = CharSet.Ansi)]
    private static extern int D3DCompile(byte[] data, nuint size, nint name, nint defines, nint include,
        string entry, string profile, uint flags, uint effectFlags, out nint result, out nint errors);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nint BlobData(nint blob);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate nuint BlobSize(nint blob);

    private static byte[] ReadBlob(nint blob)
    {
        var methods = Marshal.ReadIntPtr(blob);
        var pointer = Marshal.GetDelegateForFunctionPointer<BlobData>(Marshal.ReadIntPtr(methods, 3 * IntPtr.Size))(blob);
        var size = Marshal.GetDelegateForFunctionPointer<BlobSize>(Marshal.ReadIntPtr(methods, 4 * IntPtr.Size))(blob);
        var bytes = new byte[checked((int)size)];
        Marshal.Copy(pointer, bytes, 0, bytes.Length);
        return bytes;
    }

    internal static byte[] Compile(string source, string profile)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("D3DCompile requires Windows.");
        var bytes = Encoding.UTF8.GetBytes(source);
        int hr = D3DCompile(bytes, (nuint)bytes.Length, 0, 0, 0, "main", profile, 0, 0, out var code, out var errors);
        try
        {
            if (hr < 0 || code == 0)
            {
                string detail = errors == 0 ? $"HRESULT {hr:X8}" : Encoding.UTF8.GetString(ReadBlob(errors)).TrimEnd('\0');
                throw new InvalidOperationException($"{profile} {detail}\n{source}");
            }
            return ReadBlob(code);
        }
        finally
        {
            if (errors != 0) Marshal.Release(errors);
            if (code != 0) Marshal.Release(code);
        }
    }
}
