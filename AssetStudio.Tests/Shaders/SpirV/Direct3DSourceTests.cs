using System;
using System.IO;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;
using AssetStudio.Avalonia.Services.Vulkan;
using AssetStudio.Shaders.SpirV;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class Direct3DSourceTests(ITestOutputHelper output)
{
    [Fact]
    [Trait("Category", "Direct3D11")]
    public void PixelPathPreservesOriginalDxbcAndFourExactChannels()
    {
        const string fragment = "float4 main() : SV_Target0 { return float4(0.25, 0.5, 0.75, 1); }";
        if (OperatingSystem.IsWindows())
        {
            var original = FlowAndTextureTests.Compile(fragment, "ps_5_0");
            var before = (byte[])original.Clone();
            var spv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(original), VulkanShaderTargetProfile.DefaultVulkan11);
            var rebuilt = Generate(spv, SpirvStage.Fragment);
            Assert.Equal("ps_5_0", rebuilt.Profile);
            Assert.Empty(rebuilt.Bindings);
            var second = FlowAndTextureTests.Compile(rebuilt.Text, rebuilt.Profile);
            var vertex = Generate(ShaderSamples.Position(), SpirvStage.Vertex);
            var position = new ShaderPreviewStage(FlowAndTextureTests.Compile(vertex.Text, vertex.Profile), [], []);
            using var device = new D3D11PreviewDevice();
            using var context = device.EnterContextScope();
            var direct = FlowAndTextureTests.Draw(device, position, original, []);
            var generated = FlowAndTextureTests.Draw(device, position, second, []);
            Assert.Equal(new float[] { 0.25f, 0.5f, 0.75f, 1f }, direct);
            Assert.Equal(direct, generated);
            Assert.Equal(before, original);
            output.WriteLine($"DXBC {original.Length} bytes, SPIR-V {spv.Length} bytes, recompiled DXBC {second.Length} bytes, matching D3D11 pixels.");
        }
        else
        {
            Assert.Throws<PlatformNotSupportedException>(() => FlowAndTextureTests.Compile(fragment, "ps_5_0"));
            output.WriteLine($"D3D11 execution unavailable on {Environment.OSVersion}.");
        }
    }

    [Fact]
    [Trait("Category", "Direct3D11")]
    public void ExistingDxilVertexSamplePreservesPositionAndCompilesToShaderModelFive()
    {
        var path = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "tools", "AssetStudio.Fuzzing",
            "Corpus", "dxil-sm6", "vs_6_0_sample_level.bin");
        var original = File.ReadAllBytes(path);
        var before = (byte[])original.Clone();
        var program = DxilProgramParser.Parse(original);
        Assert.Equal(DxilShaderKind.Vertex, program.Reflection.ShaderKind);
        var spv = DxilToSpirVTranslator.Translate(program, VulkanShaderTargetProfile.DefaultVulkan11);
        var generated = Generate(spv, SpirvStage.Vertex);
        Assert.Equal("vs_5_0", generated.Profile);
        Assert.Contains("SV_Position", generated.Text, StringComparison.Ordinal);
        Assert.Equal(before, original);
        if (OperatingSystem.IsWindows())
        {
            var binary = FlowAndTextureTests.Compile(generated.Text, generated.Profile);
            Assert.Equal(DxbcShaderStage.Vertex, DxbcParser.Parse(binary).Stage);
            output.WriteLine($"DXIL {original.Length} bytes, SPIR-V {spv.Length} bytes, compiled DXBC {binary.Length} bytes.");
        }
        else
        {
            Assert.Throws<PlatformNotSupportedException>(() => FlowAndTextureTests.Compile(generated.Text, generated.Profile));
            output.WriteLine($"DXIL to HLSL verified. D3DCompile unavailable on {Environment.OSVersion}.");
        }
    }

    private static GeneratedShader Generate(byte[] bytes, SpirvStage stage)
    {
        var module = SpirvProgram.Read(bytes);
        Assert.True(module.IsSuccess, module.Error?.ToString());
        var entry = module.Value.Select(null, stage);
        Assert.True(entry.IsSuccess, entry.Error?.ToString());
        var text = entry.Value.Emit(ShaderTarget.Hlsl);
        Assert.True(text.IsSuccess, text.Error?.ToString());
        return text.Value;
    }
}
