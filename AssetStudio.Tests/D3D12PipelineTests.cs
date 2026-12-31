using System;
using System.Buffers.Binary;
using System.IO;
using System.Linq;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using Xunit;
using Xunit.Abstractions;
using Device = AssetStudio.Avalonia.Services.D3D12PreviewDevice;
using Kind = AssetStudio.Avalonia.Services.D3D12PreviewDevice.RangeKind;

namespace AssetStudio.Tests;

[Collection("ProjectCloseMemoryRelease")]
public sealed class D3D12PipelineTests(ITestOutputHelper output)
{
    [Fact]
    public void LibraryKeysSeparateDevicesDriversAndSoftware()
    {
        var original = Device.LibraryIdentity(42, "1.2.3.4", false, 0x68, 2);
        Assert.Equal(original, Device.LibraryIdentity(42, "1.2.3.4", false, 0x68, 2));
        Assert.NotEqual(original, Device.LibraryIdentity(43, "1.2.3.4", false, 0x68, 2));
        Assert.NotEqual(original, Device.LibraryIdentity(42, "1.2.3.5", false, 0x68, 2));
        Assert.NotEqual(original, Device.LibraryIdentity(42, "1.2.3.4", true, 0x68, 2));
    }

    [Theory]
    [MemberData(nameof(D3D12TestExecutors.Executors), MemberType = typeof(D3D12TestExecutors))]
    public void PipelineLibraryReopensGraphicsAndComputeAfterGcAndRejectsConcurrentWriters(bool software)
    {
        if (!OperatingSystem.IsWindows() || !Environment.Is64BitProcess)
        {
            Assert.Throws<PlatformNotSupportedException>(() => new Device(forceSoftware: software));
            output.WriteLine("The platform rejected native Direct3D 12. No driver library was exercised.");
        }
        else
        {
            using var route = GraphicsRouting.Push(new GraphicsRoute(ShaderPreviewBackendKind.Direct3D12,
                ShaderTranslationPolicy.Compatibility, RequestedBackend: ShaderPreviewBackendKind.Direct3D12));
            var directory = Directory.CreateTempSubdirectory("assetstudio-d3d12-pso-");
            try
            {
                using var probe = new Device(forceSoftware: software);
                Assert.Equal(software, probe.IsSoftware);
                Assert.Equal(ShaderPreviewBackendKind.Direct3D12, probe.BackendKind);
                output.WriteLine($"{probe.Diagnostics}, software={software}, library={probe.SupportsPipelineLibrary}");
                if (!probe.SupportsPipelineLibrary)
                {
                    Assert.Throws<NotSupportedException>(() => probe.OpenPipelineLibrary(directory.FullName));
                    Assert.Empty(directory.GetFiles());
                    output.WriteLine("D3D12_SHADER_CACHE_SUPPORT_LIBRARY absent. Verified explicit rejection.");
                }
                else
                {
                    var cs = D3D11SourceCompiler.Compile("""
                        RWStructuredBuffer<uint> results : register(u0);
                        [numthreads(1,1,1)] void main(uint3 id : SV_DispatchThreadID) {
                            results[id.x] = id.x * 17u + 19u;
                        }
                        """, "cs_5_0");
                    var vs = D3D11SourceCompiler.Compile("""
                        float4 main(uint id : SV_VertexID) : SV_Position {
                            return float4(id == 1 ? 3 : -1, id == 2 ? 3 : -1, 0, 1);
                        }
                        """, "vs_5_0");
                    var ps = D3D11SourceCompiler.Compile("float4 main() : SV_Target { return float4(1,0,1,1); }", "ps_5_0");
                    string blocked = Path.Combine(directory.FullName, "file");
                    File.WriteAllBytes(blocked, [1]);
                    Assert.ThrowsAny<IOException>(() => probe.OpenPipelineLibrary(blocked));
                    Exercise(expectedHits: 0, damaged: false);
                    Exercise(expectedHits: 2, damaged: false);
                    string saved = Assert.Single(directory.GetFiles("*.pso")).FullName;
                    using (var file = File.OpenWrite(saved)) file.SetLength(13);
                    Exercise(expectedHits: 0, damaged: true);
                    Exercise(expectedHits: 2, damaged: false);
                    Assert.Empty(directory.GetFiles("*.tmp"));

                    void Exercise(int expectedHits, bool damaged)
                    {
                        using var device = new Device(probe.AdapterLuid, software);
                        Assert.Equal(probe.AdapterLuid, device.AdapterLuid);
                        Assert.Equal(software, device.IsSoftware);
                        device.OpenPipelineLibrary(directory.FullName);
                        Assert.Equal(damaged, device.PipelineLibraryDiagnostic != null);
                        Assert.ThrowsAny<IOException>(() => probe.OpenPipelineLibrary(directory.FullName));
                        GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: true, compacting: true);
                        var pipeline = device.CreateComputePipeline(new(SceneRendererBuiltinShaders.CreateComputeKernel("Cache", cs, 1)));
                        var buffer = device.CreateComputeBuffer(2, 4);
                        device.BindComputePipeline(pipeline);
                        device.SetComputeOutput(0, buffer);
                        device.Dispatch(2, 1, 1);
                        byte[] result = device.ReadComputeBuffer(buffer);
                        Assert.Equal(19u, BitConverter.ToUInt32(result, 0));
                        Assert.Equal(36u, BitConverter.ToUInt32(result, 4));
                        device.ClearBindings();
                        device.DestroyComputePipeline(pipeline);
                        device.DestroyComputeBuffer(buffer);
                        var graphics = device.CreateGraphicsPipeline(new(new(vs, [], []), new(ps, [], []),
                            new ShaderPreviewState { Cull = ShaderPreviewCull.Off, ZWrite = false, ZTest = ShaderPreviewDepth.Off },
                            [], 0));
                        var color = device.CreateTexture(new(3, 5, PreviewTextureFormat.Rgba8Unorm, PreviewTextureUsage.RenderTarget));
                        device.SetRenderPass(new(color, default, graphics, 0, 0, 3, 5));
                        device.DrawVertices(3);
                        var pixels = device.ReadPixels(color, 3, 5, PreviewTextureFormat.Rgba8Unorm);
                        for (int i = 0; i < pixels.Length; i += 4) Assert.Equal(0xffff00ffu, BitConverter.ToUInt32(pixels, i));
                        device.DestroyGraphicsPipeline(graphics);
                        device.DestroyTexture(color);
                        device.ValidateMessages();
                        Assert.Equal(expectedHits, device.PipelineLibraryHits);
                        Assert.Equal(2 - expectedHits, device.PipelineCreations);
                        Assert.True(device.PipelineLibraryMilliseconds > 0);
                        Assert.Equal(expectedHits != 2, device.PipelineCreationMilliseconds > 0);
                        output.WriteLine($"library hits={device.PipelineLibraryHits}, created={device.PipelineCreations}, damaged={damaged}");
                    }
                }
            }
            finally { directory.Delete(recursive: true); }
        }
    }

    [Fact]
    public void NativePipelineDescriptionsMatchTheWindowsX64Abi()
    {
        var abi = Device.PipelineAbi();
        Assert.Equal((656, 56, 32, 40, 32, 40, 40, 52), abi);
    }

    [Fact]
    public void SkyBackdropWritesEveryComponentReadByThePixelShader()
    {
        var shader = ShaderPreviewRenderer.SceneRenderer.BuildSkyBackdropDxbc();
        var vertex = DxbcParser.Parse(shader.Vertex);
        var pixel = DxbcParser.Parse(shader.Pixel);
        Assert.Equal(2, vertex.Outputs.Count);
        Assert.Equal(2, pixel.Inputs.Count);
        foreach (var input in pixel.Inputs)
        {
            var link = Assert.Single(vertex.Outputs, o => o.Register == input.Register);
            Assert.Equal(link.SemanticName, input.SemanticName);
            Assert.Equal(link.SemanticIndex, input.SemanticIndex);
            Assert.Equal(0, input.ReadWriteMask & (~link.Mask | link.ReadWriteMask));
            Assert.Equal(0, link.ReadWriteMask);
        }
        Assert.Equal(3, Assert.Single(pixel.Inputs, i => i.SemanticName == "TEXCOORD").ReadWriteMask);
        Assert.Equal(0, Assert.Single(pixel.Outputs).ReadWriteMask);
    }

    [Fact]
    public void StrippedStagesUseProgramDeclarationsAndPreserveOriginalBytes()
    {
        var code = SceneRendererBuiltinShaders.ShadowCasterAlphaClipPs;
        var before = ShaderContentDigest.Compute(code);
        var bindings = Device.ReflectBindings(code, ShaderPreviewProgramKind.Pixel);
        Assert.Equal(new[] { Kind.Srv, Kind.Cbv, Kind.Sampler }, bindings.Select(r => r.Kind));
        Assert.All(bindings, r =>
        {
            Assert.Equal(ShaderPreviewProgramKind.Pixel, r.Stage);
            Assert.Equal(0, r.Register);
            Assert.Equal(0, r.Space);
            Assert.Equal(1, r.Count);
        });
        Assert.Equal(DxbcResourceDimension.Texture2D, bindings[0].Dimension);
        Assert.Equal(before, ShaderContentDigest.Compute(code));
        Assert.Empty(Device.ReflectBindings(SceneRendererBuiltinShaders.FullscreenVs, ShaderPreviewProgramKind.Vertex));
    }

    [Fact]
    public void PipelineLayoutPreservesSparseRegistersAndStructuredStrides()
    {
        var bindings = Device.ReflectBindings(SceneRendererBuiltinShaders.FallbackPbrPs, ShaderPreviewProgramKind.Pixel);
        var srv = Assert.Single(bindings, r => r.Kind == Kind.Srv && r.Register == 41);
        Assert.Equal(DxbcResourceDimension.StructuredBuffer, srv.Dimension);
        Assert.Equal(80, srv.Stride);
        Assert.Contains(bindings, r => r.Kind == Kind.Sampler && r.Register == 1 && r.Comparison);
        Assert.DoesNotContain(bindings, r => r.Kind == Kind.Srv && r.Register == 37);
        Assert.Contains(bindings, r => r.Kind == Kind.Srv && r.Register == 43 && r.Dimension == DxbcResourceDimension.TextureCube);
    }

    [Fact]
    public void UniformRegisterNumbersInDifferentSpacesRemainDistinct()
    {
        var code = SamplerDeclarations(3, 7, 3, 8);
        var bindings = Device.ReflectBindings(code, ShaderPreviewProgramKind.Pixel);
        Assert.Equal(2, bindings.Length);
        Assert.Equal(7 << 16 | 3, bindings[0].Slot);
        Assert.Equal(8 << 16 | 3, bindings[1].Slot);
        Assert.Equal(2, bindings[0].Count);
        Assert.Throws<InvalidDataException>(() =>
            Device.ReflectBindings(SamplerDeclarations(3, 7, 4, 7), ShaderPreviewProgramKind.Pixel));
    }

    private static byte[] SamplerDeclarations(uint first, uint a, uint second, uint b)
    {
        uint[] program =
        [
            0x51, 14,
            (6u << 24) | DxbcOpcode.DclSampler, 0x306000, 0, first, first + 1, a,
            (6u << 24) | DxbcOpcode.DclSampler, 0x306000, 1, second, second + 1, b
        ];
        byte[] bytes = new byte[44 + program.Length * 4];
        "DXBC"u8.CopyTo(bytes);
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(24), bytes.Length);
        bytes[28] = 1;
        bytes[32] = 36;
        "SHEX"u8.CopyTo(bytes.AsSpan(36));
        BinaryPrimitives.WriteInt32LittleEndian(bytes.AsSpan(40), program.Length * 4);
        for (int i = 0; i < program.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(bytes.AsSpan(44 + 4 * i), program[i]);
        return bytes;
    }

    [Fact]
    public void InvalidStageOffsetsAndWorkgroupFailBeforeNativeCalls()
    {
        var code = SceneRendererBuiltinShaders.HiZBuildCs;
        var kernel = SceneRendererBuiltinShaders.CreateComputeKernel("Depth", code, 8, 8, 1);
        var ranges = Device.ReflectBindings(code, ShaderPreviewProgramKind.Compute, kernel);
        Assert.Contains(ranges, r => r.Kind == Kind.Uav && r.Register == 0);
        Assert.Throws<InvalidDataException>(() =>
            Device.ReflectBindings(code, ShaderPreviewProgramKind.Compute, kernel with { ThreadsY = 4 }));
        Assert.Throws<InvalidDataException>(() => Device.ReflectBindings(code, ShaderPreviewProgramKind.Vertex));
        var malformed = (byte[])code.Clone();
        BinaryPrimitives.WriteUInt32LittleEndian(malformed.AsSpan(32), uint.MaxValue);
        Assert.Throws<InvalidDataException>(() => Device.ReflectBindings(malformed, ShaderPreviewProgramKind.Compute));
        Assert.Throws<InvalidDataException>(() => Device.ReflectBindings(code[..^1], ShaderPreviewProgramKind.Compute));
    }

    [Fact]
    public void PipelineIdentityDependsOnActiveStateAndExactAttachmentIndices()
    {
        var desc = new PreviewGraphicsPipelineDesc(
            SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.FullscreenVs),
            SceneRendererBuiltinShaders.CreateStage(SceneRendererBuiltinShaders.BuiltinGammaMergePs),
            new ShaderPreviewState(), [], 0);
        var targets = new Device.AttachmentKey(28UL | 10UL << 16, 3, 40, 1, 3);
        var signature = ShaderContentDigest.Compute("layout"u8);
        var key = Device.GraphicsKey(desc, signature, targets);
        Assert.Equal(key, Device.GraphicsKey(desc with { State = desc.State with { Source = ShaderPreviewBlend.SrcAlpha } },
            signature, targets));
        Assert.NotEqual(key, Device.GraphicsKey(desc with { State = desc.State with { Blend = true } }, signature, targets));
        Assert.NotEqual(key, Device.GraphicsKey(desc, signature, targets with { Colors = 28UL | 10UL << 8 }));
        Assert.NotEqual(key, Device.GraphicsKey(desc, signature, targets with { Samples = 4 }));
        Assert.NotEqual(key, Device.GraphicsKey(desc, signature, targets with { Depth = 45 }));
        Assert.NotEqual(key, Device.GraphicsKey(desc, default, targets));
        Assert.NotEqual(key, Device.GraphicsKey(desc with { FrontCounterClockwise = false }, signature, targets));
        Assert.Equal(28, targets.Format(0));
        Assert.Equal(0, targets.Format(1));
        Assert.Equal(10, targets.Format(2));
    }

    [Fact]
    public void ConstantViewsRespectLogicalRangesAndPhysicalPadding()
    {
        Assert.Equal(256u, Device.ValidateConstantRange(272, 256, 16));
        Assert.Equal(512u, Device.ValidateConstantRange(513, 256, 257));
        Assert.Equal(65536u, Device.ValidateConstantRange(65536, 0, 65536));
        Assert.Throws<ArgumentOutOfRangeException>(() => Device.ValidateConstantRange(272, 256, 17));
        Assert.Throws<ArgumentOutOfRangeException>(() => Device.ValidateConstantRange(256, 16, 16));
        Assert.Throws<ArgumentOutOfRangeException>(() => Device.ValidateConstantRange(65537, 0, 65537));
    }
}
