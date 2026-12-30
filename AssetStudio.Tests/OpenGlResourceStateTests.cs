using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using Xunit;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class OpenGlResourceStateTests
{
    private static readonly PreviewTextureDesc Color = new(7, 5, PreviewTextureFormat.Rgba8Unorm,
        PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource | PreviewTextureUsage.ShaderResource);

    [Fact]
    public void AttachmentSlotsDistinguishSparseOutputsFromContiguousHdrpTargets()
    {
        var first = new GpuTextureHandle(1);
        var last = new GpuTextureHandle(2);
        Span<GpuTextureHandle> slots = stackalloc GpuTextureHandle[8];
        var pass = new PreviewRenderPassDesc(first, default, default, 0, 0, 7, 5, AdditionalColorTargets: [last]);
        Assert.Equal(3, OpenGlPreviewDevice.ResolveColorAttachments(pass, 3, slots));
        Assert.Equal(first, slots[0]);
        Assert.False(slots[1].IsValid);
        Assert.Equal(last, slots[2]);
        Assert.Equal(2, OpenGlPreviewDevice.ResolveColorAttachments(pass, 2, slots));
        Assert.Equal(last, slots[1]);
        Assert.False(slots[2].IsValid);
        Assert.Equal(3, OpenGlPreviewDevice.ResolveColorAttachments(pass with { AdditionalColorTargets = [default, last] }, 3, slots));
        Assert.False(slots[1].IsValid);
        Assert.Equal(last, slots[2]);
        Assert.Equal(0, OpenGlPreviewDevice.ResolveColorAttachments(default, 0, slots));
        Assert.False(slots[0].IsValid);
    }

    [Fact]
    public void UploadValidatesTheLastBlockAndDoesNotCopyTightlyPackedPixels()
    {
        byte[] pixels = new byte[7 * 5 * 4];
        using var borrowed = new OpenGlUpload(pixels, Color, 7, 5, 1);
        pixels[^1] = 127;
        Assert.Equal(127, borrowed.Data[^1]);
        var blocks = Color with { Format = PreviewTextureFormat.Bc1Unorm };
        Assert.Throws<InvalidDataException>(() => { using var data = new OpenGlUpload(new byte[31], blocks, 7, 5, 1); });
        Assert.Throws<InvalidDataException>(() => { using var data = new OpenGlUpload(new byte[64], blocks, 7, 5, 1, rowPitch: 15); });
        byte[] padded = new byte[77];
        padded[0] = 1;
        padded[20] = 2;
        padded[41] = 3;
        padded[61] = 4;
        using var packed = new OpenGlUpload(padded, blocks, 7, 5, 2, rowPitch: 20, slicePitch: 41);
        Assert.Equal(64, packed.Data.Length);
        for (int i = 0; i < 4; i++) Assert.Equal(i + 1, packed.Data[i * 16]);
        Assert.Throws<InvalidDataException>(() => { using var data = new OpenGlUpload(padded.AsSpan(0, 76), blocks, 7, 5, 2, 20, 41); });
    }

    [Fact]
    public void FreeMemoryOnAdapterCannotBeReportedAsOurOwnConsumption()
    {
        const int kb = 1024;
        var now = DateTimeOffset.UtcNow;
        var budget = OpenGlBudget.FromNvx("OpenGL", "adapter", 17, GpuMemoryArchitecture.Discrete,
            now, 40 * kb, 1024, 2048, 600);
        Assert.Equal(17, budget.AdapterLuid);
        Assert.Equal(640 * kb, budget.LocalBudgetBytes);
        Assert.Equal(40 * kb, budget.LocalUsageBytes);
        Assert.Equal(0, budget.NonLocalUsageBytes);
        Assert.Equal(1024 * kb, budget.DedicatedVideoMemoryBytes);
        var uma = OpenGlBudget.FromNvx("OpenGL", "adapter", 18, GpuMemoryArchitecture.UnifiedMemory,
            now, 40 * kb, 0, 1024, 1000);
        Assert.Equal(40 * kb, uma.EffectiveUsageBytes);
        Assert.Equal(1024 * kb, uma.EffectiveBudgetBytes);
    }

    [Fact]
    public void StorageCountsDepthStencilAndTheActualDecodedFormat()
    {
        var depth = Color with { Format = PreviewTextureFormat.Depth32Float, IncludeStencil = true };
        var depthStencil = new GlTextureResource(1, GlDispatchTable.GL_TEXTURE_2D, depth, default);
        Assert.Equal(7 * 5 * 8, OpenGlResourceTable.EstimateTextureStorageBytes(depthStencil));
        var hdr = new GlTextureResource(2, GlDispatchTable.GL_TEXTURE_2D,
            Color with { Format = PreviewTextureFormat.Bc6hUf16 }, new(GlDispatchTable.GL_RGBA16F, 0, 0, false));
        Assert.Equal(7 * 5 * 8, OpenGlResourceTable.EstimateTextureStorageBytes(hdr));
    }

    [Theory]
    [InlineData(28)]
    [InlineData(29)]
    [InlineData(32)]
    [Trait("Category", "Graphics")]
    public void PaddedRgbaRowsSurviveCreationAndUpdate(int rowPitch)
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        const int rowBytes = 7 * 4;
        int length = 4 * rowPitch + rowBytes;
        byte[] bytes = new byte[length + 6];
        byte[] packed = new byte[5 * rowBytes];
        for (int i = 0; i < packed.Length; i++) packed[i] = (byte)(i * 11 + 5);
        for (int y = 0; y < 5; y++)
            packed.AsSpan(y * rowBytes, rowBytes).CopyTo(bytes.AsSpan(3 + y * rowPitch, rowBytes));
        var target = device.CreateTexture(Color, bytes, [new PreviewTextureSubresource(3, length, rowPitch, length)]);
        Assert.Equal(packed, device.ReadPixels(target, 7, 5, Color.Format));
        device.ClearColor(target, NumericsVector4.Zero);
        device.UpdateTexture2D(target, bytes.AsSpan(3, length), rowPitch);
        Assert.Equal(packed, device.ReadPixels(target, 7, 5, Color.Format));
        Assert.Throws<InvalidDataException>(() => device.UpdateTexture2D(target, bytes.AsSpan(3, length - 1), rowPitch));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.UpdateTexture2D(target, bytes, rowPitch, arraySlice: 1));
        Assert.Throws<ArgumentOutOfRangeException>(() => device.UpdateTexture2D(target, bytes, rowPitch, mipLevel: 1));
        Assert.Equal(packed, device.ReadPixels(target, 7, 5, Color.Format));
        Assert.Equal(2L * packed.Length, device.CaptureResourceActivity().TextureUploadBytes);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Graphics")]
    public void SparseOutputsAndStreamedIndicesKeepTheirOwnAttachmentsAndVaos(bool shortIndices)
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        var first = device.CreateTexture(Color);
        var third = device.CreateTexture(Color);
        var pipeline = device.CreateGraphicsPipeline(SparseProgram());
        var pass = new PreviewRenderPassDesc(first, default, pipeline, 0, 0, 7, 5, AdditionalColorTargets: [third]);
        float[] triangle = [-1, -1, 3, -1, -1, 3];
        byte[] indices = shortIndices
            ? MemoryMarshal.AsBytes(new ushort[] { 1, 0, 1, 2 }.AsSpan()).ToArray()
            : MemoryMarshal.AsBytes(new uint[] { 1, 0, 1, 2 }.AsSpan()).ToArray();
        var vb = device.CreateBuffer(MemoryMarshal.AsBytes(triangle.AsSpan()), PreviewBufferKind.Vertex, mutable: true);
        var ib = device.CreateBuffer(indices, shortIndices ? PreviewBufferKind.Index16 : PreviewBufferKind.Index, mutable: true);
        device.ClearColor(first, NumericsVector4.Zero);
        device.ClearColor(third, NumericsVector4.Zero);
        device.SetRenderPass(pass);
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList);
        device.DrawIndexed(3, 1);
        CheckColor(device, first, [255, 0, 0, 255]);
        CheckColor(device, third, [0, 255, 0, 255]);
        var active = device.CaptureResourceActivity();
        Assert.Equal(1, active.CachedVaos);
        nint mapped = device.MapDynamicBuffer(ib);
        Marshal.Copy(indices, 0, mapped, indices.Length);
        device.UnmapDynamicBuffer(ib);
        device.SetRenderPass(pass);
        device.DrawIndexedInstanced(3, 1, 1);
        var repeated = device.CaptureResourceActivity();
        Assert.Equal(active.VaoCreations, repeated.VaoCreations);
        Assert.Equal(active.FboCreations, repeated.FboCreations);
        Assert.Equal(active.VaoHits + 1, repeated.VaoHits);
        Assert.Equal(active.FboHits + 1, repeated.FboHits);
        Assert.Equal(active.BufferStorageReplacements + 1, repeated.BufferStorageReplacements);
        device.DestroyTexture(third);
        device.DestroyBuffer(ib);
        var destroyed = device.CaptureResourceActivity();
        Assert.Equal(0, destroyed.CachedVaos);
        Assert.Equal(2, destroyed.FboInvalidations);
        Assert.Equal(1, destroyed.VaoInvalidations);

        device.Flush();
        third = device.CreateTexture(Color);
        ib = device.CreateBuffer(indices, shortIndices ? PreviewBufferKind.Index16 : PreviewBufferKind.Index, mutable: true);
        device.ClearColor(third, NumericsVector4.Zero);
        device.SetRenderPass(pass with { AdditionalColorTargets = [third] });
        device.SetGeometry(vb, ib, 8, PreviewPrimitiveTopology.TriangleList, shortIndices ? 2 : 4);
        device.DrawIndexed(3);
        CheckColor(device, third, [0, 255, 0, 255]);
        var replaced = device.CaptureResourceActivity();
        Assert.Equal(active.VaoCreations + 1, replaced.VaoCreations);
        Assert.Equal(active.FboCreations + 2, replaced.FboCreations);
        Assert.Equal(active.ProgramsCompiled, replaced.ProgramsCompiled);
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void LinearAndSrgbTargetsRecoverTheirEncodingAcrossClears()
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        var encoded = device.CreateTexture(Color with { Srgb = true });
        var linear = device.CreateTexture(Color);
        var value = new NumericsVector4(0.5f, 0.5f, 0.5f, 1f);
        for (int i = 0; i < 2; i++)
        {
            device.ClearColor(encoded, value);
            CheckMidpoint(encoded, 187, 188);
            device.ClearColor(linear, value);
            CheckMidpoint(linear, 127, 128);
        }

        void CheckMidpoint(GpuTextureHandle target, byte minimum, byte maximum)
        {
            byte[] pixels = device.ReadPixels(target, 7, 5, Color.Format);
            Assert.Equal(7 * 5 * 4, pixels.Length);
            for (int i = 0; i < pixels.Length; i += 4)
            {
                Assert.InRange(pixels[i], minimum, maximum);
                Assert.Equal(pixels[i], pixels[i + 1]);
                Assert.Equal(pixels[i], pixels[i + 2]);
                Assert.Equal(255, pixels[i + 3]);
            }
        }
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void ConstantVertexStreamChangesWithoutReadingUpdatedBytesBackFromDriver()
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        var target = device.CreateTexture(Color);
        var program = device.CreateGraphicsPipeline(FullscreenProgram(
            "layout(location=0) in vec4 tint; out vec4 value;", "value = tint;",
            "in vec4 value;", "value", [new PreviewVertexAttribute("COLOR", 0, 0, 4)]));
        var buffer = device.CreateBuffer(MemoryMarshal.AsBytes(new float[] { 1, 0, 0, 1 }.AsSpan()),
            PreviewBufferKind.Vertex, mutable: true);
        var pass = new PreviewRenderPassDesc(target, default, program, 0, 0, 7, 5);
        device.SetRenderPass(pass);
        device.SetVertexStreams([new(buffer, 0)], default);
        device.DrawVertices(3);
        CheckColor(device, target, [255, 0, 0, 255]);
        long read = device.CaptureResourceActivity().BufferReadBytes;
        device.UpdateBuffer(buffer, MemoryMarshal.AsBytes(new float[] { 0, 1, 0, 1 }.AsSpan()));
        device.SetRenderPass(pass);
        device.DrawVertices(3);
        CheckColor(device, target, [0, 255, 0, 255]);
        Assert.Equal(read, device.CaptureResourceActivity().BufferReadBytes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    [Trait("Category", "Graphics")]
    public void NativeComputeReadsOneImageAndPublishesAnotherToTheNextFragmentShader(bool explicitBindings)
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        string srcBinding = explicitBindings ? "binding=0, " : "";
        string dstBinding = explicitBindings ? "binding=1, " : "";
        byte[] source = Encoding.UTF8.GetBytes($$"""
            #version 430 core
            layout(local_size_x=1, local_size_y=1) in;
            layout({{srcBinding}}rgba8) readonly uniform image2D src;
            layout({{dstBinding}}rgba8) writeonly uniform image2D dst;
            void main() {
                ivec2 p = ivec2(gl_GlobalInvocationID.xy);
                imageStore(dst, p, imageLoad(src, p).bgra);
            }
            """);
        var kernel = new ShaderPreviewComputeKernel("Test/ChannelOrder", "main",
            new ShaderPreviewStage(source, [], []), 1, 1, 1,
            [new ShaderPreviewComputeOutput("dst", 1, ShaderPreviewTextureDimension.Texture2D)]);
        var desc = new PreviewComputePipelineDesc(kernel, NativeCompute: new(PreviewShaderIrFormat.GlslCore, source));
        if (!device.UsesNativeGlCompute)
        {
            Assert.Throws<NotSupportedException>(() =>
            {
                device.BindComputePipeline(device.CreateComputePipeline(desc));
                device.Dispatch(7, 5, 1);
            });
            Assert.Equal(0, device.CaptureResourceActivity().CpuDispatches);
            return;
        }
        var storage = Color with { Usage = Color.Usage | PreviewTextureUsage.UnorderedAccess };
        var input = device.CreateTexture(storage);
        var output = device.CreateTexture(storage);
        var target = device.CreateTexture(Color);
        device.ClearColor(input, new NumericsVector4(1, 0, 0, 1));
        device.ClearColor(output, NumericsVector4.Zero);
        device.BindComputePipeline(device.CreateComputePipeline(desc));
        device.SetComputeOutput(0, input);
        device.SetComputeOutput(1, output);
        device.Dispatch(7, 5, 1);
        device.ClearBindings();

        var program = device.CreateGraphicsPipeline(FullscreenProgram("", "",
            "uniform sampler2D pixels;", "texelFetch(pixels, ivec2(gl_FragCoord.xy), 0)", []));
        device.SetRenderPass(new PreviewRenderPassDesc(target, default, program, 0, 0, 7, 5));
        device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, output);
        device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, device.CreateSampler(new PreviewSamplerDesc(0, 1)));
        device.DrawVertices(3);
        CheckColor(device, target, [0, 0, 255, 255]);
        var activity = device.CaptureResourceActivity();
        Assert.Equal(1, activity.NativeDispatches);
        Assert.Equal(0, activity.CpuDispatches);
        Assert.Equal(0, activity.BufferReadBytes);
    }

    [Theory]
    [InlineData("rgba8", "image2D", true)]
    [InlineData("rgba32f", "image2D", false)]
    [InlineData("rgba8", "image3D", false)]
    [Trait("Category", "Graphics")]
    public void AliasedComputeImagesSharePermissionsOnlyWithTheSameLayout(string format, string type, bool compatible)
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        string coordinates = type == "image3D" ? "ivec3(p,0)" : "p";
        byte[] source = Encoding.UTF8.GetBytes($$"""
            #version 430 core
            layout(local_size_x=1, local_size_y=1) in;
            layout(binding=0, rgba8) readonly uniform image2D inputImage;
            layout(binding=0, {{format}}) writeonly uniform {{type}} outputImage;
            void main() {
                ivec2 p = ivec2(gl_GlobalInvocationID.xy);
                vec4 v = imageLoad(inputImage, p);
                imageStore(outputImage, {{coordinates}}, v.bgra);
            }
            """);
        var kernel = new ShaderPreviewComputeKernel("Test/ImageUnit", "main",
            new ShaderPreviewStage(source, [], []), 1, 1, 1,
            [new ShaderPreviewComputeOutput("outputImage", 0, ShaderPreviewTextureDimension.Texture2D)]);
        var desc = new PreviewComputePipelineDesc(kernel, NativeCompute: new(PreviewShaderIrFormat.GlslCore, source));
        var handle = device.CreateTexture(Color with { Usage = Color.Usage | PreviewTextureUsage.UnorderedAccess });
        device.ClearColor(handle, new NumericsVector4(1, 0, 0, 1));
        void Execute()
        {
            device.BindComputePipeline(device.CreateComputePipeline(desc));
            device.SetComputeOutput(0, handle);
            device.Dispatch(7, 5, 1);
        }
        if (device.UsesNativeGlCompute && compatible)
        {
            Execute();
            device.ClearBindings();
            CheckColor(device, handle, [0, 0, 255, 255]);
            Assert.Equal(1, device.CaptureResourceActivity().NativeDispatches);
        }
        else
        {
            var error = Assert.Throws<NotSupportedException>(Execute);
            if (device.UsesNativeGlCompute) Assert.Contains("image unit 0", error.Message);
            Assert.Equal(0, device.CaptureResourceActivity().NativeDispatches);
        }
        Assert.Equal(0, device.CaptureResourceActivity().CpuDispatches);
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void ShorterInstanceBatchClearsOldValuesAndReusesOnlyTheProvenZeroTail()
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        var target = device.CreateTexture(Color);
        var pipeline = device.CreateGraphicsPipeline(FullscreenProgram("", "",
            "layout(std140) uniform Tints { vec4 colors[4]; };", "colors[0] + colors[3]", []));
        float[] values = new float[16];
        values[14] = 1;
        var buffer = device.CreateBuffer(MemoryMarshal.AsBytes(values.AsSpan()), PreviewBufferKind.Constant, mutable: true);
        device.SetConstantBuffer(ShaderPreviewProgramKind.Pixel, 0, buffer);

        void Draw(ReadOnlySpan<byte> expected)
        {
            device.SetRenderPass(new PreviewRenderPassDesc(target, default, pipeline, 0, 0, 7, 5));
            device.DrawVertices(3);
            CheckColor(device, target, expected);
        }

        Draw([0, 0, 255, 0]);
        values[14] = 0;
        values[0] = 1;
        values[3] = 1;
        device.UpdateBuffer(buffer, MemoryMarshal.AsBytes(values.AsSpan()));
        Draw([255, 0, 0, 255]);
        var before = device.CaptureResourceActivity();
        values[0] = 0;
        values[1] = 1;
        device.UpdateBuffer(buffer, MemoryMarshal.AsBytes(values.AsSpan()));
        Draw([0, 255, 0, 255]);
        var after = device.CaptureResourceActivity();
        Assert.Equal(16, after.BufferUploadBytes - before.BufferUploadBytes);
        Assert.Equal(before.ProgramsCompiled, after.ProgramsCompiled);
        Assert.Equal(before.BufferStorageReplacements, after.BufferStorageReplacements);

        values[14] = 1;
        nint mapped = device.MapDynamicBuffer(buffer);
        Marshal.Copy(values, 0, mapped, values.Length);
        device.UnmapDynamicBuffer(buffer);
        Draw([0, 255, 255, 255]);
        values[14] = 0;
        device.UpdateBuffer(buffer, MemoryMarshal.AsBytes(values.AsSpan()));
        Draw([0, 255, 0, 255]);
        Assert.Equal(64, device.CaptureResourceActivity().BufferUploadBytes - after.BufferUploadBytes);
    }

    private static PreviewGraphicsPipelineDesc FullscreenProgram(string inputs, string assignments,
        string uniforms, string expression, PreviewVertexAttribute[] attributes)
    {
        byte[] vertex = Encoding.UTF8.GetBytes($$"""
            #version 410 core
            {{inputs}}
            void main() {
                {{assignments}}
                vec2 p = vec2(gl_VertexID == 1 ? 3.0 : -1.0, gl_VertexID == 2 ? 3.0 : -1.0);
                gl_Position = vec4(p, 0.5, 1.0);
            }
            """);
        byte[] fragment = Encoding.UTF8.GetBytes($$"""
            #version 410 core
            {{uniforms}}
            layout(location=0) out vec4 result;
            void main() { result = {{expression}}; }
            """);
        return new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vertex, [], []), new ShaderPreviewStage(fragment, [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            attributes, 0, NativeVertex: new(PreviewShaderIrFormat.GlslCore, vertex),
            NativeFragment: new(PreviewShaderIrFormat.GlslCore, fragment));
    }

    private static void CheckColor(OpenGlPreviewDevice device, GpuTextureHandle target, ReadOnlySpan<byte> rgba)
    {
        byte[] pixels = device.ReadPixels(target, Color.Width, Color.Height, Color.Format);
        Assert.Equal(7 * 5 * 4, pixels.Length);
        for (int index = 0; index < pixels.Length; index += 4)
            Assert.True(pixels.AsSpan(index, 4).SequenceEqual(rgba), $"Pixel {index / 4} was {Convert.ToHexString(pixels, index, 4)}.");
    }

    private static PreviewGraphicsPipelineDesc SparseProgram()
    {
        byte[] vertex = Encoding.UTF8.GetBytes("""
            #version 410 core
            layout(location=0) in vec2 pos;
            void main() { gl_Position = vec4(pos, 0.5, 1.0); }
            """);
        byte[] fragment = Encoding.UTF8.GetBytes("""
            #version 410 core
            layout(location=0) out vec4 first;
            layout(location=2) out vec4 third;
            void main() {
                first = vec4(1.0, 0.0, 0.0, 1.0);
                third = vec4(0.0, 1.0, 0.0, 1.0);
            }
            """);
        return new PreviewGraphicsPipelineDesc(
            new ShaderPreviewStage(vertex, [], []), new ShaderPreviewStage(fragment, [], []),
            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZTest = ShaderPreviewDepth.Off, ZWrite = false },
            [new PreviewVertexAttribute("POSITION", 0, 0, 2)], 8, ColorTargetCount: 3,
            ColorTargetFormats: [Color.Format, Color.Format, Color.Format],
            NativeVertex: new(PreviewShaderIrFormat.GlslCore, vertex),
            NativeFragment: new(PreviewShaderIrFormat.GlslCore, fragment));
    }
}
