using System;
using AssetStudio.Avalonia.Services;
using AssetStudio.Shaders.SpirV;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class EmissionSemanticsTests
{
    [Fact]
    public void ShaderModelFiveDoesNotDispatchAnUnreachableSelectionMerge()
    {
        var query = SpirvProgram.Read(ShaderSamples.EarlyReturns()).Value.Select(null, null).Value;
        var shader = Generate(query, ShaderTarget.Hlsl);
        Assert.DoesNotContain("while (", shader.Text, StringComparison.Ordinal);
        Assert.Equal(3, shader.Text.Split("return shaderOut;", StringSplitOptions.None).Length);
    }

    private static SampleWords Start(uint bound)
    {
        var w = new SampleWords(bound);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        return w;
    }

    private static ShaderQuery Select(SampleWords w)
    {
        var module = SpirvProgram.Read(w.Bytes());
        Assert.True(module.IsSuccess, module.Error?.Message);
        var query = module.Value.Select(null, null);
        Assert.True(query.IsSuccess, query.Error?.Message);
        return query.Value;
    }

    private static void Reject(ShaderQuery query, ShaderTarget target, int opcode)
    {
        var result = query.Emit(target);
        Assert.False(result.IsSuccess);
        Assert.Equal(ShaderStatus.Unsupported, result.Error!.Status);
        Assert.Equal(opcode, result.Error.Opcode);
        Assert.Equal(target, result.Error.Target);
        Assert.NotNull(result.Error.Word);
    }

    private static GeneratedShader Generate(ShaderQuery query, ShaderTarget target)
    {
        var result = query.Emit(target);
        Assert.True(result.IsSuccess, result.Error?.Message);
        return result.Value;
    }

    internal static byte[] ConstantLookup(bool precise)
    {
        var w = Start(17);
        w.Entry(4, 13, "lookup", 6);
        w.Op(16, 13, 7);
        w.Op(71, 6, 30, 0);
        if (precise)
            w.Op(71, 16, 42);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(22, 3, 32);
        w.Op(21, 4, 32, 0);
        w.Op(32, 5, 3, 3);
        w.Op(59, 5, 6, 3);
        w.Op(43, 4, 7, 2);
        w.Op(28, 8, 3, 7);
        w.Op(43, 3, 9, 0x3e800000);
        w.Op(43, 3, 10, 0x3f000000);
        w.Op(44, 8, 11, 9, 10);
        w.Op(54, 1, 13, 0, 2);
        w.Op(248, 14);
        w.Op(81, 3, 15, 11, 1);
        w.Op(133, 3, 16, 15, 9);
        w.Op(62, 6, 16);
        w.Op(253);
        w.Op(56);
        return w.Bytes();
    }

    [Fact]
    public void ConstantArrayAndNoContractionArePreservedOrExplicitlyRejected()
    {
        var ordinary = SpirvProgram.Read(ConstantLookup(false)).Value.Select(null, null).Value;
        var precise = SpirvProgram.Read(ConstantLookup(true)).Value.Select(null, null).Value;
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            var text = Generate(ordinary, target).Text;
            Assert.Contains("elements11[1]", text, StringComparison.Ordinal);
            if (target is ShaderTarget.GlslEs or ShaderTarget.Msl)
                Reject(precise, target, 133);
            else
                Assert.Contains("precise float v16", Generate(precise, target).Text, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void AtomicSubtractionOfNegativeOneKeepsUnaryOperatorsSeparate()
    {
        var w = Start(13);
        w.Entry(5, 10, "atomic");
        w.Op(16, 10, 17, 1, 1, 1);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(21, 3, 32, 1);
        w.Op(32, 4, 4, 3);
        w.Op(59, 4, 5, 4);
        w.Op(43, 3, 6, 2);
        w.Op(43, 3, 7, 0);
        w.Op(43, 3, 8, uint.MaxValue);
        w.Op(54, 1, 10, 0, 2);
        w.Op(248, 11);
        w.Op(235, 3, 12, 5, 6, 7, 8);
        w.Op(253);
        w.Op(56);
        var query = Select(w);
        foreach (var target in new[] { ShaderTarget.Glsl, ShaderTarget.GlslEs, ShaderTarget.Hlsl })
            Assert.Contains("-(-1)", Generate(query, target).Text, StringComparison.Ordinal);
        Reject(query, ShaderTarget.Msl, 235);
    }

    [Fact]
    public void NumericMinMaxAndClampPreferNumbersForEachNaNOperand()
    {
        var query = NumericRange();
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            var text = Generate(query, target).Text;
            Assert.Contains("0x7fffffffu) > 0x7f800000u", text, StringComparison.Ordinal);
            Assert.Contains("isNanBits(a) ? b : isNanBits(b) ? a : min(a, b)", text, StringComparison.Ordinal);
            Assert.Contains("isNanBits(a) ? b : isNanBits(b) ? a : max(a, b)", text, StringComparison.Ordinal);
            Assert.Contains("numberMin(numberMax(", text, StringComparison.Ordinal);
            Assert.Contains("[3]", text, StringComparison.Ordinal);
        }
    }

    [Fact]
    [Trait("Category", "Direct3D11")]
    public void ShaderModelFivePreservesNumericLanesAndBothNaNResult()
    {
        var shader = Generate(NumericRange(), ShaderTarget.Hlsl);
        if (OperatingSystem.IsWindows())
        {
            var position = SpirvProgram.Read(ShaderSamples.Position()).Value.Select(null, null).Value;
            var vertex = Generate(position, ShaderTarget.Hlsl);
            using var device = new D3D11PreviewDevice();
            using var context = device.EnterContextScope();
            var vs = new ShaderPreviewStage(FlowAndTextureTests.Compile(vertex.Text, vertex.Profile), [], []);
            var result = FlowAndTextureTests.Draw(device, vs, FlowAndTextureTests.Compile(shader.Text, shader.Profile), []);
            Assert.Equal(0.75f, result[0]);
            Assert.Equal(0.25f, result[1]);
            Assert.Equal(0.25f, result[2]);
            Assert.True(float.IsNaN(result[3]));
        }
        else
            Assert.Throws<PlatformNotSupportedException>(() => FlowAndTextureTests.Compile(shader.Text, shader.Profile));
    }

    private static ShaderQuery NumericRange()
    {
        var w = new SampleWords(24);
        w.Op(17, 1);
        w.Op(11, 1, 0x4c534c47, 0x6474732e, 0x3035342e, 0);
        w.Op(14, 0, 1);
        w.Entry(4, 14, "numeric", 7);
        w.Op(16, 14, 7);
        w.Op(71, 7, 30, 0);
        w.Op(19, 2);
        w.Op(33, 3, 2);
        w.Op(22, 4, 32);
        w.Op(23, 5, 4, 4);
        w.Op(32, 6, 3, 5);
        w.Op(59, 6, 7, 3);
        w.Op(43, 4, 8, 0x7fc00001);
        w.Op(43, 4, 9, 0x3e800000);
        w.Op(43, 4, 10, 0x3f400000);
        w.Op(44, 5, 11, 8, 9, 8, 8);
        w.Op(44, 5, 12, 10, 8, 9, 8);
        w.Op(44, 5, 13, 10, 10, 10, 10);
        w.Op(54, 2, 14, 0, 3);
        w.Op(248, 15);
        w.Op(12, 5, 16, 1, 79, 11, 12);
        w.Op(12, 5, 17, 1, 80, 11, 12);
        w.Op(12, 5, 18, 1, 81, 11, 12, 13);
        w.Op(81, 4, 19, 16, 0);
        w.Op(81, 4, 20, 17, 1);
        w.Op(81, 4, 21, 18, 2);
        w.Op(81, 4, 22, 16, 3);
        w.Op(80, 5, 23, 19, 20, 21, 22);
        w.Op(62, 7, 23);
        w.Op(253);
        w.Op(56);
        return Select(w);
    }

    [Fact]
    [Trait("Category", "Direct3D11")]
    public void ShaderModelFiveKeepsOneDerivativeAndTerminatesEveryPathWithoutRedispatch()
    {
        var shader = Generate(Fragment(207, false), ShaderTarget.Hlsl);
        Assert.DoesNotContain("for (;;)", shader.Text, StringComparison.Ordinal);
        Assert.Equal(2, shader.Text.Split("ddx(", StringSplitOptions.None).Length);
        Assert.EndsWith("return shaderOut;\n}", shader.Text.Replace("\r", "", StringComparison.Ordinal).TrimEnd(), StringComparison.Ordinal);
        if (OperatingSystem.IsWindows())
            Assert.True(FlowAndTextureTests.Compile(shader.Text, shader.Profile).AsSpan().StartsWith("DXBC"u8));
        else
            Assert.Throws<PlatformNotSupportedException>(() => FlowAndTextureTests.Compile(shader.Text, shader.Profile));
    }

    [Fact]
    public void LowerLeftNeedsViewportHeightOnlyWhenFragmentPositionIsRead()
    {
        var lower = Coordinates(8, true);
        Assert.Contains("gl_FragCoord", Generate(lower, ShaderTarget.Glsl).Text, StringComparison.Ordinal);
        Assert.Contains("gl_FragCoord", Generate(lower, ShaderTarget.GlslEs).Text, StringComparison.Ordinal);
        foreach (var target in new[] { ShaderTarget.Hlsl, ShaderTarget.Msl })
        {
            Reject(lower, target, 59);
            Generate(Coordinates(7, true), target);
            Generate(Coordinates(8, false), target);
        }
    }

    private static ShaderQuery Coordinates(uint origin, bool read)
    {
        var w = Start(14);
        w.Entry(4, 9, "coordinates", 7, 8);
        w.Op(16, 9, origin);
        w.Op(71, 7, 11, 15);
        w.Op(71, 8, 30, 0);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(22, 3, 32);
        w.Op(23, 4, 3, 4);
        w.Op(32, 5, 1, 4);
        w.Op(32, 6, 3, 4);
        w.Op(59, 5, 7, 1);
        w.Op(59, 6, 8, 3);
        w.Op(43, 3, 12, 0);
        w.Op(44, 4, 13, 12, 12, 12, 12);
        w.Op(54, 1, 9, 0, 2);
        w.Op(248, 10);
        if (read) w.Op(61, 4, 11, 7);
        w.Op(62, 8, read ? 11u : 13u);
        w.Op(253);
        w.Op(56);
        return Select(w);
    }

    [Fact]
    public void DynamicDispatchRequiresConvergenceForImplicitSamplingAndDerivatives()
    {
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            Reject(Fragment(87, true, insideArm: true), target, 87);
            Reject(Fragment(207, true, insideArm: true), target, 207);
            Reject(Fragment(87, true, discardArm: true), target, 87);
            Reject(Fragment(207, true, discardArm: true), target, 207);
            Generate(Fragment(88, true), target);
            Generate(Fragment(207, false), target);
        }
    }

    [Fact]
    public void BothArmsReachTheSameSamplingDerivativeAndBarrierSites()
    {
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            foreach (var query in new[] { Fragment(87, true), Fragment(207, true), NestedBarrier(true) })
            {
                var source = Generate(query, target);
                Assert.DoesNotContain("activeBlock", source.Text, StringComparison.Ordinal);
                Assert.Contains("else", source.Text, StringComparison.Ordinal);
            }
        }
    }

    [Fact]
    public void ShaderModelFiveDiscardDoesNotReadAnUnwrittenColor()
    {
        var shader = Generate(Fragment(88, true, discardArm: true), ShaderTarget.Hlsl);
        Assert.Contains("discard;", shader.Text, StringComparison.Ordinal);
        Assert.Equal(2, shader.Text.Split("return shaderOut;", StringSplitOptions.None).Length);
        Assert.True(shader.Text.IndexOf("discard;", StringComparison.Ordinal) <
                    shader.Text.IndexOf("return shaderOut;", StringComparison.Ordinal));
    }

    [Fact]
    public void MetalFilteredArrayUsesNearestLayerWithinValidSliceRange()
    {
        // The third coordinate is 0.75. A two-layer texture must select slice 1,
        // while the same coordinate on a one-layer texture must select slice 0.
        var text = Generate(Fragment(87, false), ShaderTarget.Msl).Text;
        Assert.Contains("uint(clamp(floor(float3(0.0, 0.0, 0.75).z + 0.5f)", text, StringComparison.Ordinal);
        Assert.Contains("float(r11.get_array_size() - 1u)", text, StringComparison.Ordinal);
    }

    private static ShaderQuery Fragment(ushort operation, bool varying, bool insideArm = false, bool discardArm = false)
    {
        var w = Start(28);
        w.Entry(4, 18, "filtered", 13, 15);
        w.Op(16, 18, 7);
        w.Op(71, 11, 34, 0);
        w.Op(71, 11, 33, 0);
        w.Op(71, 13, 30, 0);
        w.Op(71, 15, 30, 0);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(22, 3, 32);
        w.Op(23, 4, 3, 3);
        w.Op(23, 5, 3, 4);
        w.Op(20, 6);
        w.Op(41, 6, 7);
        w.Op(25, 8, 3, 1, 0, 1, 0, 1, 0);
        w.Op(27, 9, 8);
        w.Op(32, 10, 0, 9);
        w.Op(59, 10, 11, 0);
        w.Op(32, 12, 1, 3);
        w.Op(59, 12, 13, 1);
        w.Op(32, 14, 3, 5);
        w.Op(59, 14, 15, 3);
        w.Op(43, 3, 16, 0);
        w.Op(43, 3, 17, 0x3f400000);
        w.Op(44, 4, 27, 16, 16, 17);
        w.Op(54, 1, 18, 0, 2);
        w.Op(248, 19);
        w.Op(61, 3, 20, 13);
        w.Op(186, 6, 21, 20, 16);
        w.Op(247, 23, 0);
        w.Op(250, varying ? 21u : 7u, 22, 23);
        w.Op(248, 22);
        if (!insideArm)
        {
            if (discardArm) w.Op(252);
            else w.Op(249, 23);
            w.Op(248, 23);
        }
        if (operation == 207)
        {
            w.Op(207, 3, 24, 20);
            w.Op(80, 5, 25, 24, 24, 24, 24);
        }
        else
        {
            w.Op(61, 9, 26, 11);
            if (operation == 87) w.Op(87, 5, 25, 26, 27);
            else w.Op(88, 5, 25, 26, 27, 2, 16);
        }
        w.Op(62, 15, 25);
        if (insideArm)
        {
            w.Op(249, 23);
            w.Op(248, 23);
        }
        w.Op(253);
        w.Op(56);
        return Select(w);
    }

    [Fact]
    public void NestedBarrierRetainsItsInstructionWhenCallerMayDiverge()
    {
        var varying = NestedBarrier(true, insideArm: true);
        var uniform = NestedBarrier(false);
        foreach (var target in Enum.GetValues<ShaderTarget>())
        {
            Reject(varying, target, 224);
            Generate(uniform, target);
        }
    }

    private static ShaderQuery NestedBarrier(bool varying, bool insideArm = false)
    {
        var w = Start(23);
        w.Entry(5, 10, "synchronize", 6);
        w.Op(16, 10, 17, 2, 1, 1);
        w.Op(71, 6, 11, 29);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(21, 3, 32, 0);
        w.Op(20, 4);
        w.Op(32, 5, 1, 3);
        w.Op(59, 5, 6, 1);
        w.Op(43, 3, 7, 2);
        w.Op(43, 3, 8, 0x108);
        w.Op(41, 4, 9);
        w.Op(43, 3, 22, 0);
        w.Op(54, 1, 10, 0, 2);
        w.Op(248, 11);
        w.Op(61, 3, 12, 6);
        w.Op(171, 4, 13, 12, 22);
        w.Op(247, 15, 0);
        w.Op(250, varying ? 13u : 9u, 14, 15);
        w.Op(248, 14);
        if (insideArm) w.Op(57, 1, 16, 17);
        w.Op(249, 15);
        w.Op(248, 15);
        if (!insideArm) w.Op(57, 1, 16, 17);
        w.Op(253);
        w.Op(56);
        w.Op(54, 1, 17, 0, 2);
        w.Op(248, 18);
        w.Op(57, 1, 19, 20);
        w.Op(253);
        w.Op(56);
        w.Op(54, 1, 20, 0, 2);
        w.Op(248, 21);
        w.Op(224, 7, 7, 8);
        w.Op(253);
        w.Op(56);
        return Select(w);
    }

    [Fact]
    public void PaddedMatrixArrayCannotUsePackedHlslStructuredElements()
    {
        var storage = MatrixArray(12);
        Reject(storage, ShaderTarget.Hlsl, 24);
        Generate(storage, ShaderTarget.Glsl);
        Generate(storage, ShaderTarget.Msl);
        var cbuffer = Generate(MatrixArray(2), ShaderTarget.Hlsl);
        Assert.Contains("row_major float3x3 r11_m0[2]", cbuffer.Text, StringComparison.Ordinal);
    }

    private static ShaderQuery MatrixArray(uint storage)
    {
        var w = Start(18);
        w.Entry(5, 14, "readMatrix");
        w.Op(16, 14, 17, 1, 1, 1);
        w.Op(71, 8, 6, 48);
        w.Op(71, 9, 2);
        w.Op(72, 9, 0, 35, 0);
        w.Op(72, 9, 0, 5);
        w.Op(72, 9, 0, 7, 16);
        w.Op(71, 11, 34, 0);
        w.Op(71, 11, 33, 0);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(22, 3, 32);
        w.Op(23, 4, 3, 3);
        w.Op(24, 5, 4, 3);
        w.Op(21, 6, 32, 0);
        w.Op(43, 6, 7, 2);
        w.Op(28, 8, 5, 7);
        w.Op(30, 9, 8);
        w.Op(32, 10, storage, 9);
        w.Op(59, 10, 11, storage);
        w.Op(32, 12, storage, 5);
        w.Op(43, 6, 13, 0);
        w.Op(54, 1, 14, 0, 2);
        w.Op(248, 15);
        w.Op(65, 12, 16, 11, 13, 13);
        w.Op(61, 5, 17, 16);
        w.Op(253);
        w.Op(56);
        return Select(w);
    }
}
