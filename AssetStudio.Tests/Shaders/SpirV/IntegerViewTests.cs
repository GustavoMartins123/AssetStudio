using System;
using AssetStudio.Avalonia.Services;
using AssetStudio.Shaders.SpirV;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class IntegerViewTests
{
    // Small positive integer bit patterns represent subnormal single-precision
    // numbers. No floating point arithmetic occurs before the final conversion.
    internal static byte[] ReorderedBits(bool multipleStores)
    {
        var w = new SampleWords(33);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(4, 14, "reorder", 8);
        w.Op(16, 14, 7);
        w.Op(71, 8, 30, 0);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(21, 3, 32, 1);
        w.Op(22, 4, 32);
        w.Op(23, 5, 3, 4);
        w.Op(23, 6, 4, 4);
        w.Op(32, 7, 3, 6);
        w.Op(59, 7, 8, 3);
        w.Op(32, 9, 7, 6);
        w.Op(43, 4, 10, 3);
        w.Op(43, 4, 11, 16);
        w.Op(43, 4, 12, 1);
        w.Op(43, 4, 13, 4);
        w.Op(20, 29);
        w.Op(41, 29, 30);
        w.Op(54, 1, 14, 0, 2);
        w.Op(248, 15);
        w.Op(59, 9, 16, 7);
        w.Op(80, 6, 17, 10, 11, 12, 13);
        w.Op(83, 6, 18, 17);
        w.Op(79, 6, 19, 17, 18, 3, 6, 5, 0);
        w.Op(124, 5, 20, 19);
        w.Op(124, 6, 21, 20);
        w.Op(62, 16, 21);
        if (multipleStores)
        {
            w.Op(247, 23, 0);
            w.Op(250, 30, 31, 23);
            w.Op(248, 31);
            w.Op(62, 16, 17);
        }
        w.Op(249, 23);
        w.Op(248, 23);
        w.Op(61, 6, 24, 16);
        w.Op(79, 6, 25, 24, 24, 2, 0, 3, 1);
        w.Op(124, 5, 26, 25);
        w.Op(111, 6, 27, 26);
        w.Op(62, 8, 27);
        w.Op(253);
        w.Op(56);
        return w.Bytes();
    }

    private static ShaderResult<GeneratedShader> Pixel(bool multipleStores) =>
        SpirvProgram.Read(ReorderedBits(multipleStores)).Value.Select("reorder", SpirvStage.Fragment).Value
            .Emit(ShaderTarget.Hlsl);

    [Fact]
    public void IntegerBitsFollowOnlyAnUnambiguousStore()
    {
        var text = Pixel(false).Value.Text;
        Assert.Contains("v20 = asint(uint4(0x00000004u, 0x00000001u, 0x00000010u, 0x00000003u))", text, StringComparison.Ordinal);
        Assert.Contains("v26 = asint(uint4(asuint(v20[2]), asuint(v20[0]), asuint(v20[3]), asuint(v20[1])))", text, StringComparison.Ordinal);
        var ambiguous = Pixel(true);
        Assert.False(ambiguous.IsSuccess);
        Assert.Equal(ShaderStatus.Unsupported, ambiguous.Error!.Status);
        Assert.Equal(61, ambiguous.Error.Opcode);
    }

    [Fact]
    [Trait("Category", "Direct3D11")]
    public void ShaderModelFiveReadsExactIntegerBitsAcrossLocalStorage()
    {
        var pixel = Pixel(false).Value;
        if (OperatingSystem.IsWindows())
        {
            var vertex = SpirvProgram.Read(ShaderSamples.Position()).Value.Select(null, null).Value.Emit(ShaderTarget.Hlsl).Value;
            using var device = new D3D11PreviewDevice();
            using var context = device.EnterContextScope();
            var stage = new ShaderPreviewStage(FlowAndTextureTests.Compile(vertex.Text, vertex.Profile), [], []);
            var actual = FlowAndTextureTests.Draw(device, stage, FlowAndTextureTests.Compile(pixel.Text, pixel.Profile), []);
            Assert.Equal(new float[] { 16, 4, 3, 1 }, actual);
        }
        else
            Assert.Throws<PlatformNotSupportedException>(() => FlowAndTextureTests.Compile(pixel.Text, pixel.Profile));
    }
}
