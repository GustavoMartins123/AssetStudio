using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio.Shaders.SpirV;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class EglShaderSamplesTests
{
    [Fact]
    public void ManagedEmissionCoversEveryFixtureBeforeDriverValidation()
    {
        (string Name, byte[] Module)[] modules =
        [
            ("vert", ShaderSamples.Position()), ("frag", ShaderSamples.Colors()),
            ("comp", ShaderSamples.Kernel()), ("spec", ShaderSamples.Specialized()),
            ("workgroup", ShaderSamples.WorkgroupConstant()), ("early", ShaderSamples.EarlyReturns()),
            ("phi", FlowAndTextureTests.SwapChannels()), ("filters", FlowAndTextureTests.TwoFilters()),
            ("helpers", FlowAndTextureTests.TwoFilters(indirect: true)),
            ("shared", FlowAndTextureTests.FilteredImage(1, false, sharedSampler: true))
        ];
        var output = Environment.GetEnvironmentVariable("ASSETSTUDIO_EGL_CASES");
        if (output != null) Directory.CreateDirectory(output);
        var results = new List<object>();
        var queries = modules.SelectMany(m => Entries(m.Name, m.Module)).ToArray();
        Assert.Equal(12, queries.Length);
        foreach (var (name, query) in queries)
        {
            foreach (var target in Enum.GetValues<ShaderTarget>())
                Record(name, query, target.ToString(), query.Emit(target));
            var legacyEs = query.EmitGlslEs(GlslEsProfile.Es300);
            if (query.Entry.Stage == SpirvStage.Compute)
                Assert.Equal(ShaderStatus.Unsupported, legacyEs.Error!.Status);
            else
                Record(name, query, "Es300", legacyEs);
        }
        Assert.Equal(12 * 4 + 7, results.Count);
        var paint = GlslLayoutTests.Query(GlslLayoutTests.UniformColor());
        Record("uniform", paint, "Es300", paint.EmitGlslEs(GlslEsProfile.Es300));
        Record("uniform", paint, "Glsl", paint.Emit(ShaderTarget.Glsl));
        Record("uniform", paint, "GlslEs", paint.Emit(ShaderTarget.GlslEs));
        var natural = GlslLayoutTests.Query(GlslLayoutTests.Tail(8));
        Record("natural", natural, "Glsl", natural.Emit(ShaderTarget.Glsl));
        Record("natural", natural, "GlslEs", natural.Emit(ShaderTarget.GlslEs));
        var gap = GlslLayoutTests.Query(GlslLayoutTests.Tail(16));
        Record("gap", gap, "Glsl", gap.Emit(ShaderTarget.Glsl));
        var transform = GlslLayoutTests.Query(PreviewSpirvTransformTests.Transform());
        var tint = GlslLayoutTests.Query(PreviewSpirvTransformTests.Tint());
        Record("transform", transform, "Glsl", transform.Emit(ShaderTarget.Glsl));
        Record("tint", tint, "Glsl", tint.Emit(ShaderTarget.Glsl));
        if (output != null)
            File.WriteAllText(Path.Combine(output, "sources.json"), JsonSerializer.Serialize(new { schema = 1, results }));

        void Record(string name, ShaderQuery query, string profile, ShaderResult<GeneratedShader> result)
        {
            Assert.True(result.IsSuccess, result.Error?.ToString());
            var source = result.Value;
            Assert.NotEmpty(source.Text);
            var ext = query.Entry.Stage switch
            {
                SpirvStage.Vertex => "vert", SpirvStage.Fragment => "frag", SpirvStage.Compute => "comp",
                _ => throw new InvalidOperationException()
            };
            var file = $"{name}.{query.Entry.Name}.{profile}.{ext}";
            results.Add(new { file, entry = query.Entry.Name, stage = query.Entry.Stage.ToString(),
                source.Profile, source.EntryPoint, source.Bindings, query.Interface.Specializations });
            if (output != null) File.WriteAllText(Path.Combine(output, file), source.Text);
        }
    }

    private static IEnumerable<(string Name, ShaderQuery Query)> Entries(string name, byte[] module)
    {
        var program = SpirvProgram.Read(module).Value;
        foreach (var entry in program.Entries)
            yield return (name, program.Select(entry.Name, entry.Stage).Value);
    }
}
