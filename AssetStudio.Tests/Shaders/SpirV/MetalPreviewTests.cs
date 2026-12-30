using System;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Shaders.SpirV;
using Xunit;
using Xunit.Abstractions;
using Vec4 = System.Numerics.Vector4;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class MetalPreviewTests(ITestOutputHelper output)
{
    private static PreviewGraphicsPipelineDesc Pair(byte[] fragment, string entry, int extent)
    {
        var state = new ShaderPreviewState { ZWrite = false, ZTest = ShaderPreviewDepth.Off, Cull = ShaderPreviewCull.Off };
        return new(new(ShaderSamples.Position(), [], []), new ShaderPreviewStage(fragment, [], []) { EntryPoint = entry },
            state, [new PreviewVertexAttribute("POSITION", 0, 0, 4) { Location = 0 }], 16, ColorTargetCount: extent);
    }

    [Fact]
    public void MetalPlanPreservesSparseOutputsAndRejectsAmbiguousLayout()
    {
        var desc = Pair(ShaderSamples.Colors(), "main", 3);
        var plan = MetalProgramPlan.Create(desc);
        Assert.Equal(new[] { 0, 2 }, plan.Colors.Locations);
        Assert.Equal("MSL 2.3 macOS", plan.Fragment.Source.Profile);
        Assert.Contains("[[color(2)]]", plan.Fragment.Source.Text);
        Assert.Equal(0, plan.VertexBuffer);
        Assert.Throws<NotSupportedException>(() => MetalProgramPlan.Create(desc with { ColorTargetCount = 2 }));
        Assert.Throws<InvalidDataException>(() => MetalProgramPlan.Create(desc with { VertexStride = 8 }));
        Assert.Throws<NotSupportedException>(() => MetalProgramPlan.Create(desc with { Multisampled = true }));
    }

    [Fact]
    public void TextureAndSamplerBindingsAndSpecializationsAreIndependent()
    {
        var pair = MetalProgramPlan.Create(Pair(FlowAndTextureTests.TwoFilters(true), "filters", 1));
        Assert.Collection(pair.Fragment.Source.Bindings,
            image => Assert.Equal(("texture", 0u, 0u), (image.Register, image.Slot, image.Binding!.Value)),
            near => Assert.Equal(("sampler", 0u, 1u), (near.Register, near.Slot, near.Binding!.Value)),
            linear => Assert.Equal(("sampler", 1u, 2u), (linear.Register, linear.Slot, linear.Binding!.Value)));
        var combined = MetalProgramPlan.Create(Pair(FlowAndTextureTests.FilteredImage(1, false, true), "filters", 1));
        Assert.Equal(2, combined.Fragment.Source.Bindings.Count(b => b.Register == "texture"));
        Assert.Single(combined.Fragment.Source.Bindings, b => b.Register == "sampler");
        var kernel = new ShaderPreviewStage(ShaderSamples.Specialized(), [], []) { EntryPoint = "first" };
        MetalStageSource Resolve(uint size) => MetalStageSource.Select(kernel, ShaderPreviewProgramKind.Compute,
            [new PreviewSpecializationConstantOverride(0, new PreviewSpecializationConstantValue(size))]);
        var small = Resolve(2);
        var large = Resolve(8);
        Assert.Equal(2u, small.Query.Interface.WorkgroupSize[0]);
        Assert.Equal(8u, large.Query.Interface.WorkgroupSize[0]);
        Assert.Equal(8ul, small.Query.Interface.Resources.Single(r => r.Usage == ShaderUsage.Used).Layout!.End);
        Assert.Equal(32ul, large.Query.Interface.Resources.Single(r => r.Usage == ShaderUsage.Used).Layout!.End);
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void DirectMetalVerifiesPlatformBoundaryOrExecutesOnMac()
    {
        if (!OperatingSystem.IsMacOS())
        {
            Assert.NotEqual("1", Environment.GetEnvironmentVariable("ASSETSTUDIO_REQUIRE_DIRECT_METAL"));
            Assert.Throws<PlatformNotSupportedException>(() => new MetalPreviewDevice());
            output.WriteLine("Direct Metal execution unavailable. Only the non-Apple loading boundary was checked.");
        }
        else
        {
            using var device = new MetalPreviewDevice();
            using var context = device.EnterContextScope();
            output.WriteLine(device.BackendName);
            VerifyCompute(device);
            VerifyColors(device);
            VerifyFilters(device);
        }
    }

    private static void VerifyCompute(MetalPreviewDevice device)
    {
        var kernel = new ShaderPreviewComputeKernel("dispatch", "main", new(ShaderSamples.Kernel(), [], []), 1, 1, 1, []);
        var pipeline = device.CreateComputePipeline(new(kernel));
        uint[] values = [0, 1, 7, 15, 0x12345678, 0xAABBCCDD];
        var buffer = device.CreateComputeBuffer(values.Length, sizeof(uint));
        device.Upload(buffer, MemoryMarshal.AsBytes(values.AsSpan()));
        device.BindComputePipeline(pipeline);
        device.SetComputeOutput(0, buffer);
        device.Dispatch(4, 1, 1);
        device.Read(buffer, MemoryMarshal.AsBytes(values.AsSpan()));
        Assert.Equal(new uint[] { 1, 4, 22, 46, 0x12345678, 0xAABBCCDD }, values);
        device.DestroyComputePipeline(pipeline);
        device.DestroyComputeBuffer(buffer);
    }

    private static void VerifyColors(MetalPreviewDevice device)
    {
        var pipeline = device.CreateGraphicsPipeline(Pair(ShaderSamples.Colors(), "main", 3));
        var desc = new PreviewTextureDesc(8, 8, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource);
        var first = device.CreateTexture(desc);
        var gap = device.CreateTexture(desc);
        var last = device.CreateTexture(desc);
        device.ClearColor(first, Vec4.Zero);
        device.ClearColor(gap, new(0, 0, 1, 1));
        device.ClearColor(last, Vec4.Zero);
        var vertices = device.CreateBuffer<Vec4>([new(-1, -1, 0, 1), new(3, -1, 0, 1), new(-1, 3, 0, 1)], PreviewBufferKind.Vertex);
        device.SetGeometry(vertices, default, 16, PreviewPrimitiveTopology.TriangleList);
        device.SetRenderPass(new(first, default, pipeline, 0, 0, 8, 8, SecondaryColorTarget: gap, AdditionalColorTargets: [last]));
        device.DrawVertices(3);
        Check(device.ReadFrame(first), [255, 0, 0, 255], 0);
        Check(device.ReadFrame(gap), [0, 0, 255, 255], 0);
        Check(device.ReadFrame(last), [0, 255, 0, 255], 0);
        device.DestroyGraphicsPipeline(pipeline);
        device.DestroyTexture(first);
        device.DestroyTexture(gap);
        device.DestroyTexture(last);
    }

    private static void VerifyFilters(MetalPreviewDevice device)
    {
        var target = device.CreateTexture(new(8, 8, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
        var input = device.CreateTexture(new(2, 2, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.ShaderResource),
            [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255]);
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, input);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 1, device.CreateSampler(new(0, 1)));
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 2, device.CreateSampler(new(1, 1)));
        foreach (bool indirect in new[] { false, true })
        {
            var pipeline = device.CreateGraphicsPipeline(Pair(FlowAndTextureTests.TwoFilters(indirect), "filters", 1));
            device.ClearColor(target, Vec4.Zero);
            device.SetRenderPass(new(target, default, pipeline, 0, 0, 8, 8));
            device.DrawVertices(3);
            Check(device.ReadFrame(target), [207, 32, 32, 255], 1);
            device.DestroyGraphicsPipeline(pipeline);
        }
    }

    private static void Check(ShaderPreviewFrame frame, byte[] expected, int tolerance)
    {
        Assert.Equal(8 * 8 * 4, frame.RgbaPixels.Length);
        for (int i = 0; i < frame.RgbaPixels.Length; i++)
            Assert.InRange(Math.Abs(frame.RgbaPixels[i] - expected[i % 4]), 0, tolerance);
    }
}
