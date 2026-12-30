using System.Linq;
using AssetStudio.Shaders.SpirV;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class GlslLayoutTests
{
    internal static ShaderQuery Query(byte[] bytes) => SpirvProgram.Read(bytes).Value.Select(null, null).Value;

    [Fact]
    public void NaturalRuntimeArrayAtZeroNeedsNoExplicitOffset()
    {
        var kernel = Query(ShaderSamples.Kernel());
        var field = Assert.Single(Assert.Single(kernel.Interface.Resources).Layout!.Fields);
        Assert.Equal(0ul, field.Offset);
        Assert.Equal(4ul, field.ArrayStride);
        Assert.Null(field.Size);
        var desktop = kernel.Emit(ShaderTarget.Glsl).Value.Text;
        Assert.Contains("layout(std430, binding = 0) buffer Compute_Block10", desktop);
        Assert.Contains("    uint m0[];", desktop);
        Assert.DoesNotContain("layout(offset", desktop);
        Assert.Contains("    uint m0[];", kernel.Emit(ShaderTarget.GlslEs).Value.Text);
        Assert.Contains("RWStructuredBuffer<uint> r10 : register(u0)", kernel.Emit(ShaderTarget.Hlsl).Value.Text);
        Assert.Contains("device uint* r10 [[buffer(0)]]", kernel.Emit(ShaderTarget.Msl).Value.Text);
    }

    // SPIR-V 1.3, StorageBuffer. The uint header occupies bytes 0..3. The first
    // two-lane vector starts at 8 in std430, or at 16 when a gap is requested.
    internal static byte[] Tail(uint offset, bool matrix = false)
    {
        var w = new SampleWords(22);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(5, 16, "tail");
        w.Op(16, 16, 17, 1, 1, 1);
        w.Op(71, 7, 6, matrix ? 24u : 8u);
        w.Op(71, 8, 2);
        w.Op(72, 8, 0, 35, 0);
        w.Op(72, 8, 1, 35, offset);
        if (matrix)
        {
            w.Op(72, 8, 1, 4);
            w.Op(72, 8, 1, 7, 8);
        }
        w.Op(71, 10, 34, 0);
        w.Op(71, 10, 33, 0);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(21, 3, 32, 0);
        w.Op(22, 4, 32);
        w.Op(23, 5, 4, 3);
        if (matrix) w.Op(24, 6, 5, 2);
        else w.Op(23, 6, 3, 2);
        w.Op(29, 7, 6);
        w.Op(30, 8, 3, 7);
        w.Op(32, 9, 12, 8);
        w.Op(59, 9, 10, 12);
        w.Op(32, 11, 12, matrix ? 4u : 3u);
        w.Op(43, 3, 12, 0);
        w.Op(43, 3, 13, 1);
        w.Op(43, 4, 14, 0x3f800000);
        w.Op(54, 1, 16, 0, 2);
        w.Op(248, 17);
        if (matrix) w.Op(65, 11, 18, 10, 13, 12, 12, 12);
        else w.Op(65, 11, 18, 10, 13, 12, 12);
        w.Op(62, 18, matrix ? 14u : 13u);
        w.Op(253);
        w.Op(56);
        return w.Bytes();
    }

    [Fact]
    public void TailAlignmentUsesTheMemberTypeAndPreservesRequiredGaps()
    {
        var natural = Query(Tail(8));
        var fields = Assert.Single(natural.Interface.Resources).Layout!.Fields;
        Assert.Equal(8ul, fields[1].Offset);
        Assert.Equal(8ul, fields[1].ArrayStride);
        var gl = natural.Emit(ShaderTarget.Glsl).Value.Text;
        Assert.Contains("layout(offset = 0) uint m0;", gl);
        Assert.Contains("    uvec2 m1[];", gl);
        Assert.DoesNotContain("offset = 8", gl);
        Assert.Contains("    uvec2 m1[];", natural.Emit(ShaderTarget.GlslEs).Value.Text);

        var gap = Query(Tail(16));
        Assert.Contains("layout(offset = 16) uvec2 m1[];", gap.Emit(ShaderTarget.Glsl).Value.Text);
        foreach (var target in new[] { ShaderTarget.GlslEs, ShaderTarget.Hlsl, ShaderTarget.Msl })
            Assert.Equal(ShaderStatus.Unsupported, gap.Emit(target).Error!.Status);
    }

    [Fact]
    public void MatrixStrideAndRowOrientationSurviveTheTailOptimization()
    {
        var matrix = Query(Tail(8, matrix: true));
        var field = Assert.Single(matrix.Interface.Resources).Layout!.Fields[1];
        Assert.True(field.RowMajor);
        Assert.Equal(8ul, field.MatrixStride);
        Assert.Equal(24ul, field.ArrayStride);
        Assert.Contains("layout(row_major) mat2x3 m1[];", matrix.Emit(ShaderTarget.Glsl).Value.Text);
        Assert.Contains("layout(offset = 16, row_major) mat2x3 m1[];",
            Query(Tail(16, matrix: true)).Emit(ShaderTarget.Glsl).Value.Text);
        var array = SpirvProgram.Read(ShaderSamples.Specialized()).Value.Select("first", null).Value;
        Assert.Contains("layout(offset = 0) uint m0[4];", array.Emit(ShaderTarget.Glsl).Value.Text);
    }

    internal static byte[] UniformColor()
    {
        var w = new SampleWords(17);
        w.Op(17, 1);
        w.Op(14, 0, 1);
        w.Entry(4, 13, "paint", 12);
        w.Op(16, 13, 7);
        w.Op(71, 5, 2);
        w.Op(72, 5, 0, 35, 0);
        w.Op(71, 7, 34, 0);
        w.Op(71, 7, 33, 3);
        w.Op(71, 12, 30, 0);
        w.Op(19, 1);
        w.Op(33, 2, 1);
        w.Op(22, 3, 32);
        w.Op(23, 4, 3, 4);
        w.Op(30, 5, 4);
        w.Op(32, 6, 2, 5);
        w.Op(59, 6, 7, 2);
        w.Op(32, 8, 2, 4);
        w.Op(21, 9, 32, 0);
        w.Op(43, 9, 10, 0);
        w.Op(32, 11, 3, 4);
        w.Op(59, 11, 12, 3);
        w.Op(54, 1, 13, 0, 2);
        w.Op(248, 14);
        w.Op(65, 8, 15, 7, 10);
        w.Op(61, 4, 16, 15);
        w.Op(62, 12, 16);
        w.Op(253);
        w.Op(56);
        return w.Bytes();
    }

    [Fact]
    public void ConditionalLoopInEs300PreservesTheBackEdgeAndTheExit()
    {
        var query = Query(FlowAndTextureTests.SwapChannels());
        var code = query.EmitGlslEs(GlslEsProfile.Es300).Value.Text;
        Assert.DoesNotContain("switch (activeBlock)", code);
        Assert.Contains("if (v19)", code);
        Assert.Contains("break;", code);
        Assert.Contains("continue;", code);
        var first = code.IndexOf("edge16 = v17;", System.StringComparison.Ordinal);
        var second = code.IndexOf("edge17 = v16;", System.StringComparison.Ordinal);
        var write = code.LastIndexOf("v16 = edge16;", System.StringComparison.Ordinal);
        Assert.True(first >= 0 && second >= 0 && write > first && write > second);
    }

    [Fact]
    public void Es300UsesApiBindingsAndRejectsComputeWithoutChangingTheDefault()
    {
        var paint = Query(UniformColor());
        var block = paint.EmitGlslEs(GlslEsProfile.Es300).Value;
        Assert.StartsWith("#version 300 es", block.Text);
        Assert.Contains("layout(std140) uniform Fragment_Block7", block.Text);
        Assert.Equal(3u, Assert.Single(block.Bindings).Binding);
        var query = Query(FlowAndTextureTests.TwoFilters());
        var es = query.EmitGlslEs(GlslEsProfile.Es300).Value;
        Assert.Equal("GLSL ES 3.00", es.Profile);
        Assert.DoesNotContain("binding =", es.Text);
        Assert.Equal(new uint[] { 1, 2 }, es.Bindings.Where(b => b.PairedImageId == 13).Select(b => b.Slot));
        Assert.Contains("layout(binding = 1)", query.EmitGlslEs(GlslEsProfile.Es310).Value.Text);
        Assert.Equal(query.Emit(ShaderTarget.GlslEs).Value.Text, query.EmitGlslEs(GlslEsProfile.Es310).Value.Text);
        Assert.Equal(ShaderStatus.Unsupported, query.EmitGlslEs((GlslEsProfile)320).Error!.Status);
        var kernel = Query(ShaderSamples.Kernel());
        var error = kernel.EmitGlslEs(GlslEsProfile.Es300).Error!;
        Assert.Equal(ShaderStatus.Unsupported, error.Status);
        Assert.Equal(SpirvStage.Compute, error.Stage);
        Assert.StartsWith("#version 310 es", kernel.Emit(ShaderTarget.GlslEs).Value.Text);
    }
}
