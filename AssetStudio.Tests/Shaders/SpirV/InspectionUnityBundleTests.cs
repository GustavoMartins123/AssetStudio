using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Shaders.SpirV;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.Shaders.SpirV;

[Collection("ProjectCloseMemoryRelease")]
public sealed class InspectionUnityBundleTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData("2022.3.62f3-BuiltIn-Linear")]
    [InlineData("6000.0.85f2-BuiltIn-Linear")]
    [InlineData("6000.0.85f2-Urp-Linear")]
    public void RealUnityMaterialsExposePairedProgramsAndIsolatedDiagnostics(string fixture)
    {
        string bundle = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests",
            "Fixtures", "VisualReference", fixture, "visual_reference_scene.bundle");
        using var hub = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(Enabled: false));
        var service = new ShaderInspectionService(hub);
        using var manager = new AssetsManager { LazyLoading = false };
        long opened = Stopwatch.GetTimestamp();
        manager.LoadFiles([bundle]);
        var shaders = manager.assetsFileList.SelectMany(static file => file.Objects).OfType<Shader>().ToArray();
        Assert.NotEmpty(shaders);
        double loadMs = Stopwatch.GetElapsedTime(opened).TotalMilliseconds;
        var distinct = new HashSet<(ShaderContentDigest, ShaderStageKind?)>();
        var failures = new Dictionary<string, int>(StringComparer.Ordinal);
        int paired = 0, reflected = 0, generated = 0;
        long inspectionStart = Stopwatch.GetTimestamp();
        foreach (var shader in shaders)
        {
            foreach (var pass in ShaderInspectionCatalog.ListPasses(shader, default))
            {
                foreach (var variant in ShaderInspectionCatalog.Extract(shader, pass, default))
                {
                    if (variant.Stages.Any(static s => s.Stage == ShaderStageKind.Vertex) &&
                        variant.Stages.Any(static s => s.Stage == ShaderStageKind.Fragment))
                        ++paired;
                    foreach (var input in variant.Stages)
                    {
                        var digest = ShaderContentDigest.Compute(input.Bytes.Span);
                        if (!distinct.Add((digest, input.Stage)))
                            continue;
                        try
                        {
                            var result = service.Inspect(input, InspectionOutput.Reflection, null, default);
                            if (result.Document is { } doc)
                            {
                                using var json = JsonDocument.Parse(doc.Text);
                                Assert.Equal(input.Stage.ToString(), json.RootElement.GetProperty("interface")
                                    .GetProperty("entry").GetProperty("stage").GetString());
                                reflected++;
                                var glsl = service.Inspect(input, InspectionOutput.Glsl, result.Entry, default);
                                if (glsl.Document != null)
                                {
                                    Assert.True(glsl.Document.Generated);
                                    Assert.Contains("#version", glsl.Document.Text);
                                    ++generated;
                                }
                                else
                                    Reject(glsl.Diagnostic!);
                            }
                            else
                                Reject(result.Diagnostic!);
                        }
                        catch (Exception ex) when (ex is ShaderFault or NotSupportedException or InvalidDataException)
                        {
                            Reject(ex.Message);
                        }
                        Assert.Equal(digest, ShaderContentDigest.Compute(input.Bytes.Span));
                    }
                }
            }
        }
        output.WriteLine($"{fixture} · {shaders.Length} shaders, {paired} pairs, {distinct.Count} distinct stages, " +
            $"{reflected} reflected, {generated} GLSL, {loadMs:F2} ms load, {Stopwatch.GetElapsedTime(inspectionStart).TotalMilliseconds:F2} ms inspection, " +
            $"{service.EstimatedBytes} resident bytes.");
        foreach (var reason in failures)
            output.WriteLine($"{reason.Value} × {reason.Key}");
        Assert.True(paired > 0);
        Assert.NotEmpty(distinct);
        Assert.Equal(distinct.Count, generated + failures.Values.Sum());

        void Reject(string message)
        {
            Assert.False(string.IsNullOrWhiteSpace(message));
            failures[message] = failures.GetValueOrDefault(message) + 1;
        }
    }
}
