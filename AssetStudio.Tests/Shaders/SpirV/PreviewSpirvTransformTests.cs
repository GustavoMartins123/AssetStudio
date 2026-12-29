using System;
using System.Collections.Generic;
using NumericsVector4 = System.Numerics.Vector4;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Shaders.SpirV;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class PreviewSpirvTransformTests(ITestOutputHelper log)
{
    internal static byte[] Transform() => TransformMatrix(false);

    private static byte[] TransformMatrix(bool transpose)
    {
        var b = new SampleWords(31);
        b.Op(17, 1);
        b.Op(14, 0, 1);
        b.Entry(0, 23, "transform", 10, 11, 12, 13);
        b.Op(71, 10, 30, 0);
        b.Op(71, 11, 30, 4);
        b.Op(71, 12, 11, 0);
        b.Op(71, 13, 30, 1);
        b.Op(19, 1);
        b.Op(33, 2, 1);
        b.Op(22, 3, 32);
        b.Op(23, 4, 3, 2);
        b.Op(23, 5, 3, 4);
        b.Op(24, 6, 4, 2);
        b.Op(32, 7, 1, 4);
        b.Op(32, 8, 3, 5);
        b.Op(32, 9, 3, 4);
        b.Op(59, 7, 10, 1);
        b.Op(59, 7, 11, 1);
        b.Op(59, 8, 12, 3);
        b.Op(59, 9, 13, 3);
        b.Op(43, 3, 14, 0x40000000);
        b.Op(43, 3, 15, 0xbf800000);
        b.Op(43, 3, 16, 0x3f800000);
        b.Op(43, 3, 17, 0x40400000);
        b.Op(43, 3, 18, 0x3f000000);
        b.Op(44, 4, 19, 14, transpose ? 16u : 15u);
        b.Op(44, 4, 20, transpose ? 15u : 16u, 17);
        b.Op(44, 6, 21, 19, 20);
        b.Op(54, 1, 23, 0, 2);
        b.Op(248, 24);
        b.Op(61, 4, 25, 10);
        b.Op(145, 4, 26, 21, 25);
        b.Op(81, 3, 27, 26, 0);
        b.Op(81, 3, 28, 26, 1);
        b.Op(80, 5, 29, 27, 28, 18, 16);
        b.Op(62, 12, 29);
        b.Op(61, 4, 30, 11);
        b.Op(62, 13, 30);
        b.Op(253);
        b.Op(56);
        return b.Bytes();
    }

    internal static byte[] Tint()
    {
        var b = new SampleWords(24);
        b.Op(17, 1);
        b.Op(14, 0, 1);
        b.Entry(4, 17, "tint", 8, 9);
        b.Op(16, 17, 7);
        b.Op(71, 8, 30, 1);
        b.Op(71, 9, 30, 0);
        b.Op(71, 13, 34, 0);
        b.Op(71, 13, 33, 0);
        b.Op(19, 1);
        b.Op(33, 2, 1);
        b.Op(22, 3, 32);
        b.Op(23, 4, 3, 2);
        b.Op(23, 5, 3, 4);
        b.Op(32, 6, 1, 4);
        b.Op(32, 7, 3, 5);
        b.Op(59, 6, 8, 1);
        b.Op(59, 7, 9, 3);
        b.Op(25, 10, 3, 1, 0, 0, 0, 1, 0);
        b.Op(27, 11, 10);
        b.Op(32, 12, 0, 11);
        b.Op(59, 12, 13, 0);
        b.Op(43, 3, 14, 0x3f000000);
        b.Op(43, 3, 15, 0x3e800000);
        b.Op(43, 3, 16, 0x3f800000);
        b.Op(44, 5, 22, 14, 15, 16, 16);
        b.Op(54, 1, 17, 0, 2);
        b.Op(248, 18);
        b.Op(61, 4, 19, 8);
        b.Op(61, 11, 20, 13);
        b.Op(87, 5, 21, 20, 19);
        b.Op(133, 5, 23, 21, 22);
        b.Op(62, 9, 23);
        b.Op(253);
        b.Op(56);
        return b.Bytes();
    }

    [Fact]
    public void VertexMatrixAndTintedTextureEmitForAllTargets()
    {
        foreach (var source in new[] { Transform(), Tint() })
        {
            var query = SpirvProgram.Read(source).Value.Select(null, null).Value;
            foreach (var target in Enum.GetValues<ShaderTarget>())
            {
                var generated = query.Emit(target);
                Assert.True(generated.IsSuccess, generated.Error?.Message);
                Assert.Contains(target == ShaderTarget.Hlsl && query.Entry.Name == "transform" ? "mul(" : "*", generated.Value.Text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    [Trait("Category", "Graphics")]
    public void AsymmetricTransformAndTintMatchEveryQuadrant()
    {
        var vs = new ShaderPreviewStage(Transform(), [], [])
        {
            EntryPoint = "transform", VertexChannels = new Dictionary<int, int> { [0] = 0, [4] = 4 }
        };
        var ps = new ShaderPreviewStage(Tint(), [], [new("palette", 0, 0, ShaderPreviewTextureDimension.Texture2D)]) { EntryPoint = "tint" };
        var attributes = ShaderPreviewRenderer.ExtractVertexAttributes(vs, false, false);
        attributes[1] = attributes[1] with { ByteOffset = 8 };
        using var device = new OpenGlPreviewDevice(null, false, null, enableProgramBinaryDiskCache: false) { TranslateSpirv = true };
        using var scope = device.EnterContextScope();
        log.WriteLine($"{device.ContextCapabilities.Renderer}, {device.ContextCapabilities.VersionString}, software={device.Capabilities.IsSoftwareRenderer}");
        var state = new ShaderPreviewState { ZWrite = false, ZTest = ShaderPreviewDepth.Off, Cull = ShaderPreviewCull.Off };
        var desc = new PreviewGraphicsPipelineDesc(vs, ps, state, attributes, 16);
        var swapped = ps with { Textures = [ps.Textures[0] with { Slot = 1 }] };
        Assert.Throws<System.IO.InvalidDataException>(() => device.CreateGraphicsPipeline(desc with { Fragment = swapped }));
        var output = device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba32Float,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        byte[] palette = [255, 0, 0, 255, 0, 255, 0, 255, 0, 0, 255, 255, 255, 255, 255, 255];
        var input = device.CreateTexture(new PreviewTextureDesc(2, 2, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.ShaderResource), palette, [new PreviewTextureSubresource(0, 16, 8, 16)]);
        var sampler = device.CreateSampler(new PreviewSamplerDesc(0, 1));
        // The inverse of (2x+y, 3y-x) applied to the four clip-space corners.
        NumericsVector4[] mesh = [new(-2f / 7, -3f / 7, 0, 0), new(4f / 7, -1f / 7, 1, 0),
                           new(2f / 7, 3f / 7, 1, 1), new(-4f / 7, 1f / 7, 0, 1)];
        var ib = device.CreateBuffer<uint>([0, 1, 2, 0, 2, 3], PreviewBufferKind.Index);
        NumericsVector4[] Draw(ShaderPreviewStage vertex, NumericsVector4[] geometry)
        {
            var pipeline = device.CreateGraphicsPipeline(desc with { Vertex = vertex });
            var vb = device.CreateBuffer<NumericsVector4>(geometry, PreviewBufferKind.Vertex);
            device.ClearColor(output, NumericsVector4.Zero);
            device.SetRenderPass(new PreviewRenderPassDesc(output, default, pipeline, 0, 0, 2, 2));
            device.SetGeometry(vb, ib, 16, PreviewPrimitiveTopology.TriangleList);
            device.SetTexture(ShaderPreviewProgramKind.Pixel, 0, input);
            device.SetSampler(ShaderPreviewProgramKind.Pixel, 0, sampler);
            device.DrawIndexed(6);
            return MemoryMarshal.Cast<byte, NumericsVector4>(device.ReadPixels(output, 2, 2, PreviewTextureFormat.Rgba32Float).AsSpan()).ToArray();
        }
        NumericsVector4[] expected = [new(0.5f, 0, 0, 1), new(0, 0.25f, 0, 1), new(0, 0, 1, 1), new(0.5f, 0.25f, 1, 1)];
        Assert.Equal(expected, Draw(vs, mesh));
        Assert.NotEqual(expected, Draw(vs with { Bytecode = TransformMatrix(true) }, mesh));
        var flipped = Array.ConvertAll(mesh, point => new NumericsVector4(point.X, point.Y, point.Z, 1 - point.W));
        Assert.Equal(new[] { expected[2], expected[3], expected[0], expected[1] }, Draw(vs, flipped));
        Assert.Equal(expected, Draw(vs, mesh));
    }
}
