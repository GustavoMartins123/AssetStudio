#nullable enable
using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using AssetStudio;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Pipelines;
using AssetStudio.Avalonia.Services.Vulkan;
using K4os.Compression.LZ4;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests;

public sealed class DxbcTranspilerTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;
    [Fact]
    public void DxbcServices_HaveZeroAvaloniaImports()
    {
        var repoRoot = SyntheticSerializedFile.LocateRepositoryRoot();
        var dxbcDir = Path.Combine(repoRoot, "AssetStudio.Avalonia", "Services", "Dxbc");
        var files = Directory.GetFiles(dxbcDir, "*.cs");
        Assert.NotEmpty(files);
        foreach (var file in files)
        {
            var src = File.ReadAllText(file);
            Assert.DoesNotContain("using Avalonia", src, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void RealUnity7Fixture_AllShaderPreviewPasses_ParseTranslateAndCompileOnGl430AndGl410()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));

        var shaders = manager.ProjectIndex.GetHandles()
            .Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .ToArray();
        Assert.True(shaders.Length >= 2, $"Expected at least 2 shaders in Unity 7 fixture, found {shaders.Length}.");

        using var glCompiler = LinuxEglGlslVerifier.TryCreate();

        int translatedPasses = 0;
        foreach (var shader in shaders)
        {
            var scene = ShaderPreviewService.Prepare(
                shader,
                null,
                (_, _) => throw new InvalidDataException(),
                manager.ResolveHandle,
                default);

            foreach (var draw in scene.Operations.OfType<ShaderPreviewDraw>())
            {
                var vs = DxbcParser.Parse(draw.Pass.Vertex.Bytecode);
                var ps = DxbcParser.Parse(draw.Pass.Fragment.Bytecode);
                Assert.Equal(DxbcShaderStage.Vertex, vs.Stage);
                Assert.Equal(DxbcShaderStage.Pixel, ps.Stage);
                Assert.NotEmpty(vs.Instructions);
                Assert.NotEmpty(ps.Instructions);

                foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
                {
                    var program = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
                        draw.Pass.Vertex.Bytecode,
                        draw.Pass.Fragment.Bytecode,
                        profile,
                        GeometryBytecode: draw.Pass.Geometry?.Bytecode,
                        HullBytecode: draw.Pass.Hull?.Bytecode,
                        DomainBytecode: draw.Pass.Domain?.Bytecode));

                    Assert.StartsWith($"#version {profile.GlslVersion} core", program.Vertex.GlslSource, StringComparison.Ordinal);
                    Assert.NotNull(program.Fragment);
                    Assert.StartsWith($"#version {profile.GlslVersion} core", program.Fragment!.GlslSource, StringComparison.Ordinal);
                    Assert.Contains("dxbc_pos.y = -dxbc_pos.y;", program.Vertex.GlslSource, StringComparison.Ordinal);
                    if (!profile.UseClipControlZeroToOne)
                    {
                        Assert.Contains("dxbc_pos.z = dxbc_pos.z * 2.0 - dxbc_pos.w;", program.Vertex.GlslSource, StringComparison.Ordinal);
                    }

                    glCompiler?.AssertGraphicsProgramCompilesAndLinks(program, $"{shader.m_Name}/{draw.Pass.PassName} (GLSL {profile.GlslVersion})");
                }

                translatedPasses++;
            }
        }

        Assert.True(translatedPasses >= 2, $"Expected at least 2 real shader passes translated, got {translatedPasses}.");
    }

    [Fact]
    public void RealUnity7Fixture_FontMaterial_GuiTextShader_ParsesTranslatesAndCompiles()
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture"));

        var handles = manager.ProjectIndex.GetHandles().ToArray();
        var fontMat = Assert.IsType<Material>(manager.ResolveHandle(Assert.Single(handles, h => h.Name == "Font Material")));
        if (fontMat.m_Shader.IsNull)
        {
            return;
        }

        var shaderHandle = handles.FirstOrDefault(h => h.PathID == fontMat.m_Shader.m_PathID && h.Type == ClassIDType.Shader);
        if (shaderHandle == null)
        {
            return;
        }

        var shader = Assert.IsType<Shader>(manager.ResolveHandle(shaderHandle));
        var scene = ShaderPreviewService.Prepare(shader, fontMat, (_, _) => throw new InvalidDataException(), manager.ResolveHandle, default);
        using var glCompiler = LinuxEglGlslVerifier.TryCreate();

        foreach (var draw in scene.Operations.OfType<ShaderPreviewDraw>())
        {
            foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
            {
                var translated = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
                    draw.Pass.Vertex.Bytecode,
                    draw.Pass.Fragment.Bytecode,
                    profile));
                Assert.NotEmpty(translated.CombinedSamplers);
                glCompiler?.AssertGraphicsProgramCompilesAndLinks(translated, $"FontMaterial ({profile.GlslVersion})");
            }
        }
    }

    [Theory]
    [InlineData("7000.0.0a22/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.5/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.3/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("6000.0/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("2022.3/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("2021.3/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("2020.3/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("2019.4/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("2018.4/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("2017.4/fixture/StandaloneWindows64/lz4/fixture")]
    [InlineData("5.6/fixture/StandaloneWindows64/lz4/fixture")]
    public void RealUnityCorpusFixtures_EveryEmbeddedDxbcSubProgram_ParsesAndTranslatesWithoutUnknownOpcodes(string relativeFixture)
    {
        using var manager = new AssetsManager { LazyLoading = true };
        manager.LoadFiles(UnityFixtureCorpus.File(relativeFixture));

        var shaders = manager.ProjectIndex.GetHandles()
            .Where(h => h.Type == ClassIDType.Shader)
            .Select(h => Assert.IsType<Shader>(manager.ResolveHandle(h)))
            .ToArray();

        using var glCompiler = LinuxEglGlslVerifier.TryCreate();
        int dxbcCount = 0;
        var uniqueOpcodes = new HashSet<uint>();

        foreach (var shader in shaders)
        {
            foreach (var dxbc in ExtractAllD3D11SubPrograms(shader))
            {
                var parsed = DxbcParser.Parse(dxbc);
                Assert.NotEmpty(parsed.Instructions);
                foreach (var inst in parsed.Instructions) uniqueOpcodes.Add(inst.Opcode);
                dxbcCount++;

                // Translate every standalone VS/PS subprogram against a compatible companion stage
                if (parsed.Stage == DxbcShaderStage.Vertex)
                {
                    foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
                    {
                        var prog = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(dxbc, null, profile));
                        glCompiler?.AssertStageCompiles(prog.Vertex, $"{relativeFixture}/{shader.m_Name} VS #{dxbcCount} ({profile.GlslVersion})");
                    }
                }
                else if (parsed.Stage == DxbcShaderStage.Pixel)
                {
                    var matchingVs = SyntheticDxbcBuilder.BuildMatchingVertexShaderForPixelInputs(parsed.Inputs);
                    foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
                    {
                        var prog = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(matchingVs, dxbc, profile));
                        glCompiler?.AssertStageCompiles(prog.Fragment!, $"{relativeFixture}/{shader.m_Name} PS #{dxbcCount} ({profile.GlslVersion})");
                    }
                }
            }
        }

        Assert.True(dxbcCount > 0, $"Expected embedded DXBC programs in {relativeFixture}.");
        _output.WriteLine($"{relativeFixture}: {dxbcCount} DXBC subprograms, {uniqueOpcodes.Count} unique opcodes, GL={glCompiler?.RendererDescription ?? "unavailable"}");
    }

    [Fact]
    public void TranslateGraphics_RenderTargetArrayIndex_UsesExtensionOnGl45AndSynthesizedGsOnGl41()
    {
        var vs = SyntheticDxbcBuilder.BuildVertexShaderWithLayerOutput();
        var ps = SyntheticDxbcBuilder.BuildSolidColorPixelShader();
        using var glCompiler = LinuxEglGlslVerifier.TryCreate();

        var gl45 = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vs, ps, GlslTargetProfile.OpenGl45Core));
        Assert.False(gl45.UsesSynthesizedLayerGeometryShader);
        Assert.Null(gl45.Geometry);
        Assert.Contains("GL_ARB_shader_viewport_layer_array", gl45.Vertex.GlslSource, StringComparison.Ordinal);
        Assert.Contains("gl_Layer = floatBitsToInt(", gl45.Vertex.GlslSource, StringComparison.Ordinal);

        var gl41 = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vs, ps, GlslTargetProfile.OpenGl41Core));
        Assert.True(gl41.UsesSynthesizedLayerGeometryShader);
        Assert.NotNull(gl41.Geometry);
        Assert.Contains("layout(triangles) in;", gl41.Geometry!.GlslSource, StringComparison.Ordinal);
        Assert.Contains("gl_Layer = layer;", gl41.Geometry.GlslSource, StringComparison.Ordinal);
        Assert.Contains("pos.z = pos.z * 2.0 - pos.w;", gl41.Geometry.GlslSource, StringComparison.Ordinal);
        Assert.DoesNotContain("GL_ARB_shader_viewport_layer_array", gl41.Vertex.GlslSource, StringComparison.Ordinal);

        glCompiler?.AssertGraphicsProgramCompilesAndLinks(gl41, "LayerArray Synthesized GS (GLSL 410)");
    }

    [Fact]
    public void TerrainLitSharesOnlyIdenticalTexturesAndKeepsDistinctSamplers()
    {
        var vs = new ShaderPreviewStage(SyntheticDxbcBuilder.BuildStandardUvVertexShader(), [], []);
        var ps = new ShaderPreviewStage(SyntheticDxbcBuilder.BuildLayerPixelShader(), [], [
            new("_Splat5", 0, -1, ShaderPreviewTextureDimension.Texture2D),
            new("_Splat6", 1, -1, ShaderPreviewTextureDimension.Texture2D),
            new("_Splat7", 2, -1, ShaderPreviewTextureDimension.Texture2D)
        ]);
        var pass = new LegacyShaderPreviewPass(HdrpTerrainLit.ShaderName, "GBuffer", "GBuffer", [], new(), vs, ps);
        var draw = new ShaderPreviewDraw(pass, default);
        var first = SoftUniformDefaults.CreateSolid2D([60, 70, 80, 255]);
        var second = SoftUniformDefaults.CreateSolid2D([60, 70, 80, 255]);
        var maps = new Dictionary<string, ShaderPreviewTexture>
        {
            ["_Splat5"] = first, ["_Splat6"] = first, ["_Splat7"] = second
        };
        var shared = HdrpTerrainLit.ShareLayerTextures(draw, maps).Pass.Fragment;
        Assert.NotNull(shared.SharedTextures);
        Assert.Equal(shared, HdrpTerrainLit.ShareLayerTextures(draw, maps).Pass.Fragment);
        Assert.Null(ps.SharedTextures);
        Assert.NotEqual(ps, shared);
        foreach (var profile in new[] { GlslTargetProfile.OpenGl41Core, GlslTargetProfile.OpenGl45Core })
        {
            var request = new DxbcGraphicsTranslationRequest(vs.Bytecode, ps.Bytecode, profile);
            var translated = DxbcToGlslTranslator.TranslateGraphics(request with { SharedFragmentTextures = shared.SharedTextures });
            Assert.Equal([(0, 0), (0, 1), (2, 0)], translated.CombinedSamplers.Select(s => (s.TextureSlot, s.SamplerSlot)).ToArray());
            Assert.DoesNotContain("ps_t1_s0", translated.Fragment!.GlslSource, StringComparison.Ordinal);
            Assert.Equal(4, DxbcToGlslTranslator.TranslateGraphics(request).CombinedSamplers.Count);
        }

        maps["_Splat6"] = second;
        Assert.NotEqual(shared, HdrpTerrainLit.ShareLayerTextures(draw, maps).Pass.Fragment);
        maps["_Splat6"] = SoftUniformDefaults.CreateSolid2D([11, 22, 33, 255]);
        Assert.Same(draw, HdrpTerrainLit.ShareLayerTextures(draw, maps));
    }

    [Fact]
    public void TerrainLitArrayLayersKeepTheOriginalGradientsAndSampler()
    {
        var vs = SyntheticDxbcBuilder.BuildStandardUvVertexShader();
        var ps = SyntheticDxbcBuilder.BuildLayerPixelShader();
        var eligible = DxbcToGlslTranslator.GetArraySamplers(ps);
        Assert.Equal(0, eligible[0]);
        Assert.Equal(0, eligible[2]);
        Assert.False(eligible.ContainsKey(1));

        var slots = new SharedTextureSlots([(0, 0, 0), (2, 0, 1)]);
        Assert.NotEqual(slots, new SharedTextureSlots([(0, 0, 1), (2, 0, 0)]));
        var request = new DxbcGraphicsTranslationRequest(vs, ps, GlslTargetProfile.OpenGl45Core,
            SharedFragmentTextures: slots);
        var program = DxbcToGlslTranslator.TranslateGraphics(request);
        var array = Assert.Single(program.CombinedSamplers, s => s.Dimension == DxbcResourceDimension.Texture2DArray);
        Assert.Equal((0, 0), (array.TextureSlot, array.SamplerSlot));
        Assert.Equal(3, program.CombinedSamplers.Count);
        string source = program.Fragment!.GlslSource;
        Assert.Contains($"texture({array.GlslUniformName}, vec3(", source, StringComparison.Ordinal);
        Assert.Contains($"textureGrad({array.GlslUniformName}, vec3(", source, StringComparison.Ordinal);
        Assert.Contains(", 1.0), ", source, StringComparison.Ordinal);
        Assert.DoesNotContain("ps_t2_s0", source, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void PixelDivisionPreservesPrecisionOnlyWithDiscard(bool discard)
    {
        byte[] ps = SyntheticDxbcBuilder.BuildDivisionPixelShader(discard);
        byte[] vs = SyntheticDxbcBuilder.BuildStandardUvVertexShader();
        foreach (var profile in new[] { GlslTargetProfile.OpenGl41Core, GlslTargetProfile.OpenGl45Core })
        {
            var glsl = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vs, ps, profile));
            Assert.Equal(discard, glsl.Fragment!.GlslSource.Contains("precise float", StringComparison.Ordinal));
        }

        byte[] spirv = VulkanDxbcToSpirVTranslator.Translate(DxbcParser.Parse(ps), VulkanShaderTargetProfile.DefaultVulkan11);
        var words = MemoryMarshal.Cast<byte, uint>(spirv.AsSpan());
        var preciseIds = new HashSet<uint>();
        uint quotient = 0;
        for (int i = 5; i < words.Length; i += (int)(words[i] >> 16))
        {
            uint opcode = words[i] & 0xffff;
            if (opcode == 71 && words[i + 2] == 42) // OpDecorate NoContraction
                preciseIds.Add(words[i + 1]);
            if (opcode == 136) // OpFDiv
                quotient = words[i + 2];
        }
        Assert.NotEqual(0u, quotient);
        Assert.Equal(discard, preciseIds.Contains(quotient));
    }

    [Fact]
    public void TranslateGraphics_SampleQueriesNeedOnlyTheMultisampledTexture()
    {
        var vs = SyntheticDxbcBuilder.BuildStandardUvVertexShader();
        var ps = SyntheticDxbcBuilder.BuildSampleQueryShader();
        var profile = GlslTargetProfile.OpenGl45Core with { TextureLimits = new(1, 1, 1, 1, 1, 5, Bindless: false) };
        var program = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vs, ps, profile));
        var ms = Assert.Single(program.CombinedSamplers);
        Assert.True(ms.IsMultisampled);
        Assert.Equal(1, ms.TextureSlot);
        Assert.Contains($"textureSamples({ms.GlslUniformName})", program.Fragment!.GlslSource, StringComparison.Ordinal);
        Assert.Contains("dxbc_sample_pos(1,", program.Fragment.GlslSource, StringComparison.Ordinal);
        Assert.DoesNotContain("ps_t0_fetch", program.Fragment.GlslSource, StringComparison.Ordinal);
    }

    internal static byte[] CreateTextureAverageShader(int count) => SyntheticDxbcBuilder.BuildTextureSumShader(count);

    [Theory]
    [InlineData(8, 48)]
    [InlineData(16, 80)]
    [InlineData(32, 160)]
    [InlineData(48, 192)]
    [InlineData(64, 320)]
    [InlineData(96, 72)]
    public void ReportedTextureUnits_ControlBothStageAndCombinedLimits(int pixel, int combined)
    {
        int capacity = Math.Min(pixel, combined);
        var limits = new GlslTextureLimits(pixel, 16, 16, 16, 16, combined, Bindless: false);
        var profile = GlslTargetProfile.OpenGl45Core with { TextureLimits = limits };
        var request = new DxbcGraphicsTranslationRequest(SyntheticDxbcBuilder.BuildStandardUvVertexShader(),
            CreateTextureAverageShader(capacity), profile);
        var program = DxbcToGlslTranslator.TranslateGraphics(request);
        Assert.Equal(Enumerable.Range(0, capacity), program.CombinedSamplers.Select(s => s.TextureUnit));
        var overflow = request with { FragmentBytecode = CreateTextureAverageShader(capacity + 1) };
        Assert.Throws<NotSupportedException>(() => DxbcToGlslTranslator.TranslateGraphics(overflow));
        var bindless = DxbcToGlslTranslator.TranslateGraphics(overflow with
        {
            Profile = profile with { TextureLimits = limits with { Bindless = true } }
        });
        Assert.Single(bindless.CombinedSamplers, s => s.IsBindless);
        Assert.Equal(capacity + 1, bindless.CombinedSamplers.Count);
    }

    [Fact]
    public void TranslateGraphics_UsesBindlessOnlyForTextureUnitsOverTheStageLimit()
    {
        var vs = SyntheticDxbcBuilder.BuildStandardUvVertexShader();
        var limits = new GlslTextureLimits(32, 32, 32, 32, 32, 160, Bindless: true);
        var profile = GlslTargetProfile.OpenGl45Core with { TextureLimits = limits };
        var req = new DxbcGraphicsTranslationRequest(vs, SyntheticDxbcBuilder.BuildTextureSumShader(32), profile);
        var regular = DxbcToGlslTranslator.TranslateGraphics(req);
        Assert.DoesNotContain("GL_ARB_bindless_texture", regular.Fragment!.GlslSource, StringComparison.Ordinal);
        Assert.DoesNotContain(regular.CombinedSamplers, s => s.IsBindless);

        foreach (bool fetch in new[] { false, true })
        {
            var large = req with { FragmentBytecode = SyntheticDxbcBuilder.BuildTextureSumShader(33, fetch) };
            var program = DxbcToGlslTranslator.TranslateGraphics(large);
            var extra = Assert.Single(program.CombinedSamplers, s => s.IsBindless);
            Assert.Equal(32, extra.TextureSlot);
            Assert.Equal(fetch ? -1 : 0, extra.SamplerSlot);
            Assert.Equal(Enumerable.Range(0, 32), program.CombinedSamplers.Where(s => !s.IsBindless).Select(s => s.TextureUnit));
            Assert.Contains($"layout(bindless_sampler) uniform sampler2D {extra.GlslUniformName};", program.Fragment!.GlslSource, StringComparison.Ordinal);
            Assert.DoesNotContain("GL_ARB_bindless_texture", program.Vertex.GlslSource, StringComparison.Ordinal);
            var unsupported = profile with { TextureLimits = limits with { Bindless = false } };
            var error = Assert.Throws<NotSupportedException>(() => DxbcToGlslTranslator.TranslateGraphics(large with { Profile = unsupported }));
            Assert.Contains("GL_ARB_bindless_texture", error.Message, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TranslateGraphics_KeepsOnlyReferencedBuffersPerStage()
    {
        var vs = SyntheticDxbcBuilder.BuildVertexShaderWithLayerOutput();
        var ps = SyntheticDxbcBuilder.BuildPixelShaderWithUnusedBuffers();
        foreach (var profile in new[] { GlslTargetProfile.OpenGl41Core, GlslTargetProfile.OpenGl45Core })
        {
            var program = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vs, ps, profile));
            Assert.Equal([(DxbcShaderStage.Vertex, 0, 0), (DxbcShaderStage.Pixel, 3, 1), (DxbcShaderStage.Pixel, 6, 2)],
                program.UniformBuffers.Select(b => (b.Stage, b.DxbcSlot, b.BindingPoint)).ToArray());
            var buffer = Assert.Single(program.StorageBuffers);
            Assert.Equal(7, buffer.DxbcSlot);
            Assert.Equal(0, buffer.UsesTextureBuffer ? buffer.TextureUnit : buffer.BindingPoint);
            Assert.Empty(program.CombinedSamplers);
            string source = program.Fragment!.GlslSource;
            Assert.DoesNotContain("ps_cb0", source, StringComparison.Ordinal);
            Assert.DoesNotContain("dxbc_icb", source, StringComparison.Ordinal);
            Assert.Contains("ps_cb3_buf.data[floatBitsToInt(ps_cb6_buf.data[0].x)]", source, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void TranslateGraphics_MrtDepthDiscardShadowAndStructuredBuffer_CompilesOnGl430AndGl410()
    {
        var vs = SyntheticDxbcBuilder.BuildStandardUvVertexShader();
        var ps = SyntheticDxbcBuilder.BuildRichFeaturePixelShader();
        using var glCompiler = LinuxEglGlslVerifier.TryCreate();

        var gl45 = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vs, ps, GlslTargetProfile.OpenGl45Core));
        Assert.Equal(2, gl45.FragmentOutputs.Count);
        Assert.True(gl45.WritesDepth);
        Assert.Contains(gl45.CombinedSamplers, s => s.IsShadowComparison);
        Assert.Contains(gl45.StorageBuffers, b => !b.IsUnorderedAccess && !b.UsesTextureBuffer);
        glCompiler?.AssertGraphicsProgramCompilesAndLinks(gl45, "Rich MRT+Depth+Shadow+SSBO (GLSL 430)");

        var gl41 = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(vs, ps, GlslTargetProfile.OpenGl41Core));
        Assert.Equal(2, gl41.FragmentOutputs.Count);
        Assert.True(gl41.WritesDepth);
        Assert.Contains(gl41.StorageBuffers, b => !b.IsUnorderedAccess && b.UsesTextureBuffer && b.TextureUnit >= 0);
        Assert.Contains("dxbc_f16tof32", gl41.Fragment!.GlslSource, StringComparison.Ordinal);
        Assert.DoesNotContain("unpackHalf2x16", gl41.Fragment.GlslSource, StringComparison.Ordinal);
        glCompiler?.AssertGraphicsProgramCompilesAndLinks(gl41, "Rich MRT+Depth+Shadow+TBO (GLSL 410)");
    }

    [Fact]
    public void TranslateGraphics_BokehAppendBufferAndPointGeometryShader_CompilesOnGl430()
    {
        var vs = SyntheticDxbcBuilder.BuildStandardUvVertexShader();
        var psCollect = SyntheticDxbcBuilder.BuildBokehCollectPixelShader();
        var gsPoint = SyntheticDxbcBuilder.BuildPointToQuadGeometryShader();
        var psDraw = SyntheticDxbcBuilder.BuildSolidColorPixelShader();
        using var glCompiler = LinuxEglGlslVerifier.TryCreate();

        var collectProg = DxbcToGlslTranslator.TranslateGraphics(
            new DxbcGraphicsTranslationRequest(vs, psCollect, GlslTargetProfile.OpenGl45Core, HasAppendBuffer: true));
        Assert.Contains(collectProg.StorageBuffers, b => b.IsUnorderedAccess && b.IsAppendBuffer && b.CounterBindingPoint >= 0);
        Assert.Contains("atomicAdd(", collectProg.Fragment!.GlslSource, StringComparison.Ordinal);
        glCompiler?.AssertGraphicsProgramCompilesAndLinks(collectProg, "Bokeh Collect AppendBuffer (GLSL 430)");

        var drawProg = DxbcToGlslTranslator.TranslateGraphics(
            new DxbcGraphicsTranslationRequest(vs, psDraw, GlslTargetProfile.OpenGl45Core, GeometryBytecode: gsPoint));
        Assert.NotNull(drawProg.Geometry);
        Assert.Contains("layout(points) in;", drawProg.Geometry!.GlslSource, StringComparison.Ordinal);
        Assert.Contains("EmitVertex();", drawProg.Geometry.GlslSource, StringComparison.Ordinal);
        Assert.Contains("EndPrimitive();", drawProg.Geometry.GlslSource, StringComparison.Ordinal);
        glCompiler?.AssertGraphicsProgramCompilesAndLinks(drawProg, "Bokeh Point GS (GLSL 430)");
    }

    [Fact]
    public void TranslateAndExecuteCompute_RwTexture2DWriteAndTextureLd_MatchesExpectedPixels()
    {
        // Compute shader (4x4x1 threads): reads input t0 via ld at vThreadID.xy, multiplies by cb0[0], writes to u0 (RWTexture2D).
        var csBytes = SyntheticDxbcBuilder.BuildImageScaleComputeShader();
        using var glCompiler = LinuxEglGlslVerifier.TryCreate();

        var translated = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(
            csBytes,
            GlslTargetProfile.OpenGl45Core,
            new Dictionary<int, DxbcImageFormat> { [0] = DxbcImageFormat.Rgba8Unorm }));
        Assert.Equal((4u, 4u, 1u), (translated.ThreadsX, translated.ThreadsY, translated.ThreadsZ));
        Assert.Single(translated.UniformBuffers);
        Assert.Single(translated.CombinedSamplers);
        Assert.Single(translated.Images);
        glCompiler?.AssertComputeProgramCompilesAndLinks(translated, "ImageScale CS (GLSL 430)");

        // Execute via pure-C# DxbcComputeInterpreter (macOS GL 4.1 fallback)
        const int width = 8, height = 8;
        var inputPixels = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int off = (y * width + x) * 4;
                inputPixels[off + 0] = (byte)(x * 20);
                inputPixels[off + 1] = (byte)(y * 20);
                inputPixels[off + 2] = 100;
                inputPixels[off + 3] = 255;
            }
        }

        var outputPixels = new byte[width * height * 4];
        var cb0 = new byte[16];
        BinaryPrimitives.WriteSingleLittleEndian(cb0.AsSpan(0), 0.5f);
        BinaryPrimitives.WriteSingleLittleEndian(cb0.AsSpan(4), 1.0f);
        BinaryPrimitives.WriteSingleLittleEndian(cb0.AsSpan(8), 2.0f);
        BinaryPrimitives.WriteSingleLittleEndian(cb0.AsSpan(12), 1.0f);

        var bindings = new DxbcComputeResourceBindings
        {
            ConstantBuffers = new Dictionary<int, byte[]> { [0] = cb0 },
            InputTextures = new Dictionary<int, DxbcComputeTextureData>
            {
                [0] = new(width, height, 1, DxbcImageFormat.Rgba8Unorm, inputPixels)
            },
            OutputTextures = new Dictionary<int, DxbcComputeTextureData>
            {
                [0] = new(width, height, 1, DxbcImageFormat.Rgba8Unorm, outputPixels)
            }
        };

        DxbcComputeInterpreter.Execute(csBytes, groupsX: 2, groupsY: 2, groupsZ: 1, bindings);

        for (int y = 0; y < height; y++)
        {
            for (int x = 0; x < width; x++)
            {
                int off = (y * width + x) * 4;
                Assert.InRange(outputPixels[off + 0], (byte)Math.Max(0, x * 10 - 1), (byte)Math.Min(255, x * 10 + 1));
                Assert.Equal((byte)(y * 20), outputPixels[off + 1]);
                Assert.InRange(outputPixels[off + 2], (byte)199, (byte)201);
                Assert.Equal((byte)255, outputPixels[off + 3]);
            }
        }
    }

    [Fact]
    public void ExecuteCompute_TgsmSyncAndAtomicHistogram_AccumulatesExactBinCountsAndCompilesToGlsl()
    {
        // 16-thread workgroup:
        // 1. Each thread clears g0[localIdx] = 0;
        // 2. sync_t (GroupMemoryBarrierWithGroupSync);
        // 3. Each thread reads input buffer t0[globalIdx] -> bin = value & 3; atomic_iadd g0[bin], 1;
        // 4. sync_t;
        // 5. If localIdx < 4: atomic_iadd u0[localIdx], g0[localIdx];
        var csBytes = SyntheticDxbcBuilder.BuildTgsmHistogramComputeShader();
        using var glCompiler = LinuxEglGlslVerifier.TryCreate();

        var translated = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(csBytes, GlslTargetProfile.OpenGl45Core));
        Assert.Contains("shared uint g0[", translated.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("barrier();", translated.Compute.GlslSource, StringComparison.Ordinal);
        Assert.Contains("atomicAdd(", translated.Compute.GlslSource, StringComparison.Ordinal);
        glCompiler?.AssertComputeProgramCompilesAndLinks(translated, "TGSM+Sync+Atomic Histogram CS (GLSL 430)");

        // 2 workgroups * 16 threads = 32 elements with distinct bin counts (0: 10, 1: 7, 2: 6, 3: 9)
        uint[] inputValues =
        [
            0, 0, 2, 3, 0, 0, 1, 2, 3, 3, 3, 1, 0, 2, 0, 3,
            1, 1, 1, 0, 3, 2, 0, 0, 1, 2, 3, 0, 1, 2, 3, 3
        ];
        uint[] expectedBins = new uint[4];
        foreach (uint v in inputValues) expectedBins[v & 3]++;

        var inBytes = new byte[inputValues.Length * 4];
        for (int i = 0; i < inputValues.Length; i++)
            BinaryPrimitives.WriteUInt32LittleEndian(inBytes.AsSpan(i * 4), inputValues[i]);
        var outBytes = new byte[4 * 4];

        var bindings = new DxbcComputeResourceBindings
        {
            InputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(inputValues.Length, 4, inBytes) },
            OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(4, 4, outBytes) }
        };

        DxbcComputeInterpreter.Execute(csBytes, groupsX: 2, groupsY: 1, groupsZ: 1, bindings);

        for (int bin = 0; bin < 4; bin++)
        {
            uint actual = BinaryPrimitives.ReadUInt32LittleEndian(outBytes.AsSpan(bin * 4));
            Assert.Equal(expectedBins[bin], actual);
        }
    }

    [Fact]
    public void ExecuteCompute_IntBitFloatAndControlFlow_ProducesExactResults()
    {
        var csBytes = SyntheticDxbcBuilder.BuildLoopAndBitOpsComputeShader();
        var outBytes = new byte[8 * 4];
        var bindings = new DxbcComputeResourceBindings
        {
            OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(8, 4, outBytes) }
        };

        DxbcComputeInterpreter.Execute(csBytes, groupsX: 1, groupsY: 1, groupsZ: 1, bindings);

        // Thread i computes sum_{k=1..i+1} k = (i+1)*(i+2)/2, then sets bit 16 via bfi/or
        for (uint i = 0; i < 8; i++)
        {
            uint expectedSum = (i + 1) * (i + 2) / 2;
            uint expected = expectedSum | (1u << 16);
            uint actual = BinaryPrimitives.ReadUInt32LittleEndian(outBytes.AsSpan((int)i * 4));
            Assert.Equal(expected, actual);
        }
    }

    [Fact]
    public void TranslateGraphics_HullAndDomainTessellation_CompilesAndLinksOnGl430AndGl410()
    {
        var vs = SyntheticDxbcBuilder.BuildStandardUvVertexShader();
        var hs = SyntheticDxbcBuilder.BuildTriangleHullShader();
        var ds = SyntheticDxbcBuilder.BuildTriangleDomainShader();
        var ps = SyntheticDxbcBuilder.BuildSolidColorPixelShader();
        using var glCompiler = LinuxEglGlslVerifier.TryCreate();

        foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
        {
            var prog = DxbcToGlslTranslator.TranslateGraphics(new DxbcGraphicsTranslationRequest(
                vs,
                ps,
                profile,
                HullBytecode: hs,
                DomainBytecode: ds));
            Assert.NotNull(prog.TessControl);
            Assert.NotNull(prog.TessEvaluation);
            Assert.Equal(3, prog.TessellationControlPoints);
            Assert.Contains("layout(vertices = 3) out;", prog.TessControl!.GlslSource, StringComparison.Ordinal);
            Assert.Contains("opc0.x = 2.0;", prog.TessControl.GlslSource, StringComparison.Ordinal);
            Assert.Contains("gl_TessLevelOuter[0] = opc0.x;", prog.TessControl.GlslSource, StringComparison.Ordinal);
            Assert.Contains("layout(triangles, equal_spacing, ccw) in;", prog.TessEvaluation!.GlslSource, StringComparison.Ordinal);
            Assert.Contains("gl_TessCoord", prog.TessEvaluation.GlslSource, StringComparison.Ordinal);
            glCompiler?.AssertGraphicsProgramCompilesAndLinks(prog, $"Hull+Domain Tessellation (GLSL {profile.GlslVersion})");
        }
    }

    [Fact]
    public void ExecuteCompute_RwTexture2DArrayAndBilinearSampleL_ProducesExpectedSlices()
    {
        // Compute shader (2x2x2 threads): samples input Texture2D t0 with sample_l at normalized center UV,
        // scales by (slice + 1) * 0.5, and writes to RWTexture2DArray u0 at (x, y, z).
        var csBytes = SyntheticDxbcBuilder.BuildTextureArraySampleComputeShader();
        using var glCompiler = LinuxEglGlslVerifier.TryCreate();

        var translated = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(
            csBytes,
            GlslTargetProfile.OpenGl45Core,
            new Dictionary<int, DxbcImageFormat> { [0] = DxbcImageFormat.Rgba16Float }));
        glCompiler?.AssertComputeProgramCompilesAndLinks(translated, "RWTexture2DArray + sample_l CS (GLSL 430)");

        // 2x2 RGBA32F input texture: all pixels = (0.4, 0.6, 0.8, 1.0)
        var inPixels = new byte[2 * 2 * 16];
        for (int p = 0; p < 4; p++)
        {
            BinaryPrimitives.WriteSingleLittleEndian(inPixels.AsSpan(p * 16 + 0), 0.4f);
            BinaryPrimitives.WriteSingleLittleEndian(inPixels.AsSpan(p * 16 + 4), 0.6f);
            BinaryPrimitives.WriteSingleLittleEndian(inPixels.AsSpan(p * 16 + 8), 0.8f);
            BinaryPrimitives.WriteSingleLittleEndian(inPixels.AsSpan(p * 16 + 12), 1.0f);
        }

        // 2x2x2 RGBA16F output texture array (2 slices)
        var outPixels = new byte[2 * 2 * 2 * 8];
        var bindings = new DxbcComputeResourceBindings
        {
            InputTextures = new Dictionary<int, DxbcComputeTextureData>
            {
                [0] = new(2, 2, 1, DxbcImageFormat.Rgba32Float, inPixels)
            },
            Samplers = new Dictionary<int, DxbcComputeSamplerState>
            {
                [0] = new(FilterMode: 1, WrapMode: 1)
            },
            OutputTextures = new Dictionary<int, DxbcComputeTextureData>
            {
                [0] = new(2, 2, 2, DxbcImageFormat.Rgba16Float, outPixels)
            }
        };

        DxbcComputeInterpreter.Execute(csBytes, groupsX: 1, groupsY: 1, groupsZ: 1, bindings);

        // Slice 0: scale 0.5 -> (0.2, 0.3, 0.4, 0.5); Slice 1: scale 1.0 -> (0.4, 0.6, 0.8, 1.0)
        for (int slice = 0; slice < 2; slice++)
        {
            float scale = (slice + 1) * 0.5f;
            for (int y = 0; y < 2; y++)
            {
                for (int x = 0; x < 2; x++)
                {
                    int pixelIdx = (slice * 2 + y) * 2 + x;
                    float r = (float)BinaryPrimitives.ReadHalfLittleEndian(outPixels.AsSpan(pixelIdx * 8 + 0));
                    float g = (float)BinaryPrimitives.ReadHalfLittleEndian(outPixels.AsSpan(pixelIdx * 8 + 2));
                    float b = (float)BinaryPrimitives.ReadHalfLittleEndian(outPixels.AsSpan(pixelIdx * 8 + 4));
                    float a = (float)BinaryPrimitives.ReadHalfLittleEndian(outPixels.AsSpan(pixelIdx * 8 + 6));
                    Assert.InRange(r, 0.4f * scale - 0.01f, 0.4f * scale + 0.01f);
                    Assert.InRange(g, 0.6f * scale - 0.01f, 0.6f * scale + 0.01f);
                    Assert.InRange(b, 0.8f * scale - 0.01f, 0.8f * scale + 0.01f);
                    Assert.InRange(a, 1.0f * scale - 0.01f, 1.0f * scale + 0.01f);
                }
            }
        }
    }

    [Fact]
    public void DxbcParser_RejectsMalformedAndTruncatedContainers()
    {
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(Array.Empty<byte>()));
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(new byte[32]));
        var badSize = new byte[40];
        Encoding.ASCII.GetBytes("DXBC", badSize.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(badSize.AsSpan(24), 999u);
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(badSize));
    }

    [Fact]
    public void ExecuteCompute_GpuGl430AndCpuInterpreter_MatchBitForBitAcrossImageTgsmAndLoopShaders()
    {
        using var gl = LinuxEglGlslVerifier.TryCreate();
        if (gl == null)
        {
            _output.WriteLine("Skipping live GL 4.3 compute parity (no EGL context available).");
            return; // Non-Linux host without EGL
        }
        _output.WriteLine($"Running live GL 4.3 compute vs CPU interpreter parity on: {gl.RendererDescription}");

        // 1. ImageScale CS: Texture2D ld + cbuffer + RWTexture2D (RGBA8)
        {
            var csBytes = SyntheticDxbcBuilder.BuildImageScaleComputeShader();
            var translated = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(
                csBytes,
                GlslTargetProfile.OpenGl45Core,
                new Dictionary<int, DxbcImageFormat> { [0] = DxbcImageFormat.Rgba8Unorm }));

            const int w = 8, h = 8;
            var inputPixels = new byte[w * h * 4];
            for (int y = 0; y < h; y++)
            {
                for (int x = 0; x < w; x++)
                {
                    int off = (y * w + x) * 4;
                    inputPixels[off + 0] = (byte)(x * 20);
                    inputPixels[off + 1] = (byte)(y * 20);
                    inputPixels[off + 2] = 100;
                    inputPixels[off + 3] = 255;
                }
            }
            var cb0 = new byte[16];
            BinaryPrimitives.WriteSingleLittleEndian(cb0.AsSpan(0), 0.5f);
            BinaryPrimitives.WriteSingleLittleEndian(cb0.AsSpan(4), 1.0f);
            BinaryPrimitives.WriteSingleLittleEndian(cb0.AsSpan(8), 2.0f);
            BinaryPrimitives.WriteSingleLittleEndian(cb0.AsSpan(12), 1.0f);

            var cpuOut = new byte[w * h * 4];
            var gpuOut = new byte[w * h * 4];
            var cpuBindings = new DxbcComputeResourceBindings
            {
                ConstantBuffers = new Dictionary<int, byte[]> { [0] = cb0 },
                InputTextures = new Dictionary<int, DxbcComputeTextureData> { [0] = new(w, h, 1, DxbcImageFormat.Rgba8Unorm, inputPixels) },
                OutputTextures = new Dictionary<int, DxbcComputeTextureData> { [0] = new(w, h, 1, DxbcImageFormat.Rgba8Unorm, cpuOut) }
            };
            var gpuBindings = new DxbcComputeResourceBindings
            {
                ConstantBuffers = new Dictionary<int, byte[]> { [0] = cb0 },
                InputTextures = new Dictionary<int, DxbcComputeTextureData> { [0] = new(w, h, 1, DxbcImageFormat.Rgba8Unorm, inputPixels) },
                OutputTextures = new Dictionary<int, DxbcComputeTextureData> { [0] = new(w, h, 1, DxbcImageFormat.Rgba8Unorm, gpuOut) }
            };

            DxbcComputeInterpreter.Execute(csBytes, 2, 2, 1, cpuBindings);
            gl.ExecuteComputeOnGpu(translated, 2, 2, 1, gpuBindings, "ImageScale GPU vs CPU");
            Assert.Equal(gpuOut, cpuOut);
        }

        // 2. TGSM + sync + atomic histogram CS: StructuredBuffer + groupshared + RWStructuredBuffer
        {
            var csBytes = SyntheticDxbcBuilder.BuildTgsmHistogramComputeShader();
            var translated = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(
                csBytes, GlslTargetProfile.OpenGl45Core));

            uint[] inputValues =
            [
                0, 0, 2, 3, 0, 0, 1, 2, 3, 3, 3, 1, 0, 2, 0, 3,
                1, 1, 1, 0, 3, 2, 0, 0, 1, 2, 3, 0, 1, 2, 3, 3
            ];
            var inBytes = new byte[inputValues.Length * 4];
            for (int i = 0; i < inputValues.Length; i++)
                BinaryPrimitives.WriteUInt32LittleEndian(inBytes.AsSpan(i * 4), inputValues[i]);

            var cpuOut = new byte[4 * 4];
            var gpuOut = new byte[4 * 4];
            DxbcComputeInterpreter.Execute(csBytes, 2, 1, 1, new DxbcComputeResourceBindings
            {
                InputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(inputValues.Length, 4, inBytes) },
                OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(4, 4, cpuOut) }
            });
            gl.ExecuteComputeOnGpu(translated, 2, 1, 1, new DxbcComputeResourceBindings
            {
                InputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(inputValues.Length, 4, inBytes) },
                OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(4, 4, gpuOut) }
            }, "TGSM Histogram GPU vs CPU");
            Assert.Equal(gpuOut, cpuOut);
        }

        // 3. Loop + BreakC + BFI CS: Structured control flow + bitfield insert
        {
            var csBytes = SyntheticDxbcBuilder.BuildLoopAndBitOpsComputeShader();
            var translated = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(
                csBytes, GlslTargetProfile.OpenGl45Core));

            var cpuOut = new byte[8 * 4];
            var gpuOut = new byte[8 * 4];
            DxbcComputeInterpreter.Execute(csBytes, 1, 1, 1, new DxbcComputeResourceBindings
            {
                OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(8, 4, cpuOut) }
            });
            gl.ExecuteComputeOnGpu(translated, 1, 1, 1, new DxbcComputeResourceBindings
            {
                OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(8, 4, gpuOut) }
            }, "Loop+BFI GPU vs CPU");
            Assert.Equal(gpuOut, cpuOut);
        }

        // 4. Texture2D sample_l -> RWTexture2DArray (RGBA16F)
        {
            var csBytes = SyntheticDxbcBuilder.BuildTextureArraySampleComputeShader();
            var translated = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(
                csBytes,
                GlslTargetProfile.OpenGl45Core,
                new Dictionary<int, DxbcImageFormat> { [0] = DxbcImageFormat.Rgba16Float }));

            var inPixels = new byte[2 * 2 * 16];
            for (int p = 0; p < 4; p++)
            {
                BinaryPrimitives.WriteSingleLittleEndian(inPixels.AsSpan(p * 16 + 0), 0.25f);
                BinaryPrimitives.WriteSingleLittleEndian(inPixels.AsSpan(p * 16 + 4), 0.5f);
                BinaryPrimitives.WriteSingleLittleEndian(inPixels.AsSpan(p * 16 + 8), 0.75f);
                BinaryPrimitives.WriteSingleLittleEndian(inPixels.AsSpan(p * 16 + 12), 1.0f);
            }
            var cpuOut = new byte[2 * 2 * 2 * 8];
            var gpuOut = new byte[2 * 2 * 2 * 8];
            DxbcComputeInterpreter.Execute(csBytes, 1, 1, 1, new DxbcComputeResourceBindings
            {
                InputTextures = new Dictionary<int, DxbcComputeTextureData> { [0] = new(2, 2, 1, DxbcImageFormat.Rgba32Float, inPixels) },
                Samplers = new Dictionary<int, DxbcComputeSamplerState> { [0] = new(FilterMode: 1, WrapMode: 1) },
                OutputTextures = new Dictionary<int, DxbcComputeTextureData> { [0] = new(2, 2, 2, DxbcImageFormat.Rgba16Float, cpuOut) }
            });
            gl.ExecuteComputeOnGpu(translated, 1, 1, 1, new DxbcComputeResourceBindings
            {
                InputTextures = new Dictionary<int, DxbcComputeTextureData> { [0] = new(2, 2, 1, DxbcImageFormat.Rgba32Float, inPixels) },
                Samplers = new Dictionary<int, DxbcComputeSamplerState> { [0] = new(FilterMode: 1, WrapMode: 1) },
                OutputTextures = new Dictionary<int, DxbcComputeTextureData> { [0] = new(2, 2, 2, DxbcImageFormat.Rgba16Float, gpuOut) }
            }, "Texture2DArray SampleL GPU vs CPU");
            Assert.Equal(gpuOut, cpuOut);
        }
    }

    [Fact]
    public void ExecuteCompute_SignedAtomicIMinIMax_GpuGl430AndCpuInterpreter_MatchBitForBitWithNegativeInts()
    {
        var csBytes = SyntheticDxbcBuilder.BuildSignedAtomicMinMaxComputeShader();
        var translated = DxbcToGlslTranslator.TranslateCompute(new DxbcComputeTranslationRequest(
            csBytes, GlslTargetProfile.OpenGl45Core));

        Assert.Contains("atomicCompSwap(", translated.Compute.GlslSource, StringComparison.Ordinal);
        Assert.DoesNotContain("atomicMin(", translated.Compute.GlslSource, StringComparison.Ordinal);
        Assert.DoesNotContain("atomicMax(", translated.Compute.GlslSource, StringComparison.Ordinal);

        int[] inputValues = [-100, -1, 0, 5, 42, -50, 7, -1000];
        var inBytes = new byte[inputValues.Length * 4];
        for (int i = 0; i < inputValues.Length; i++)
            BinaryPrimitives.WriteInt32LittleEndian(inBytes.AsSpan(i * 4), inputValues[i]);

        byte[] MakeInitialOut()
        {
            var buf = new byte[4 * 4];
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(0), 10);    // u0[0]: SSBO atomic_imin seed
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(4), -500);  // u0[1]: SSBO atomic_imax seed
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(8), 0);     // u0[2]: TGSM imm_atomic_imin result
            BinaryPrimitives.WriteInt32LittleEndian(buf.AsSpan(12), 0);    // u0[3]: TGSM imm_atomic_imax result
            return buf;
        }

        var cpuOut = MakeInitialOut();
        DxbcComputeInterpreter.Execute(csBytes, 1, 1, 1, new DxbcComputeResourceBindings
        {
            InputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(inputValues.Length, 4, inBytes) },
            OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(4, 4, cpuOut) }
        });

        Assert.Equal(-1000, BinaryPrimitives.ReadInt32LittleEndian(cpuOut.AsSpan(0)));
        Assert.Equal(42, BinaryPrimitives.ReadInt32LittleEndian(cpuOut.AsSpan(4)));
        Assert.Equal(-1000, BinaryPrimitives.ReadInt32LittleEndian(cpuOut.AsSpan(8)));
        Assert.Equal(42, BinaryPrimitives.ReadInt32LittleEndian(cpuOut.AsSpan(12)));

        using var gl = LinuxEglGlslVerifier.TryCreate();
        if (gl != null)
        {
            var gpuOut = MakeInitialOut();
            gl.ExecuteComputeOnGpu(translated, 1, 1, 1, new DxbcComputeResourceBindings
            {
                InputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(inputValues.Length, 4, inBytes) },
                OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(4, 4, gpuOut) }
            }, "Signed Atomic IMin/IMax GPU vs CPU");
            Assert.Equal(gpuOut, cpuOut);
        }
    }

    [Fact]
    public void TranslateGraphics_FlatVaryingThroughSynthesizedLayerGsAndUserGs_CompilesAndLinksOnGl410AndGl430()
    {
        var vsLayerFlat = SyntheticDxbcBuilder.BuildVertexShaderWithFlatAndLayerOutput();
        var psFlat = SyntheticDxbcBuilder.BuildFlatInputPixelShader();
        var gsFlat = SyntheticDxbcBuilder.BuildFlatPassThroughGeometryShader();
        using var gl = LinuxEglGlslVerifier.TryCreate();

        // Synthesized pass-through layer GS on GLSL 410 must propagate `flat` on both in[] and out
        var gl41Synth = DxbcToGlslTranslator.TranslateGraphics(
            new DxbcGraphicsTranslationRequest(vsLayerFlat, psFlat, GlslTargetProfile.OpenGl41Core));
        Assert.True(gl41Synth.UsesSynthesizedLayerGeometryShader);
        Assert.NotNull(gl41Synth.Geometry);
        Assert.Contains("flat in vec4 ", gl41Synth.Geometry!.GlslSource, StringComparison.Ordinal);
        Assert.Contains("flat out vec4 ", gl41Synth.Geometry.GlslSource, StringComparison.Ordinal);
        gl?.AssertGraphicsProgramCompilesAndLinks(gl41Synth, "Flat Varying + Synthesized Layer GS (GLSL 410)");

        // User GS receiving flat varying from VS must also emit `flat in vec4` and `flat out vec4`
        foreach (var profile in new[] { GlslTargetProfile.OpenGl45Core, GlslTargetProfile.OpenGl41Core })
        {
            var userGsProg = DxbcToGlslTranslator.TranslateGraphics(
                new DxbcGraphicsTranslationRequest(vsLayerFlat, psFlat, profile, GeometryBytecode: gsFlat));
            Assert.NotNull(userGsProg.Geometry);
            Assert.Contains("flat in vec4 ", userGsProg.Geometry!.GlslSource, StringComparison.Ordinal);
            Assert.Contains("flat out vec4 ", userGsProg.Geometry.GlslSource, StringComparison.Ordinal);
            gl?.AssertGraphicsProgramCompilesAndLinks(userGsProg, $"Flat Varying + User GS (GLSL {profile.GlslVersion})");
        }
    }

    [Fact]
    public void DxbcParserAndInterpreter_RejectMalformedDeclsAndControlFlow_AndPreserveNullResourceAndBitSemantics()
    {
        // Uncapped / out-of-spec declarations must throw InvalidDataException in DxbcParser
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(SyntheticDxbcBuilder.BuildComputeWithCustomDecl(DxbcOpcode.DclTemps, 0, [5000u])));
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(SyntheticDxbcBuilder.BuildComputeWithCustomDecl(DxbcOpcode.DclIndexableTemp, 0, [0u, 5000u, 4u])));
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(SyntheticDxbcBuilder.BuildComputeWithCustomDecl(DxbcOpcode.DclTgsmRaw, 0, [SyntheticDxbcBuilder.OpSimplePublic(DxbcOperandType.ThreadGroupSharedMemory, 0), 40000u])));
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(SyntheticDxbcBuilder.BuildComputeWithCustomDecl(DxbcOpcode.DclTgsmStructured, 0, [SyntheticDxbcBuilder.OpSimplePublic(DxbcOperandType.ThreadGroupSharedMemory, 0), 16u, 4096u])));
        Assert.Throws<InvalidDataException>(() => DxbcParser.Parse(SyntheticDxbcBuilder.BuildComputeWithCustomDecl(DxbcOpcode.DclThreadGroup, 0, [32u, 32u, 2u])));

        // Malformed control flow must throw InvalidDataException in DxbcComputeInterpreter
        var emptyBindings = new DxbcComputeResourceBindings();
        Assert.Throws<InvalidDataException>(() => DxbcComputeInterpreter.Execute(SyntheticDxbcBuilder.BuildMalformedControlFlowCompute("orphan_endif"), 1, 1, 1, emptyBindings));
        Assert.Throws<InvalidDataException>(() => DxbcComputeInterpreter.Execute(SyntheticDxbcBuilder.BuildMalformedControlFlowCompute("dup_else"), 1, 1, 1, emptyBindings));
        Assert.Throws<InvalidDataException>(() => DxbcComputeInterpreter.Execute(SyntheticDxbcBuilder.BuildMalformedControlFlowCompute("unclosed_if"), 1, 1, 1, emptyBindings));
        Assert.Throws<InvalidDataException>(() => DxbcComputeInterpreter.Execute(SyntheticDxbcBuilder.BuildMalformedControlFlowCompute("endloop_on_switch"), 1, 1, 1, emptyBindings));
        Assert.Throws<InvalidDataException>(() => DxbcComputeInterpreter.Execute(SyntheticDxbcBuilder.BuildMalformedControlFlowCompute("case_outside_switch"), 1, 1, 1, emptyBindings));
        Assert.Throws<InvalidDataException>(() => DxbcComputeInterpreter.Execute(SyntheticDxbcBuilder.BuildMalformedControlFlowCompute("continue_in_switch"), 1, 1, 1, emptyBindings));

        // Null/unbound SRV/UAV safety + bit-preserving MovC/SwapC on NaN payload & subnormal bits
        var bitShader = SyntheticDxbcBuilder.BuildNullResourceAndBitPreservingMovcSwapcComputeShader();
        var outBytes = new byte[4 * 4];
        DxbcComputeInterpreter.Execute(bitShader, 1, 1, 1, new DxbcComputeResourceBindings
        {
            OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(4, 4, outBytes) }
        });
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(outBytes.AsSpan(0)));          // unbound SRV ld -> 0
        Assert.Equal(0x7FC01234u, BinaryPrimitives.ReadUInt32LittleEndian(outBytes.AsSpan(4))); // movc preserved exact NaN payload bits
        Assert.Equal(0x80000001u, BinaryPrimitives.ReadUInt32LittleEndian(outBytes.AsSpan(8))); // swapc preserved subnormal bits
        Assert.Equal(0x7FC01234u, BinaryPrimitives.ReadUInt32LittleEndian(outBytes.AsSpan(12)));
    }

    [Fact]
    public void TranslateGlsl410_RejectsComputeAndUavShaders_AndHandlesNullDestUAddCUSubB()
    {
        var csBytes = SyntheticDxbcBuilder.BuildImageScaleComputeShader();
        Assert.Throws<NotSupportedException>(() => DxbcToGlslTranslator.TranslateCompute(
            new DxbcComputeTranslationRequest(csBytes, GlslTargetProfile.OpenGl41Core)));

        var vs = SyntheticDxbcBuilder.BuildStandardUvVertexShader();
        var psBokeh = SyntheticDxbcBuilder.BuildBokehCollectPixelShader();
        Assert.Throws<NotSupportedException>(() => DxbcToGlslTranslator.TranslateGraphics(
            new DxbcGraphicsTranslationRequest(vs, psBokeh, GlslTargetProfile.OpenGl41Core, HasAppendBuffer: true)));

        // Carry/borrow-only UAddC / USubB (ops[0] == Null) must derive mask from ops[1] and compile/execute cleanly
        var nullDestCs = SyntheticDxbcBuilder.BuildNullDestCarryBorrowComputeShader();
        var translated = DxbcToGlslTranslator.TranslateCompute(
            new DxbcComputeTranslationRequest(nullDestCs, GlslTargetProfile.OpenGl45Core));
        using var gl = LinuxEglGlslVerifier.TryCreate();
        gl?.AssertComputeProgramCompilesAndLinks(translated, "Null-dest UAddC/USubB CS (GLSL 430)");

        var cpuOut = new byte[4 * 4];
        DxbcComputeInterpreter.Execute(nullDestCs, 1, 1, 1, new DxbcComputeResourceBindings
        {
            OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(4, 4, cpuOut) }
        });
        // uaddc carry of (0xFFFFFFFF, 1) + (2, 3) => (1, 0); usubb borrow of (1, 5) - (2, 3) => (1, 0)
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(cpuOut.AsSpan(0)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(cpuOut.AsSpan(4)));
        Assert.Equal(1u, BinaryPrimitives.ReadUInt32LittleEndian(cpuOut.AsSpan(8)));
        Assert.Equal(0u, BinaryPrimitives.ReadUInt32LittleEndian(cpuOut.AsSpan(12)));

        if (gl != null)
        {
            var gpuOut = new byte[4 * 4];
            gl.ExecuteComputeOnGpu(translated, 1, 1, 1, new DxbcComputeResourceBindings
            {
                OutputBuffers = new Dictionary<int, DxbcComputeBufferData> { [0] = new(4, 4, gpuOut) }
            }, "Null-dest UAddC/USubB GPU vs CPU");
            Assert.Equal(gpuOut, cpuOut);
        }
    }

    private static IEnumerable<byte[]> ExtractAllD3D11SubPrograms(Shader shader)
    {
        if (shader.platforms == null || shader.compressedBlob == null)
        {
            yield break;
        }

        int api = Array.IndexOf(shader.platforms, ShaderCompilerPlatform.D3D11);
        if (api < 0 || api >= shader.offsets.Length)
        {
            yield break;
        }

        var offsets = shader.offsets[api];
        var compLens = shader.compressedLengths[api];
        var decompLens = shader.decompressedLengths[api];
        if (offsets.Length == 0) yield break;

        var segments = new byte[offsets.Length][];
        for (int s = 0; s < offsets.Length; s++)
        {
            var dest = new byte[decompLens[s]];
            LZ4Codec.Decode(shader.compressedBlob.AsSpan((int)offsets[s], (int)compLens[s]), dest);
            segments[s] = dest;
        }

        int entrySize = (shader.version[0] > 2019 || (shader.version[0] == 2019 && shader.version[1] >= 3)) ? 12 : 8;
        int entryCount = BinaryPrimitives.ReadInt32LittleEndian(segments[0]);
        for (int i = 0; i < entryCount; i++)
        {
            int entryOff = 4 + i * entrySize;
            using var entryReader = new BinaryReader(new MemoryStream(segments[0], entryOff, entrySize, writable: false));
            var entry = new ShaderSubProgramEntry(entryReader, shader.version);
            if ((uint)entry.Segment >= (uint)segments.Length) continue;
            var seg = segments[entry.Segment];
            if (entry.Offset < 0 || entry.Length <= 0 || entry.Offset + entry.Length > seg.Length) continue;

            ShaderSubProgram sub;
            try
            {
                using var reader = new BinaryReader(new MemoryStream(seg, entry.Offset, entry.Length, writable: false));
                sub = new ShaderSubProgram(reader);
            }
            catch
            {
                continue; // Parameter reflection blob in Unity 2021+/6000+/7000+
            }

            if (sub.m_ProgramCode is not { Length: >= 38 }) continue;
            if (sub.m_ProgramCode[0] is not (1 or 2)) continue;
            int prefix = sub.m_ProgramCode[0] == 1 ? 6 : 38;
            if (prefix + 32 > sub.m_ProgramCode.Length) continue;
            if (!sub.m_ProgramCode.AsSpan(prefix, 4).SequenceEqual("DXBC"u8)) continue;
            yield return sub.m_ProgramCode[prefix..];
        }
    }

    /// <summary>
    /// Minimal test-only Linux EGL surfaceless GLSL compiler/linker check so every translated shader
    /// is verified against the real host OpenGL driver without touching OpenTK static bindings.
    /// </summary>
    private sealed class LinuxEglGlslVerifier : IDisposable
    {
        private const int EglOpenglApi = 0x30A2;
        private const int EglNone = 0x3038;
        private const int EglRenderableType = 0x3040;
        private const int EglOpenglBit = 0x0008;
        private const int EglContextMajorVersion = 0x3098;
        private const int EglContextMinorVersion = 0x30FB;
        private const int EglContextProfileMask = 0x30FD;
        private const int EglCoreProfileBit = 0x00000001;
        private const int EglPlatformSurfacelessMesa = 0x31DD;

        private const uint GlVertexShader = 0x8B31;
        private const uint GlFragmentShader = 0x8B30;
        private const uint GlGeometryShader = 0x8DD9;
        private const uint GlTessControlShader = 0x8E88;
        private const uint GlTessEvaluationShader = 0x8E87;
        private const uint GlComputeShader = 0x91B9;
        private const uint GlCompileStatus = 0x8B81;
        private const uint GlLinkStatus = 0x8B82;
        private const uint GlInfoLogLength = 0x8B84;
        private const uint GlUniformBuffer = 0x8A11;
        private const uint GlShaderStorageBuffer = 0x90D2;
        private const uint GlDynamicCopy = 0x88EA;
        private const uint GlTexture2D = 0x0DE1;
        private const uint GlTexture2DArray = 0x8C1A;
        private const uint GlTexture0 = 0x84C0;
        private const uint GlTextureMinFilter = 0x2801;
        private const uint GlTextureMagFilter = 0x2800;
        private const int GlNearest = 0x2600;
        private const int GlLinear = 0x2601;
        private const uint GlTextureWrapS = 0x2802;
        private const uint GlTextureWrapT = 0x2803;
        private const int GlClampToEdge = 0x812F;
        private const uint GlRgba8 = 0x8058;
        private const uint GlRgba16F = 0x881A;
        private const uint GlRgba32F = 0x8814;
        private const uint GlRgba = 0x1908;
        private const uint GlUnsignedByte = 0x1401;
        private const uint GlHalfFloat = 0x140B;
        private const uint GlFloat = 0x1406;
        private const uint GlReadWrite = 0x88BA;
        private const uint GlAllBarrierBits = 0xFFFFFFFFu;
        private const uint GlInvalidIndex = 0xFFFFFFFFu;
        private const uint GlRenderer = 0x1F01;
        private const uint GlVersion = 0x1F02;

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate nint GlGetStringDelegate(uint name);

        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GlCreateShaderDelegate(uint type);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlShaderSourceDelegate(uint shader, int count, nint[] strings, int[] lengths);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlCompileShaderDelegate(uint shader);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlGetShaderivDelegate(uint shader, uint pname, out int param);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlGetShaderInfoLogDelegate(uint shader, int maxLength, out int length, byte[] infoLog);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlDeleteShaderDelegate(uint shader);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GlCreateProgramDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlAttachShaderDelegate(uint program, uint shader);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlLinkProgramDelegate(uint program);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlGetProgramivDelegate(uint program, uint pname, out int param);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlGetProgramInfoLogDelegate(uint program, int maxLength, out int length, byte[] infoLog);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlDeleteProgramDelegate(uint program);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlUseProgramDelegate(uint program);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlGenBuffersDelegate(int n, uint[] buffers);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlBindBufferDelegate(uint target, uint buffer);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlBufferDataDelegate(uint target, nint size, nint data, uint usage);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlBindBufferBaseDelegate(uint target, uint index, uint buffer);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlGetBufferSubDataDelegate(uint target, nint offset, nint size, nint data);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlDeleteBuffersDelegate(int n, uint[] buffers);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlGenTexturesDelegate(int n, uint[] textures);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlBindTextureDelegate(uint target, uint texture);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlActiveTextureDelegate(uint texture);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlTexStorage2DDelegate(uint target, int levels, uint internalFormat, int width, int height);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlTexStorage3DDelegate(uint target, int levels, uint internalFormat, int width, int height, int depth);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlTexSubImage2DDelegate(uint target, int level, int xoffset, int yoffset, int width, int height, uint format, uint type, nint pixels);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlTexParameteriDelegate(uint target, uint pname, int param);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlBindImageTextureDelegate(uint unit, uint texture, int level, byte layered, int layer, uint access, uint format);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlGetTexImageDelegate(uint target, int level, uint format, uint type, nint pixels);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlDeleteTexturesDelegate(int n, uint[] textures);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate int GlGetUniformLocationDelegate(uint program, [MarshalAs(UnmanagedType.LPStr)] string name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlUniform1iDelegate(int location, int v0);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GlGetUniformBlockIndexDelegate(uint program, [MarshalAs(UnmanagedType.LPStr)] string name);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlUniformBlockBindingDelegate(uint program, uint index, uint binding);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlDispatchComputeDelegate(uint numGroupsX, uint numGroupsY, uint numGroupsZ);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlMemoryBarrierDelegate(uint barriers);
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate void GlFinishDelegate();
        [UnmanagedFunctionPointer(CallingConvention.Cdecl)] private delegate uint GlGetErrorDelegate();

        private readonly nint _display;
        private readonly nint _context;
        private readonly GlCreateShaderDelegate _glCreateShader;
        private readonly GlShaderSourceDelegate _glShaderSource;
        private readonly GlCompileShaderDelegate _glCompileShader;
        private readonly GlGetShaderivDelegate _glGetShaderiv;
        private readonly GlGetShaderInfoLogDelegate _glGetShaderInfoLog;
        private readonly GlDeleteShaderDelegate _glDeleteShader;
        private readonly GlCreateProgramDelegate _glCreateProgram;
        private readonly GlAttachShaderDelegate _glAttachShader;
        private readonly GlLinkProgramDelegate _glLinkProgram;
        private readonly GlGetProgramivDelegate _glGetProgramiv;
        private readonly GlGetProgramInfoLogDelegate _glGetProgramInfoLog;
        private readonly GlDeleteProgramDelegate _glDeleteProgram;
        private readonly GlUseProgramDelegate _glUseProgram;
        private readonly GlGenBuffersDelegate _glGenBuffers;
        private readonly GlBindBufferDelegate _glBindBuffer;
        private readonly GlBufferDataDelegate _glBufferData;
        private readonly GlBindBufferBaseDelegate _glBindBufferBase;
        private readonly GlGetBufferSubDataDelegate _glGetBufferSubData;
        private readonly GlDeleteBuffersDelegate _glDeleteBuffers;
        private readonly GlGenTexturesDelegate _glGenTextures;
        private readonly GlBindTextureDelegate _glBindTexture;
        private readonly GlActiveTextureDelegate _glActiveTexture;
        private readonly GlTexStorage2DDelegate _glTexStorage2D;
        private readonly GlTexStorage3DDelegate _glTexStorage3D;
        private readonly GlTexSubImage2DDelegate _glTexSubImage2D;
        private readonly GlTexParameteriDelegate _glTexParameteri;
        private readonly GlBindImageTextureDelegate _glBindImageTexture;
        private readonly GlGetTexImageDelegate _glGetTexImage;
        private readonly GlDeleteTexturesDelegate _glDeleteTextures;
        private readonly GlGetUniformLocationDelegate _glGetUniformLocation;
        private readonly GlUniform1iDelegate _glUniform1i;
        private readonly GlGetUniformBlockIndexDelegate _glGetUniformBlockIndex;
        private readonly GlUniformBlockBindingDelegate _glUniformBlockBinding;
        private readonly GlDispatchComputeDelegate _glDispatchCompute;
        private readonly GlMemoryBarrierDelegate _glMemoryBarrier;
        private readonly GlFinishDelegate _glFinish;
        private readonly GlGetErrorDelegate _glGetError;

        [DllImport("libEGL.so.1")] private static extern nint eglGetPlatformDisplay(int platform, nint nativeDisplay, nint attribList);
        [DllImport("libEGL.so.1")] private static extern nint eglGetDisplay(nint displayId);
        [DllImport("libEGL.so.1")] private static extern int eglInitialize(nint display, out int major, out int minor);
        [DllImport("libEGL.so.1")] private static extern int eglBindAPI(int api);
        [DllImport("libEGL.so.1")] private static extern int eglChooseConfig(nint display, int[] attribs, nint[] configs, int configSize, out int numConfig);
        [DllImport("libEGL.so.1")] private static extern nint eglCreateContext(nint display, nint config, nint share, int[] attribs);
        [DllImport("libEGL.so.1")] private static extern int eglMakeCurrent(nint display, nint draw, nint read, nint context);
        [DllImport("libEGL.so.1")] private static extern int eglDestroyContext(nint display, nint context);
        [DllImport("libEGL.so.1")] private static extern int eglTerminate(nint display);
        [DllImport("libEGL.so.1", CharSet = CharSet.Ansi)] private static extern nint eglGetProcAddress(string procName);

        private LinuxEglGlslVerifier(nint display, nint context)
        {
            _display = display;
            _context = context;
            _glCreateShader = Load<GlCreateShaderDelegate>("glCreateShader");
            _glShaderSource = Load<GlShaderSourceDelegate>("glShaderSource");
            _glCompileShader = Load<GlCompileShaderDelegate>("glCompileShader");
            _glGetShaderiv = Load<GlGetShaderivDelegate>("glGetShaderiv");
            _glGetShaderInfoLog = Load<GlGetShaderInfoLogDelegate>("glGetShaderInfoLog");
            _glDeleteShader = Load<GlDeleteShaderDelegate>("glDeleteShader");
            _glCreateProgram = Load<GlCreateProgramDelegate>("glCreateProgram");
            _glAttachShader = Load<GlAttachShaderDelegate>("glAttachShader");
            _glLinkProgram = Load<GlLinkProgramDelegate>("glLinkProgram");
            _glGetProgramiv = Load<GlGetProgramivDelegate>("glGetProgramiv");
            _glGetProgramInfoLog = Load<GlGetProgramInfoLogDelegate>("glGetProgramInfoLog");
            _glDeleteProgram = Load<GlDeleteProgramDelegate>("glDeleteProgram");
            _glUseProgram = Load<GlUseProgramDelegate>("glUseProgram");
            _glGenBuffers = Load<GlGenBuffersDelegate>("glGenBuffers");
            _glBindBuffer = Load<GlBindBufferDelegate>("glBindBuffer");
            _glBufferData = Load<GlBufferDataDelegate>("glBufferData");
            _glBindBufferBase = Load<GlBindBufferBaseDelegate>("glBindBufferBase");
            _glGetBufferSubData = Load<GlGetBufferSubDataDelegate>("glGetBufferSubData");
            _glDeleteBuffers = Load<GlDeleteBuffersDelegate>("glDeleteBuffers");
            _glGenTextures = Load<GlGenTexturesDelegate>("glGenTextures");
            _glBindTexture = Load<GlBindTextureDelegate>("glBindTexture");
            _glActiveTexture = Load<GlActiveTextureDelegate>("glActiveTexture");
            _glTexStorage2D = Load<GlTexStorage2DDelegate>("glTexStorage2D");
            _glTexStorage3D = Load<GlTexStorage3DDelegate>("glTexStorage3D");
            _glTexSubImage2D = Load<GlTexSubImage2DDelegate>("glTexSubImage2D");
            _glTexParameteri = Load<GlTexParameteriDelegate>("glTexParameteri");
            _glBindImageTexture = Load<GlBindImageTextureDelegate>("glBindImageTexture");
            _glGetTexImage = Load<GlGetTexImageDelegate>("glGetTexImage");
            _glDeleteTextures = Load<GlDeleteTexturesDelegate>("glDeleteTextures");
            _glGetUniformLocation = Load<GlGetUniformLocationDelegate>("glGetUniformLocation");
            _glUniform1i = Load<GlUniform1iDelegate>("glUniform1i");
            _glGetUniformBlockIndex = Load<GlGetUniformBlockIndexDelegate>("glGetUniformBlockIndex");
            _glUniformBlockBinding = Load<GlUniformBlockBindingDelegate>("glUniformBlockBinding");
            _glDispatchCompute = Load<GlDispatchComputeDelegate>("glDispatchCompute");
            _glMemoryBarrier = Load<GlMemoryBarrierDelegate>("glMemoryBarrier");
            _glFinish = Load<GlFinishDelegate>("glFinish");
            _glGetError = Load<GlGetErrorDelegate>("glGetError");
            var glGetString = Load<GlGetStringDelegate>("glGetString");
            string renderer = Marshal.PtrToStringAnsi(glGetString(GlRenderer)) ?? "unknown";
            string version = Marshal.PtrToStringAnsi(glGetString(GlVersion)) ?? "unknown";
            RendererDescription = $"{renderer} ({version})";
        }

        public string RendererDescription { get; }

        private static T Load<T>(string name) where T : Delegate =>
            Marshal.GetDelegateForFunctionPointer<T>(eglGetProcAddress(name));

        public static LinuxEglGlslVerifier? TryCreate()
        {
            if (!OperatingSystem.IsLinux()) return null;
            try
            {
                nint[] candidateDisplays =
                [
                    eglGetPlatformDisplay(EglPlatformSurfacelessMesa, 0, 0),
                    eglGetDisplay(0)
                ];

                int[] cfgAttribs = [EglRenderableType, EglOpenglBit, EglNone];
                int[] ctxAttribs =
                [
                    EglContextMajorVersion, 4,
                    EglContextMinorVersion, 3,
                    EglContextProfileMask, EglCoreProfileBit,
                    EglNone
                ];

                foreach (nint dpy in candidateDisplays)
                {
                    if (dpy == 0 || eglInitialize(dpy, out _, out _) == 0)
                        continue;

                    if (eglBindAPI(EglOpenglApi) == 0)
                    {
                        eglTerminate(dpy);
                        continue;
                    }

                    var configs = new nint[1];
                    nint chosenCfg = eglChooseConfig(dpy, cfgAttribs, configs, 1, out int num) != 0 && num > 0
                        ? configs[0]
                        : 0; // EGL_NO_CONFIG_KHR for surfaceless contexts

                    nint ctx = eglCreateContext(dpy, chosenCfg, 0, ctxAttribs);
                    if (ctx == 0 && chosenCfg != 0)
                    {
                        ctx = eglCreateContext(dpy, 0, 0, ctxAttribs);
                    }

                    if (ctx != 0 && eglMakeCurrent(dpy, 0, 0, ctx) != 0)
                    {
                        return new LinuxEglGlslVerifier(dpy, ctx);
                    }

                    if (ctx != 0) eglDestroyContext(dpy, ctx);
                    eglTerminate(dpy);
                }

                return null;
            }
            catch
            {
                return null;
            }
        }

        public void AssertStageCompiles(TranslatedGlslStage stage, string label)
        {
            uint shader = CompileStage(stage, label);
            _glDeleteShader(shader);
        }

        public void AssertGraphicsProgramCompilesAndLinks(TranslatedGraphicsProgram program, string label)
        {
            var shaders = new List<uint> { CompileStage(program.Vertex, $"{label} [VS]") };
            if (program.TessControl != null) shaders.Add(CompileStage(program.TessControl, $"{label} [TCS]"));
            if (program.TessEvaluation != null) shaders.Add(CompileStage(program.TessEvaluation, $"{label} [TES]"));
            if (program.Geometry != null) shaders.Add(CompileStage(program.Geometry, $"{label} [GS]"));
            if (program.Fragment != null) shaders.Add(CompileStage(program.Fragment, $"{label} [PS]"));
            LinkAndVerify(shaders, label);
        }

        public void AssertComputeProgramCompilesAndLinks(TranslatedComputeProgram program, string label)
        {
            uint cs = CompileStage(program.Compute, $"{label} [CS]");
            LinkAndVerify([cs], label);
        }

        public void ExecuteComputeOnGpu(
            TranslatedComputeProgram program,
            uint groupsX,
            uint groupsY,
            uint groupsZ,
            DxbcComputeResourceBindings bindings,
            string label)
        {
            uint cs = CompileStage(program.Compute, $"{label} [CS]");
            uint prog = _glCreateProgram();
            var createdBuffers = new List<uint>();
            var createdTextures = new List<uint>();
            var outBuffersToRead = new List<(uint BufferId, byte[] Dest)>();
            var outTexturesToRead = new List<(uint TexId, uint Target, DxbcComputeTextureData Dest)>();

            try
            {
                _glAttachShader(prog, cs);
                _glLinkProgram(prog);
                _glGetProgramiv(prog, GlLinkStatus, out int status);
                if (status == 0)
                {
                    _glGetProgramiv(prog, GlInfoLogLength, out int logLen);
                    var logBuf = new byte[Math.Max(1, logLen)];
                    _glGetProgramInfoLog(prog, logBuf.Length, out int written, logBuf);
                    Assert.Fail($"GLSL link failed for {label}:\n{Encoding.UTF8.GetString(logBuf, 0, Math.Max(0, written))}");
                }

                _glUseProgram(prog);

                // Bind UBOs
                foreach (var ubo in program.UniformBuffers)
                {
                    if (bindings.ConstantBuffers == null || !bindings.ConstantBuffers.TryGetValue(ubo.DxbcSlot, out var data))
                        continue;
                    uint[] id = new uint[1];
                    _glGenBuffers(1, id);
                    createdBuffers.Add(id[0]);
                    _glBindBuffer(GlUniformBuffer, id[0]);
                    int size = Math.Max(data.Length, ubo.Vec4Count * 16);
                    var padded = new byte[size];
                    Buffer.BlockCopy(data, 0, padded, 0, data.Length);
                    var h = GCHandle.Alloc(padded, GCHandleType.Pinned);
                    try { _glBufferData(GlUniformBuffer, padded.Length, h.AddrOfPinnedObject(), GlDynamicCopy); }
                    finally { h.Free(); }
                    uint blockIdx = _glGetUniformBlockIndex(prog, ubo.GlslBlockName);
                    if (blockIdx != GlInvalidIndex)
                    {
                        _glUniformBlockBinding(prog, blockIdx, (uint)ubo.BindingPoint);
                    }
                    _glBindBufferBase(GlUniformBuffer, (uint)ubo.BindingPoint, id[0]);
                }

                // Bind output images (RWTexture2D / RWTexture2DArray) BEFORE input samplers so texture unit 0 isn't overwritten
                foreach (var img in program.Images)
                {
                    if (bindings.OutputTextures == null || !bindings.OutputTextures.TryGetValue(img.DxbcUavSlot, out var tex))
                        continue;
                    uint[] id = new uint[1];
                    _glGenTextures(1, id);
                    createdTextures.Add(id[0]);
                    bool isArray = img.Dimension == DxbcResourceDimension.Texture2DArray || tex.ArraySize > 1;
                    uint target = isArray ? GlTexture2DArray : GlTexture2D;
                    (uint internalFmt, _, _) = ToGlFormat(tex.Format);
                    _glBindTexture(target, id[0]);
                    if (isArray)
                        _glTexStorage3D(target, 1, internalFmt, tex.Width, tex.Height, tex.ArraySize);
                    else
                        _glTexStorage2D(target, 1, internalFmt, tex.Width, tex.Height);
                    _glBindImageTexture((uint)img.ImageUnit, id[0], 0, (byte)(isArray ? 1 : 0), 0, GlReadWrite, internalFmt);
                    outTexturesToRead.Add((id[0], target, tex));
                }

                // Bind input textures
                foreach (var samp in program.CombinedSamplers)
                {
                    if (bindings.InputTextures == null || !bindings.InputTextures.TryGetValue(samp.TextureSlot, out var tex))
                        continue;
                    uint[] id = new uint[1];
                    _glGenTextures(1, id);
                    createdTextures.Add(id[0]);
                    _glActiveTexture(GlTexture0 + (uint)samp.TextureUnit);
                    _glBindTexture(GlTexture2D, id[0]);
                    (uint internalFmt, uint pixelFmt, uint pixelType) = ToGlFormat(tex.Format);
                    _glTexStorage2D(GlTexture2D, 1, internalFmt, tex.Width, tex.Height);
                    var h = GCHandle.Alloc(tex.Pixels, GCHandleType.Pinned);
                    try { _glTexSubImage2D(GlTexture2D, 0, 0, 0, tex.Width, tex.Height, pixelFmt, pixelType, h.AddrOfPinnedObject()); }
                    finally { h.Free(); }
                    int filter = bindings.Samplers != null && bindings.Samplers.TryGetValue(samp.SamplerSlot, out var ss) && ss.FilterMode > 0
                        ? GlLinear : GlNearest;
                    _glTexParameteri(GlTexture2D, GlTextureMinFilter, filter);
                    _glTexParameteri(GlTexture2D, GlTextureMagFilter, filter);
                    _glTexParameteri(GlTexture2D, GlTextureWrapS, GlClampToEdge);
                    _glTexParameteri(GlTexture2D, GlTextureWrapT, GlClampToEdge);
                    int loc = _glGetUniformLocation(prog, samp.GlslUniformName);
                    if (loc >= 0) _glUniform1i(loc, samp.TextureUnit);
                }

                // Bind storage buffers (SRV + UAV)
                foreach (var sb in program.StorageBuffers)
                {
                    DxbcComputeBufferData? buf = null;
                    if (sb.IsUnorderedAccess)
                        bindings.OutputBuffers?.TryGetValue(sb.DxbcSlot, out buf);
                    else
                        bindings.InputBuffers?.TryGetValue(sb.DxbcSlot, out buf);
                    if (buf == null) continue;

                    uint[] id = new uint[1];
                    _glGenBuffers(1, id);
                    createdBuffers.Add(id[0]);
                    _glBindBuffer(GlShaderStorageBuffer, id[0]);
                    var h = GCHandle.Alloc(buf.Data, GCHandleType.Pinned);
                    try { _glBufferData(GlShaderStorageBuffer, buf.Data.Length, h.AddrOfPinnedObject(), GlDynamicCopy); }
                    finally { h.Free(); }
                    _glBindBufferBase(GlShaderStorageBuffer, (uint)sb.BindingPoint, id[0]);
                    if (sb.IsUnorderedAccess) outBuffersToRead.Add((id[0], buf.Data));
                }

                _glDispatchCompute(groupsX, groupsY, groupsZ);
                _glMemoryBarrier(GlAllBarrierBits);
                _glFinish();
                Assert.Equal(0u, _glGetError());

                foreach (var (bufId, dest) in outBuffersToRead)
                {
                    _glBindBuffer(GlShaderStorageBuffer, bufId);
                    var h = GCHandle.Alloc(dest, GCHandleType.Pinned);
                    try { _glGetBufferSubData(GlShaderStorageBuffer, 0, dest.Length, h.AddrOfPinnedObject()); }
                    finally { h.Free(); }
                }

                foreach (var (texId, target, dest) in outTexturesToRead)
                {
                    (_, uint pixelFmt, uint pixelType) = ToGlFormat(dest.Format);
                    _glBindTexture(target, texId);
                    var h = GCHandle.Alloc(dest.Pixels, GCHandleType.Pinned);
                    try { _glGetTexImage(target, 0, pixelFmt, pixelType, h.AddrOfPinnedObject()); }
                    finally { h.Free(); }
                }

                Assert.Equal(0u, _glGetError());
            }
            finally
            {
                _glUseProgram(0);
                if (createdBuffers.Count > 0) _glDeleteBuffers(createdBuffers.Count, createdBuffers.ToArray());
                if (createdTextures.Count > 0) _glDeleteTextures(createdTextures.Count, createdTextures.ToArray());
                _glDeleteProgram(prog);
                _glDeleteShader(cs);
            }
        }

        private static (uint InternalFormat, uint PixelFormat, uint PixelType) ToGlFormat(DxbcImageFormat format) => format switch
        {
            DxbcImageFormat.Rgba8Unorm => (GlRgba8, GlRgba, GlUnsignedByte),
            DxbcImageFormat.Rgba16Float => (GlRgba16F, GlRgba, GlHalfFloat),
            DxbcImageFormat.Rgba32Float => (GlRgba32F, GlRgba, GlFloat),
            _ => throw new NotSupportedException($"Test helper does not map format {format}.")
        };

        private uint CompileStage(TranslatedGlslStage stage, string label)
        {
            uint glType = stage.Stage switch
            {
                DxbcShaderStage.Vertex => GlVertexShader,
                DxbcShaderStage.Pixel => GlFragmentShader,
                DxbcShaderStage.Geometry => GlGeometryShader,
                DxbcShaderStage.Hull => GlTessControlShader,
                DxbcShaderStage.Domain => GlTessEvaluationShader,
                DxbcShaderStage.Compute => GlComputeShader,
                _ => throw new ArgumentOutOfRangeException(nameof(stage))
            };
            uint shader = _glCreateShader(glType);
            var bytes = Encoding.UTF8.GetBytes(stage.GlslSource);
            var handle = GCHandle.Alloc(bytes, GCHandleType.Pinned);
            try
            {
                _glShaderSource(shader, 1, [handle.AddrOfPinnedObject()], [bytes.Length]);
            }
            finally
            {
                handle.Free();
            }
            _glCompileShader(shader);
            _glGetShaderiv(shader, GlCompileStatus, out int status);
            if (status == 0)
            {
                _glGetShaderiv(shader, GlInfoLogLength, out int logLen);
                var logBuf = new byte[Math.Max(1, logLen)];
                _glGetShaderInfoLog(shader, logBuf.Length, out int written, logBuf);
                string log = Encoding.UTF8.GetString(logBuf, 0, Math.Max(0, written));
                _glDeleteShader(shader);
                Assert.Fail($"GLSL compile failed for {label}:\n{log}\n--- SOURCE ---\n{stage.GlslSource}");
            }
            return shader;
        }

        private void LinkAndVerify(List<uint> shaders, string label)
        {
            uint prog = _glCreateProgram();
            try
            {
                foreach (uint s in shaders) _glAttachShader(prog, s);
                _glLinkProgram(prog);
                _glGetProgramiv(prog, GlLinkStatus, out int status);
                if (status == 0)
                {
                    _glGetProgramiv(prog, GlInfoLogLength, out int logLen);
                    var logBuf = new byte[Math.Max(1, logLen)];
                    _glGetProgramInfoLog(prog, logBuf.Length, out int written, logBuf);
                    string log = Encoding.UTF8.GetString(logBuf, 0, Math.Max(0, written));
                    Assert.Fail($"GLSL link failed for {label}:\n{log}");
                }
            }
            finally
            {
                _glDeleteProgram(prog);
                foreach (uint s in shaders) _glDeleteShader(s);
            }
        }

        public void Dispose()
        {
            eglMakeCurrent(_display, 0, 0, 0);
            eglDestroyContext(_display, _context);
            eglTerminate(_display);
        }
    }

    private static class SyntheticDxbcBuilder
    {
        public static byte[] BuildMatchingVertexShaderForPixelInputs(IReadOnlyList<DxbcSignatureElement> psInputs)
        {
            var outputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
            uint nextReg = 1;
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(0, 0, 0, 0x3F800000u)]);

            foreach (var inp in psInputs)
            {
                if (inp.SystemValue is DxbcSystemValue.Position or DxbcSystemValue.IsFrontFace or DxbcSystemValue.PrimitiveId or DxbcSystemValue.SampleIndex)
                    continue;
                uint reg = inp.Register == 0 ? nextReg++ : inp.Register;
                if (outputs.All(o => o.Register != reg))
                {
                    outputs.Add(new(inp.SemanticName, inp.SemanticIndex, DxbcSystemValue.Undefined, inp.ComponentType, reg, 0xF));
                    EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, reg, 0xF)]);
                    EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, reg, 0xF), OpImm4(0, 0, 0, 0)]);
                }
            }

            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, [], outputs, body);
        }

        public static byte[] BuildStandardUvVertexShader()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildVertexShaderWithLayerOutput()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3),
                new("SV_RenderTargetArrayIndex", 0, DxbcSystemValue.RenderTargetArrayIndex, DxbcComponentType.UInt32, 2, 0x1)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 2, 0x1), (uint)DxbcSystemValue.RenderTargetArrayIndex]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.FtoI, 0, [OpReg(DxbcOperandType.Output, 2, 0x1), OpCbSrc(0, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildSolidColorPixelShader()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(0x3F800000u, 0, 0, 0x3F800000u)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildLayerPixelShader()
        {
            var inputs = new List<SigSpec> { new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3) };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            for (uint i = 0; i < 3; i++)
                EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, i), 0x5555u]);
            for (uint i = 0; i < 2; i++)
                EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, i)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            foreach (var (texture, sampler, mask) in new[] { (0u, 0u, 1u), (1u, 0u, 2u), (1u, 1u, 4u) })
                EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Output, 0, (byte)mask), OpSrc(DxbcOperandType.Input, 1),
                    OpSrc(DxbcOperandType.Resource, texture), OpSimple(DxbcOperandType.Sampler, sampler)]);
            EmitInst(body, DxbcOpcode.SampleD, 0, [OpReg(DxbcOperandType.Output, 0, 8), OpSrc(DxbcOperandType.Input, 1),
                OpSrc(DxbcOperandType.Resource, 2), OpSimple(DxbcOperandType.Sampler, 0),
                OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Input, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildDivisionPixelShader(bool discard)
        {
            var inputs = new List<SigSpec> { new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3) };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Div, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSrcSelect(DxbcOperandType.Input, 1, 0), OpSrcSelect(DxbcOperandType.Input, 1, 1)]);
            if (discard)
                EmitInst(body, DxbcOpcode.Discard, 1u << 7, [OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildSampleQueryShader()
        {
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2DMultisample | (4u << 5), [OpSimple(DxbcOperandType.Resource, 1), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            for (uint i = 0; i < 2; i++)
            {
                EmitInst(body, DxbcOpcode.SampleInfo, 0, [OpReg(DxbcOperandType.Output, 0, (byte)(1 << (int)i)), OpSrc(DxbcOperandType.Resource, i)]);
                EmitInst(body, DxbcOpcode.SamplePos, 0, [OpReg(DxbcOperandType.Output, 0, (byte)(4 << (int)i)), OpSrc(DxbcOperandType.Resource, i), OpImm1(0)]);
            }
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, [], outputs, body);
        }

        public static byte[] BuildTextureSumShader(int count, bool fetchLast = false)
        {
            var inputs = new List<SigSpec> { new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3) };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            for (uint i = 0; i < count; i++)
                EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, i), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm4(0, 0, 0, 0)]);
            for (uint i = 0; i < count; i++)
            {
                if (fetchLast && i == count - 1)
                    EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpImm4(0, 0, 0, 0), OpSrc(DxbcOperandType.Resource, i)]);
                else
                    EmitInst(body, DxbcOpcode.Sample, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Input, 1),
                        OpSrc(DxbcOperandType.Resource, i), OpSimple(DxbcOperandType.Sampler, 0)]);
                EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1)]);
            }
            uint scale = BitConverter.SingleToUInt32Bits(1f / count);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpImm4(scale, scale, scale, scale)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildPixelShaderWithUnusedBuffers()
        {
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 1, [OpCb(3, 8)]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(6, 1)]);
            EmitInst(body, DxbcOpcode.DclResourceRaw, 0, [OpSimple(DxbcOperandType.Resource, 2)]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 7), 4u]);
            EmitInst(body, DxbcOpcode.DclUavRaw, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 1)]);
            EmitInst(body, DxbcOpcode.DclUavTyped, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.UnorderedAccessView, 2), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            body.AddRange([DxbcOpcode.CustomData | (3u << 11), 6u, 0u, 0u, 0u, 0u]);

            var cb = OpCbSrc(3, 0);
            uint[] indexed = [cb[0] | (2u << 25), cb[1], .. OpCbSrc(6, 0)];
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xE), indexed]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Output, 0, 1), OpImm1(0), OpImm1(0), OpSrc(DxbcOperandType.Resource, 7)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, [], outputs, body);
        }

        public static byte[] BuildRichFeaturePixelShader()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF),
                new("SV_Target", 1, DxbcSystemValue.Target, DxbcComponentType.Float32, 1, 0xF),
                new("SV_Depth", 0, DxbcSystemValue.Depth, DxbcComponentType.Float32, 0xFFFFFFFFu, 0x1)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 2)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 1), 4u]);
            EmitInst(body, DxbcOpcode.DclSampler, 1u /* comparison */, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Linear, [OpReg(DxbcOperandType.Input, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0xF)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpScalarNoIndex(DxbcOperandType.OutputDepth)]);

            // sample_c_lz r0.x, v1.xyxx, t0.xxxx, s0, l(0.5)
            EmitInst(body, DxbcOpcode.SampleCLz, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSrc(DxbcOperandType.Input, 1), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(0x3F000000u)]);
            // ld_structured r1.x, l(0), l(0), t1.xxxx
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 1, 1), OpImm1(0), OpImm1(0), OpSrc(DxbcOperandType.Resource, 1)]);
            // f16tof32 r1.y, r1.x
            EmitInst(body, DxbcOpcode.F16toF32, 0, [OpReg(DxbcOperandType.Temp, 1, 2), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            // lt r2.x, r0.x, l(0.0)
            EmitInst(body, DxbcOpcode.Lt, 0, [OpReg(DxbcOperandType.Temp, 2, 1), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpImm1(0)]);
            // discard_nz r2.x
            EmitInst(body, DxbcOpcode.Discard, 1u << 7 /* bit 18 - 11 */, [OpSrcSelect(DxbcOperandType.Temp, 2, 0)]);
            // mov o0, r0.xxxx; mov o1, r1.yyyy; mov oDepth, l(0.5)
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 1, 1)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpScalarNoIndex(DxbcOperandType.OutputDepth), OpImm1(0x3F000000u)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildBokehCollectPixelShader()
        {
            var inputs = new List<SigSpec> { new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF) };
            var outputs = new List<SigSpec> { new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF) };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.DclUavStructured, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 1), 28u]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.ImmAtomicAlloc, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSimple(DxbcOperandType.UnorderedAccessView, 1)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 1, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpImm1(0), OpImm4(0x3F800000u, 0, 0, 0x3F800000u)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpImm4(0, 0, 0, 0x3F800000u)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildPointToQuadGeometryShader()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclGsInputPrimitive, (uint)DxbcPrimitiveTopologyType.Point, []);
            EmitInst(body, DxbcOpcode.DclGsOutputPrimitiveTopology, (uint)DxbcOutputTopology.TriangleStrip, []);
            EmitInst(body, DxbcOpcode.DclMaxOutputVertexCount, 0, [4u]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpInput2D(0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpInput2D(0, 1)]);
            EmitInst(body, DxbcOpcode.Emit, 0, []);
            EmitInst(body, DxbcOpcode.Cut, 0, []);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Geometry, 4, 0, inputs, outputs, body);
        }

        public static byte[] BuildImageScaleComputeShader()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [4u, 4u, 1u]);
            EmitInst(body, DxbcOpcode.DclConstantBuffer, 0, [OpCb(0, 1)]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclUavTyped, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), 0x5555u]);

            // mov r0.xy, vThreadID.xy; mov r0.zw, l(0,0,0,0)
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 0x3), OpSystemVec(DxbcOperandType.InputThreadId)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 0xC), OpImm4(0, 0, 0, 0)]);
            // ld r1.xyzw, r0.xyzw, t0.xyzw
            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Resource, 0)]);
            // mul r1.xyzw, r1.xyzw, cb0[0].xyzw
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpSrc(DxbcOperandType.Temp, 1), OpCbSrc(0, 0)]);
            // store_uav_typed u0.xyzw, r0.xyyy, r1.xyzw
            EmitInst(body, DxbcOpcode.StoreUavTyped, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrc(DxbcOperandType.Temp, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildTgsmHistogramComputeShader()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [16u, 1u, 1u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), 4u]);
            EmitInst(body, DxbcOpcode.DclUavStructured, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), 4u]);
            EmitInst(body, DxbcOpcode.DclTgsmStructured, 0, [OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), 4u, 16u]);

            // store_structured g0.x, vThreadIDInGroup.x, l(0), l(0)
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.ThreadGroupSharedMemory, 0, 1), OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0), OpImm1(0), OpImm1(0)]);
            // sync_g_t (controls = 3)
            EmitInst(body, DxbcOpcode.Sync, 3u, []);
            // ld_structured r0.x, vThreadID.x, l(0), t0.xxxx
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSystemVecSelect(DxbcOperandType.InputThreadId, 0), OpImm1(0), OpSrc(DxbcOperandType.Resource, 0)]);
            // and r0.x, r0.x, l(3); mov r0.y, l(0)
            EmitInst(body, DxbcOpcode.And, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpImm1(3)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpImm1(0)]);
            // atomic_iadd g0, r0.xy, l(1)
            EmitInst(body, DxbcOpcode.AtomicIAdd, 0, [OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), OpSrc(DxbcOperandType.Temp, 0), OpImm1(1)]);
            // sync_g_t
            EmitInst(body, DxbcOpcode.Sync, 3u, []);
            // ult r1.x, vThreadIDInGroup.x, l(4)
            EmitInst(body, DxbcOpcode.ULt, 0, [OpReg(DxbcOperandType.Temp, 1, 1), OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0), OpImm1(4)]);
            // if_nz r1.x
            EmitInst(body, DxbcOpcode.If, 1u << 7, [OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            // ld_structured r1.y, vThreadIDInGroup.x, l(0), g0.xxxx
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 1, 2), OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0), OpImm1(0), OpSrcSelect(DxbcOperandType.ThreadGroupSharedMemory, 0, 0)]);
            // mov r0.x, vThreadIDInGroup.x; mov r0.y, l(0)
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpImm1(0)]);
            // atomic_iadd u0, r0.xy, r1.y
            EmitInst(body, DxbcOpcode.AtomicIAdd, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpSrc(DxbcOperandType.Temp, 0), OpSrcSelect(DxbcOperandType.Temp, 1, 1)]);
            EmitInst(body, DxbcOpcode.EndIf, 0, []);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildLoopAndBitOpsComputeShader()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [8u, 1u, 1u]);
            EmitInst(body, DxbcOpcode.DclUavStructured, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), 4u]);

            // r0.x = sum = 0; r0.y = k = 1; r0.z = limit = vThreadID.x + 1
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpImm1(0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpImm1(1)]);
            EmitInst(body, DxbcOpcode.IAdd, 0, [OpReg(DxbcOperandType.Temp, 0, 4), OpSystemVecSelect(DxbcOperandType.InputThreadId, 0), OpImm1(1)]);
            EmitInst(body, DxbcOpcode.Loop, 0, []);
            // ult r1.x, r0.z, r0.y  (limit < k => break)
            EmitInst(body, DxbcOpcode.ULt, 0, [OpReg(DxbcOperandType.Temp, 1, 1), OpSrcSelect(DxbcOperandType.Temp, 0, 2), OpSrcSelect(DxbcOperandType.Temp, 0, 1)]);
            EmitInst(body, DxbcOpcode.BreakC, 1u << 7, [OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            EmitInst(body, DxbcOpcode.IAdd, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSrcSelect(DxbcOperandType.Temp, 0, 0), OpSrcSelect(DxbcOperandType.Temp, 0, 1)]);
            EmitInst(body, DxbcOpcode.IAdd, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpSrcSelect(DxbcOperandType.Temp, 0, 1), OpImm1(1)]);
            EmitInst(body, DxbcOpcode.EndLoop, 0, []);
            // bfi r0.x, l(1), l(16), l(1), r0.x
            EmitInst(body, DxbcOpcode.Bfi, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpImm1(1), OpImm1(16), OpImm1(1), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpSystemVecSelect(DxbcOperandType.InputThreadId, 0), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildTriangleHullShader()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var patch = new List<SigSpec>
            {
                new("SV_TessFactor", 0, DxbcSystemValue.FinalTriEdgeTessFactor, DxbcComponentType.Float32, 0, 0x1),
                new("SV_TessFactor", 1, DxbcSystemValue.FinalTriEdgeTessFactor, DxbcComponentType.Float32, 1, 0x1),
                new("SV_TessFactor", 2, DxbcSystemValue.FinalTriEdgeTessFactor, DxbcComponentType.Float32, 2, 0x1),
                new("SV_InsideTessFactor", 0, DxbcSystemValue.FinalTriInsideTessFactor, DxbcComponentType.Float32, 3, 0x1)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.HsDecls, 0, []);
            EmitInst(body, DxbcOpcode.DclInputControlPointCount, 3u, []);
            EmitInst(body, DxbcOpcode.DclOutputControlPointCount, 3u, []);
            EmitInst(body, DxbcOpcode.DclTessDomain, (uint)DxbcTessellatorDomain.Triangle, []);
            EmitInst(body, DxbcOpcode.DclTessPartitioning, (uint)DxbcTessellatorPartitioning.Integer, []);
            EmitInst(body, DxbcOpcode.DclTessOutputPrimitive, (uint)DxbcTessellatorOutputPrimitive.TriangleCw, []);
            EmitInst(body, DxbcOpcode.HsForkPhase, 0, []);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 1), OpImm1(0x40000000u)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 1), OpImm1(0x40000000u)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 1), OpImm1(0x40000000u)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 3, 1), OpImm1(0x40000000u)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Hull, 5, 0, inputs, outputs, body, patch);
        }

        public static byte[] BuildTriangleDomainShader()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 1, 0x3)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.DclInputControlPointCount, 3u, []);
            EmitInst(body, DxbcOpcode.DclTessDomain, (uint)DxbcTessellatorDomain.Triangle, []);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x3)]);
            // r0 = vicp[0][0] * vDomain.x + vicp[1][0] * vDomain.y + vicp[2][0] * vDomain.z
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpInputCp(0, 0), OpSystemVecSelect(DxbcOperandType.InputDomainPoint, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpInputCp(1, 0), OpSystemVecSelect(DxbcOperandType.InputDomainPoint, 1), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mad, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpInputCp(2, 0), OpSystemVecSelect(DxbcOperandType.InputDomainPoint, 2), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x3), OpInputCp(0, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Domain, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildTextureArraySampleComputeShader()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [2u, 2u, 2u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclSampler, 0, [OpSimple(DxbcOperandType.Sampler, 0)]);
            EmitInst(body, DxbcOpcode.DclUavTyped, (uint)DxbcResourceDimension.Texture2DArray, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), 0x5555u]);

            // sample_l r0.xyzw, l(0.5, 0.5, 0.0, 0.0), t0.xyzw, s0, l(0.0)
            EmitInst(body, DxbcOpcode.SampleL, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpImm4(0x3F000000u, 0x3F000000u, 0, 0), OpSrc(DxbcOperandType.Resource, 0), OpSimple(DxbcOperandType.Sampler, 0), OpImm1(0)]);
            // utof r1.x, vThreadID.z; add r1.x, r1.x, l(1.0); mul r1.x, r1.x, l(0.5)
            EmitInst(body, DxbcOpcode.UtoF, 0, [OpReg(DxbcOperandType.Temp, 1, 1), OpSystemVecSelect(DxbcOperandType.InputThreadId, 2)]);
            EmitInst(body, DxbcOpcode.Add, 0, [OpReg(DxbcOperandType.Temp, 1, 1), OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpImm1(0x3F800000u)]);
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 1, 1), OpSrcSelect(DxbcOperandType.Temp, 1, 0), OpImm1(0x3F000000u)]);
            // mul r0.xyzw, r0.xyzw, r1.xxxx
            EmitInst(body, DxbcOpcode.Mul, 0, [OpReg(DxbcOperandType.Temp, 0, 0xF), OpSrc(DxbcOperandType.Temp, 0), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            // store_uav_typed u0.xyzw, vThreadID.xyzx, r0.xyzw
            EmitInst(body, DxbcOpcode.StoreUavTyped, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 0xF), OpSystemVec(DxbcOperandType.InputThreadId), OpSrc(DxbcOperandType.Temp, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildSignedAtomicMinMaxComputeShader()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [8u, 1u, 1u]);
            EmitInst(body, DxbcOpcode.DclResourceStructured, 0, [OpSimple(DxbcOperandType.Resource, 0), 4u]);
            EmitInst(body, DxbcOpcode.DclUavStructured, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), 4u]);
            EmitInst(body, DxbcOpcode.DclTgsmStructured, 0, [OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), 4u, 2u]);

            // if (vThreadIDInGroup.x == 0) { g0[0] = 10; g0[1] = -500; }
            EmitInst(body, DxbcOpcode.If, 0 /* if_z */, [OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.ThreadGroupSharedMemory, 0, 1), OpImm1(0), OpImm1(0), OpImm1(10u)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.ThreadGroupSharedMemory, 0, 1), OpImm1(1), OpImm1(0), OpImm1(unchecked((uint)-500))]);
            EmitInst(body, DxbcOpcode.EndIf, 0, []);
            EmitInst(body, DxbcOpcode.Sync, 3u, []);

            // r0.x = t0[vThreadID.x]
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSystemVecSelect(DxbcOperandType.InputThreadId, 0), OpImm1(0), OpSrcSelect(DxbcOperandType.Resource, 0, 0)]);
            // r1 = (0, 0, 1, 0)
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 1, 0xF), OpImm4(0, 0, 1, 0)]);
            // SSBO: atomic_imin u0[0], r0.x; atomic_imax u0[1], r0.x
            EmitInst(body, DxbcOpcode.AtomicIMin, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpSrc(DxbcOperandType.Temp, 1), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Temp, 2, 0xF), OpImm4(1, 0, 0, 0)]);
            EmitInst(body, DxbcOpcode.AtomicIMax, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), OpSrc(DxbcOperandType.Temp, 2), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            // TGSM: imm_atomic_imin r0.y, g0[0], r0.x; imm_atomic_imax r0.z, g0[1], r0.x
            EmitInst(body, DxbcOpcode.ImmAtomicIMin, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), OpSrc(DxbcOperandType.Temp, 1), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.ImmAtomicIMax, 0, [OpReg(DxbcOperandType.Temp, 0, 4), OpSimple(DxbcOperandType.ThreadGroupSharedMemory, 0), OpSrc(DxbcOperandType.Temp, 2), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Sync, 3u, []);

            // if (vThreadIDInGroup.x == 0) { u0[2] = g0[0]; u0[3] = g0[1]; }
            EmitInst(body, DxbcOpcode.If, 0 /* if_z */, [OpSystemVecSelect(DxbcOperandType.InputThreadIdInGroup, 0)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpImm1(0), OpImm1(0), OpSrcSelect(DxbcOperandType.ThreadGroupSharedMemory, 0, 0)]);
            EmitInst(body, DxbcOpcode.LdStructured, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpImm1(1), OpImm1(0), OpSrcSelect(DxbcOperandType.ThreadGroupSharedMemory, 0, 0)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(2), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(3), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 0, 1)]);
            EmitInst(body, DxbcOpcode.EndIf, 0, []);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildVertexShaderWithFlatAndLayerOutput()
        {
            var inputs = new List<SigSpec>
            {
                new("POSITION", 0, DxbcSystemValue.Undefined, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.UInt32, 1, 0x1)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.UInt32, 1, 0x1),
                new("SV_RenderTargetArrayIndex", 0, DxbcSystemValue.RenderTargetArrayIndex, DxbcComponentType.UInt32, 2, 0x1)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.DclInput, 0, [OpReg(DxbcOperandType.Input, 1, 0x1)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x1)]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 2, 0x1), (uint)DxbcSystemValue.RenderTargetArrayIndex]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrc(DxbcOperandType.Input, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x1), OpSrcSelect(DxbcOperandType.Input, 1, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 2, 0x1), OpSrcSelect(DxbcOperandType.Input, 1, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Vertex, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildFlatPassThroughGeometryShader()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.UInt32, 1, 0x1)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.UInt32, 1, 0x1)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclGsInputPrimitive, (uint)DxbcPrimitiveTopologyType.Triangle, []);
            EmitInst(body, DxbcOpcode.DclGsOutputPrimitiveTopology, (uint)DxbcOutputTopology.TriangleStrip, []);
            EmitInst(body, DxbcOpcode.DclMaxOutputVertexCount, 0, [3u]);
            EmitInst(body, DxbcOpcode.DclOutputSiv, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), (uint)DxbcSystemValue.Position]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 1, 0x1)]);
            for (uint v = 0; v < 3; v++)
            {
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpInput2D(v, 0)]);
                EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 1, 0x1), OpInput2D(v, 1)]);
                EmitInst(body, DxbcOpcode.Emit, 0, []);
            }
            EmitInst(body, DxbcOpcode.Cut, 0, []);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Geometry, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildFlatInputPixelShader()
        {
            var inputs = new List<SigSpec>
            {
                new("SV_Position", 0, DxbcSystemValue.Position, DxbcComponentType.Float32, 0, 0xF),
                new("TEXCOORD", 0, DxbcSystemValue.Undefined, DxbcComponentType.UInt32, 1, 0x1)
            };
            var outputs = new List<SigSpec>
            {
                new("SV_Target", 0, DxbcSystemValue.Target, DxbcComponentType.Float32, 0, 0xF)
            };
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [1u]);
            EmitInst(body, DxbcOpcode.DclInputPs, (uint)DxbcInterpolationMode.Constant, [OpReg(DxbcOperandType.Input, 1, 0x1)]);
            EmitInst(body, DxbcOpcode.DclOutput, 0, [OpReg(DxbcOperandType.Output, 0, 0xF)]);
            EmitInst(body, DxbcOpcode.UtoF, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpSrcSelect(DxbcOperandType.Input, 1, 0)]);
            EmitInst(body, DxbcOpcode.Mov, 0, [OpReg(DxbcOperandType.Output, 0, 0xF), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Pixel, 5, 0, inputs, outputs, body);
        }

        public static byte[] BuildComputeWithCustomDecl(uint opcode, uint controls, object[] parts)
        {
            var body = new List<uint>();
            EmitInst(body, opcode, controls, parts);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildMalformedControlFlowCompute(string kind)
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [1u, 1u, 1u]);
            switch (kind)
            {
                case "orphan_endif":
                    EmitInst(body, DxbcOpcode.EndIf, 0, []);
                    break;
                case "dup_else":
                    EmitInst(body, DxbcOpcode.If, 0, [OpImm1(1)]);
                    EmitInst(body, DxbcOpcode.Else, 0, []);
                    EmitInst(body, DxbcOpcode.Else, 0, []);
                    EmitInst(body, DxbcOpcode.EndIf, 0, []);
                    break;
                case "unclosed_if":
                    EmitInst(body, DxbcOpcode.If, 0, [OpImm1(1)]);
                    break;
                case "endloop_on_switch":
                    EmitInst(body, DxbcOpcode.Switch, 0, [OpImm1(0)]);
                    EmitInst(body, DxbcOpcode.EndLoop, 0, []);
                    break;
                case "case_outside_switch":
                    EmitInst(body, DxbcOpcode.Case, 0, [OpImm1(0)]);
                    break;
                case "continue_in_switch":
                    EmitInst(body, DxbcOpcode.Switch, 0, [OpImm1(0)]);
                    EmitInst(body, DxbcOpcode.Case, 0, [OpImm1(0)]);
                    EmitInst(body, DxbcOpcode.Continue, 0, []);
                    EmitInst(body, DxbcOpcode.EndSwitch, 0, []);
                    break;
            }
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildNullResourceAndBitPreservingMovcSwapcComputeShader()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [3u]);
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [1u, 1u, 1u]);
            EmitInst(body, DxbcOpcode.DclResource, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.Resource, 0), 0x5555u]);
            EmitInst(body, DxbcOpcode.DclUavStructured, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), 4u]);
            EmitInst(body, DxbcOpcode.DclUavTyped, (uint)DxbcResourceDimension.Texture2D, [OpSimple(DxbcOperandType.UnorderedAccessView, 1), 0x5555u]);

            // Read unbound t0 -> r0.x (must yield 0), write unbound u1 (must be no-op)
            EmitInst(body, DxbcOpcode.Ld, 0, [OpReg(DxbcOperandType.Temp, 0, 1), OpImm4(0, 0, 0, 0), OpSrc(DxbcOperandType.Resource, 0)]);
            EmitInst(body, DxbcOpcode.StoreUavTyped, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 1, 0xF), OpImm4(0, 0, 0, 0), OpImm4(0, 0, 0, 0)]);
            // movc r0.y, l(1), l(0x7FC01234), l(0x80000001) -> preserves exact quiet NaN payload bits
            EmitInst(body, DxbcOpcode.MovC, 0, [OpReg(DxbcOperandType.Temp, 0, 2), OpImm1(1u), OpImm1(0x7FC01234u), OpImm1(0x80000001u)]);
            // swapc r1.x, r2.x, l(1), r0.y, l(0x80000001) -> r1.x = 0x80000001, r2.x = 0x7FC01234
            EmitInst(body, DxbcOpcode.SwapC, 0, [OpReg(DxbcOperandType.Temp, 1, 1), OpReg(DxbcOperandType.Temp, 2, 1), OpImm1(1u), OpSrcSelect(DxbcOperandType.Temp, 0, 1), OpImm1(0x80000001u)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(0), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(1), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 0, 1)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(2), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(3), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 2, 0)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static byte[] BuildNullDestCarryBorrowComputeShader()
        {
            var body = new List<uint>();
            EmitInst(body, DxbcOpcode.DclTemps, 0, [2u]);
            EmitInst(body, DxbcOpcode.DclThreadGroup, 0, [1u, 1u, 1u]);
            EmitInst(body, DxbcOpcode.DclUavStructured, 0, [OpSimple(DxbcOperandType.UnorderedAccessView, 0), 4u]);

            // uaddc null, r0.xy, l(0xFFFFFFFF, 1, 0, 0), l(2, 3, 0, 0) => carry = (1, 0)
            EmitInst(body, DxbcOpcode.UAddC, 0, [OpNull(), OpReg(DxbcOperandType.Temp, 0, 0x3), OpImm4(0xFFFFFFFFu, 1u, 0, 0), OpImm4(2u, 3u, 0, 0)]);
            // usubb null, r1.xy, l(1, 5, 0, 0), l(2, 3, 0, 0) => borrow = (1, 0)
            EmitInst(body, DxbcOpcode.USubB, 0, [OpNull(), OpReg(DxbcOperandType.Temp, 1, 0x3), OpImm4(1u, 5u, 0, 0), OpImm4(2u, 3u, 0, 0)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(0), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 0, 0)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(1), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 0, 1)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(2), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 1, 0)]);
            EmitInst(body, DxbcOpcode.StoreStructured, 0, [OpReg(DxbcOperandType.UnorderedAccessView, 0, 1), OpImm1(3), OpImm1(0), OpSrcSelect(DxbcOperandType.Temp, 1, 1)]);
            EmitInst(body, DxbcOpcode.Ret, 0, []);
            return Assemble(DxbcShaderStage.Compute, 5, 0, [], [], body);
        }

        public static uint[] OpSimplePublic(DxbcOperandType type, uint slot) => OpSimple(type, slot);

        private static uint[] OpNull() => [0u | ((uint)DxbcOperandType.Null << 12)];

        private static uint[] OpInputCp(uint cpIdx, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.InputControlPoint << 12) | (2u << 20), cpIdx, reg];

        private sealed record SigSpec(string Name, uint Index, DxbcSystemValue Sv, DxbcComponentType CompType, uint Register, byte Mask);

        private static uint[] OpReg(DxbcOperandType type, uint reg, byte mask) =>
            [2u | ((uint)mask << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrc(DxbcOperandType type, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSrcSelect(DxbcOperandType type, uint reg, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12) | (1u << 20), reg];

        private static uint[] OpSimple(DxbcOperandType type, uint slot) =>
            [0u | ((uint)type << 12) | (1u << 20), slot];

        private static uint[] OpScalarNoIndex(DxbcOperandType type) =>
            [1u | ((uint)type << 12)];

        private static uint[] OpSystemVec(DxbcOperandType type) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)type << 12)];

        private static uint[] OpSystemVecSelect(DxbcOperandType type, uint lane) =>
            [2u | (2u << 2) | (lane << 4) | ((uint)type << 12)];

        private static uint[] OpCb(uint slot, uint vecCount) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, vecCount];

        private static uint[] OpCbSrc(uint slot, uint index) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.ConstantBuffer << 12) | (2u << 20), slot, index];

        private static uint[] OpInput2D(uint vertexIdx, uint reg) =>
            [2u | (1u << 2) | (0xE4u << 4) | ((uint)DxbcOperandType.Input << 12) | (2u << 20), vertexIdx, reg];

        private static uint[] OpImm1(uint value) =>
            [1u | ((uint)DxbcOperandType.Immediate32 << 12), value];

        private static uint[] OpImm4(uint x, uint y, uint z, uint w) =>
            [2u | ((uint)DxbcOperandType.Immediate32 << 12), x, y, z, w];

        private static void EmitInst(List<uint> body, uint opcode, uint controls, params object[] parts)
        {
            var words = new List<uint> { 0u };
            foreach (var p in parts)
            {
                if (p is uint u) words.Add(u);
                else if (p is uint[] arr) words.AddRange(arr);
            }
            words[0] = (opcode & 0x7FFu) | ((controls & 0x1FFFu) << 11) | ((uint)words.Count << 24);
            body.AddRange(words);
        }

        private static byte[] Assemble(DxbcShaderStage stage, int major, int minor, List<SigSpec> inputs, List<SigSpec> outputs, List<uint> body, List<SigSpec>? patchConstants = null)
        {
            var chunks = new List<(string FourCc, byte[] Payload)>();
            if (inputs.Count > 0) chunks.Add(("ISGN", BuildSigChunk(inputs)));
            if (outputs.Count > 0) chunks.Add(("OSGN", BuildSigChunk(outputs)));
            if (patchConstants is { Count: > 0 }) chunks.Add(("PCSG", BuildSigChunk(patchConstants)));

            var shex = new byte[(2 + body.Count) * 4];
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(0), ((uint)stage << 16) | ((uint)major << 4) | (uint)minor);
            BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan(4), (uint)(2 + body.Count));
            for (int i = 0; i < body.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(shex.AsSpan((2 + i) * 4), body[i]);
            }
            chunks.Add((major >= 5 ? "SHEX" : "SHDR", shex));

            int headerSize = 32 + chunks.Count * 4;
            int totalSize = headerSize + chunks.Sum(c => 8 + c.Payload.Length);
            var result = new byte[totalSize];
            Encoding.ASCII.GetBytes("DXBC", result.AsSpan(0, 4));
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(20), 1u);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(24), (uint)totalSize);
            BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(28), (uint)chunks.Count);

            int cursor = headerSize;
            for (int i = 0; i < chunks.Count; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(32 + i * 4), (uint)cursor);
                Encoding.ASCII.GetBytes(chunks[i].FourCc, result.AsSpan(cursor, 4));
                BinaryPrimitives.WriteUInt32LittleEndian(result.AsSpan(cursor + 4), (uint)chunks[i].Payload.Length);
                chunks[i].Payload.CopyTo(result.AsSpan(cursor + 8));
                cursor += 8 + chunks[i].Payload.Length;
            }
            return result;
        }

        private static byte[] BuildSigChunk(List<SigSpec> specs)
        {
            var stringTable = new List<byte>();
            var offsets = new int[specs.Count];
            int entriesEnd = 8 + specs.Count * 24;
            for (int i = 0; i < specs.Count; i++)
            {
                offsets[i] = entriesEnd + stringTable.Count;
                stringTable.AddRange(Encoding.ASCII.GetBytes(specs[i].Name));
                stringTable.Add(0);
            }
            while ((entriesEnd + stringTable.Count) % 4 != 0) stringTable.Add(0);

            var data = new byte[entriesEnd + stringTable.Count];
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(0), (uint)specs.Count);
            BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(4), 8u);
            for (int i = 0; i < specs.Count; i++)
            {
                int pos = 8 + i * 24;
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 0), (uint)offsets[i]);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 4), specs[i].Index);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 8), (uint)specs[i].Sv);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 12), (uint)specs[i].CompType);
                BinaryPrimitives.WriteUInt32LittleEndian(data.AsSpan(pos + 16), specs[i].Register);
                data[pos + 20] = specs[i].Mask;
                data[pos + 21] = specs[i].Mask;
            }
            stringTable.CopyTo(data, entriesEnd);
            return data;
        }
    }
}
