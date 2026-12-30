using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Shaders.Caching;
using AssetStudio.Avalonia.Services.Shaders.Preparation;
using AssetStudio.Avalonia.ViewModels;
using Xunit;

namespace AssetStudio.Tests.Shaders.SpirV;

public sealed class ShaderInspectionRouteTests
{
    internal static InspectionInput Graphics()
    {
        var vertex = new ExtractedShaderStageIr(ShaderStageKind.Vertex, ShaderIrFormat.SpirV,
            ShaderSamples.Position(), "main", ShaderGpuProgramType.SPIRV, ["LIGHT"]);
        var color = new ExtractedShaderStageIr(ShaderStageKind.Fragment, ShaderIrFormat.SpirV,
            ShaderSamples.Colors(), "main", ShaderGpuProgramType.SPIRV, ["LIGHT"]);
        var linked = new ExtractedMultiIrProgram("Paint", 2, 5, "Base", "ForwardBase",
            ShaderCompilerPlatform.Vulkan, ["LIGHT"], [vertex, color]);
        return new("Paint", "Selected", color.Stage, color.Format, color.Payload, "main", Metadata: color,
            Program: linked, MaterialName: "Clay");
    }

    [Fact]
    public void VariantComparisonChangesOnlyOneMatchingPassAndLeavesTheSourceSceneUntouched()
    {
        var input = Graphics();
        var program = input.Program!;
        var vertex = program.Vertex!.Payload.ToArray();
        var fragment = program.Fragment!.Payload.ToArray();
        var prior = new LegacyShaderPreviewPass("Paint", "Base", "ForwardBase", ["ORIGINAL"], new(),
            new([13, 17], [], []), new([23, 29], [], []));
        var shadow = new ShaderPreviewDraw(prior with { LightMode = "ShadowCaster" }, default);
        var active = new ShaderPreviewDraw(prior, default) { ProceduralVertexCount = 3 };
        var scene = new ShaderPreviewScene("Paint", ShaderPreviewGeometry.Plane, true, [shadow, active], default, [],
            new Dictionary<string, System.Numerics.Vector4>(), new Dictionary<string, ShaderPreviewTexture>(), [],
            BuiltInLightingPass.None, null, new HashSet<string>());

        var candidate = ShaderPreviewViewModel.SelectProgram(scene, input);
        Assert.Same(scene.Values, candidate.Values);
        Assert.Same(scene.Textures, candidate.Textures);
        Assert.Same(shadow, candidate.Operations[0]);
        var selected = Assert.IsType<ShaderPreviewDraw>(candidate.Operations[1]);
        Assert.Same(selected.Pass, candidate.OverridePass);
        Assert.Equal(active.ProceduralVertexCount, selected.ProceduralVertexCount);
        Assert.Same(prior.State, selected.Pass.State);
        Assert.Equal(vertex, selected.Pass.Vertex.Bytecode);
        Assert.Equal(fragment, selected.Pass.Fragment.Bytecode);
        Assert.Equal("LIGHT", Assert.Single(selected.Pass.Keywords));
        Assert.Same(active, scene.Operations[1]);
        Assert.Null(scene.OverridePass);
        Assert.Equal("ORIGINAL", Assert.Single(prior.Keywords));
        Assert.Equal(new byte[] { 13, 17 }, prior.Vertex.Bytecode);
        Assert.Equal(new byte[] { 23, 29 }, prior.Fragment.Bytecode);
        Assert.Throws<InvalidOperationException>(() => ShaderPreviewViewModel.SelectProgram(
            scene with { Operations = [shadow] }, input));
        Assert.Throws<InvalidOperationException>(() => ShaderPreviewViewModel.SelectProgram(
            scene with { Operations = [active, active] }, input));
        Assert.Equal(vertex, program.Vertex.Payload);
        Assert.Equal(fragment, program.Fragment.Payload);
    }

    [Fact]
    public void ReadbackDifferenceIncludesAlphaAndRejectsSizeChangesAndPartialFrames()
    {
        var first = new ShaderPreviewFrame(2, 2, [0, 0, 0, 255, 255, 0, 0, 255, 0, 255, 0, 0, 0, 0, 255, 255]);
        var next = new ShaderPreviewFrame(2, 2, [0, 0, 0, 255, 255, 0, 0, 255, 0, 255, 0, 9, 3, 4, 230, 255]);
        Assert.Equal((4, 0, 0), ShaderInspectionProbe.CompareFrames(first, first, default));
        Assert.Equal((4, 2, 25), ShaderInspectionProbe.CompareFrames(first, next, default));
        Assert.Throws<InvalidDataException>(() => ShaderInspectionProbe.CompareFrames(
            first, next with { Width = 1, Height = 4 }, default));
        Assert.Throws<InvalidDataException>(() => ShaderInspectionProbe.CompareFrames(
            first, next with { RgbaPixels = next.RgbaPixels[..^1] }, default));
        Assert.Throws<OperationCanceledException>(() => ShaderInspectionProbe.CompareFrames(
            first, next, new CancellationToken(true)));
    }

    [Fact]
    public void LastPipelineAndInspectedProgramRemainSeparateEvenForTheSameStageNames()
    {
        var input = Graphics();
        var route = new GraphicsRoute(ShaderPreviewBackendKind.OpenGL, ShaderTranslationPolicy.Prefer, Generation: 8);
        var desc = ShaderInspectionProbe.Graphics(input, forProbe: false);
        var id = DevicePipelineRoute.Graphics(route, ShaderPreviewBackendKind.OpenGL, desc);
        route.Report(ShaderPreviewBackendKind.OpenGL, id.Program, id.Stage, id.Origin, "GLSL 450", true);
        route.Report(ShaderPreviewBackendKind.OpenGL, "other", id.Stage, "DXBC", "OpenGL", false, "Unsupported profile");
        var report = ShaderInspectionService.ExecutionReport(input, "main", route, default, "MSL");
        using var json = JsonDocument.Parse(report.Text);
        var root = json.RootElement;
        Assert.Equal(1, root.GetProperty("schemaVersion").GetInt32());
        Assert.Equal("Clay", root.GetProperty("inspection").GetProperty("materialName").GetString());
        Assert.Equal("ForwardBase", root.GetProperty("inspection").GetProperty("lightMode").GetString());
        Assert.Equal(5, root.GetProperty("inspection").GetProperty("passIndex").GetInt32());
        Assert.False(root.GetProperty("sameProgram").GetBoolean());
        Assert.False(root.GetProperty("sameProfile").GetBoolean());
        Assert.Equal(id.Program, root.GetProperty("matchingProgram").GetProperty("program").GetString());
        Assert.Equal("Unsupported profile", root.GetProperty("lastExecution").GetProperty("reason").GetString());
        var changed = input with { Overrides = ShaderInspectionViewModel.ParseSpecializations("3=2,0=7") };
        using var isolated = JsonDocument.Parse(ShaderInspectionService.ExecutionReport(changed, "main", route, default).Text);
        Assert.Equal(JsonValueKind.Null, isolated.RootElement.GetProperty("matchingProgram").ValueKind);
        Assert.Equal(0u, isolated.RootElement.GetProperty("inspection").GetProperty("overrides")[0].GetProperty("constantId").GetUInt32());
        Assert.Throws<FormatException>(() => ShaderInspectionViewModel.ParseSpecializations("0=4,0=9"));
        Assert.Throws<FormatException>(() => ShaderInspectionViewModel.ParseSpecializations("0=-1"));
    }

    [Fact]
    public void UnreadableSourceStillProvidesAnExportableExecutionReport()
    {
        var input = new InspectionInput("Broken", "Pass", ShaderStageKind.Fragment, ShaderIrFormat.Unknown,
            new byte[] { 0, 1, 2 }, null);
        var route = new GraphicsRoute(ShaderPreviewBackendKind.Direct3D11, ShaderTranslationPolicy.Require);
        route.Report(ShaderPreviewBackendKind.Direct3D11, "rejected", "PS", "Unknown", "SM5", false, "Invalid stage", true);
        using var scope = GraphicsRouting.Push(route);
        using var hub = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(Enabled: false));
        var inspector = new ShaderInspectionService(hub);
        var doc = inspector.Inspect(input, InspectionOutput.Report, null, default).Document;
        Assert.NotNull(doc);
        using var json = JsonDocument.Parse(doc.Text);
        Assert.True(json.RootElement.GetProperty("lastExecution").GetProperty("rejected").GetBoolean());
        Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("matchingProgram").ValueKind);
        Assert.Equal(0, inspector.Reads);
        Assert.Equal(0, inspector.Emissions);
    }

    [Fact]
    public void SharedSamplerKeepsBothDeclarationsAndBothEsProfilesIndependent()
    {
        using var hub = ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(Enabled: false));
        var inspector = new ShaderInspectionService(hub);
        var bytes = FlowAndTextureTests.FilteredImage(1, false, sharedSampler: true);
        var stage = new ExtractedShaderStageIr(ShaderStageKind.Fragment, ShaderIrFormat.SpirV, bytes,
            "filters", ShaderGpuProgramType.SPIRV, [])
        {
            Textures = [new("_Surface", 0, 1, ShaderPreviewTextureDimension.Texture2D)]
        };
        var input = new InspectionInput("Paint", "Pair", stage.Stage, stage.Format, bytes, stage.EntryPoint,
            Metadata: stage, PropertyNames: new HashSet<string> { "_Surface" });
        var map = inspector.Inspect(input, InspectionOutput.ResourceMap, null, default).Document;
        Assert.NotNull(map);
        using var json = JsonDocument.Parse(map.Text);
        var resources = json.RootElement.GetProperty("resources").EnumerateArray().ToArray();
        var first = resources.Single(r => r.GetProperty("id").GetUInt32() == 13);
        Assert.Equal("2D", first.GetProperty("image").GetProperty("dimension").GetString());
        Assert.Equal("Confirmed", first.GetProperty("unity").GetProperty("evidence").GetString());
        Assert.Equal(1, first.GetProperty("unity").GetProperty("samplerSlot").GetInt32());
        Assert.Equal(0, inspector.Emissions);
        var es300 = inspector.Inspect(input, InspectionOutput.GlslEs300, null, default).Document;
        var es310 = inspector.Inspect(input, InspectionOutput.GlslEs, null, default).Document;
        Assert.NotNull(es300);
        Assert.NotNull(es310);
        Assert.StartsWith("#version 300 es", es300.Text, StringComparison.Ordinal);
        Assert.StartsWith("#version 310 es", es310.Text, StringComparison.Ordinal);
        Assert.Equal(2, inspector.Emissions);
        Assert.Contains(es310.Symbols, s => s.Label.Contains("_Surface", StringComparison.Ordinal));
        Assert.Contains(es310.Symbols, s => es310.Text.Substring(s.Offset, s.Length) == "Fragment_pair13_14");
        Assert.Contains(es310.Symbols, s => es310.Text.Substring(s.Offset, s.Length) == "Fragment_pair15_14");
        Assert.Equal(1, inspector.Reads);
    }

    [Fact]
    public void DispatchValidatesTheSelectedKernelBoundAndSlotBeforeCreatingAnyDevice()
    {
        var report = SampleReport();
        var kernel = report.Variants[0].KernelParents[0].UniqueVariants[0];
        var input = ShaderInspectionCatalog.Compute("Grid", 0, 0, kernel) with { Entry = "main", ComputeReport = report };
        var desc = ShaderInspectionProbe.Compute(input);
        var output = ShaderInspectionCompute.Validate(desc, 4, 6, default);
        Assert.Equal(0, output.Slot);
        Assert.Equal(new uint[] { 0, 1, 7, 15, 0x12345678, 0xAABBCCDD },
            ShaderInspectionCompute.ParseWords("0, 1, 7, 15, 0x12345678, 0xAABBCCDD"));
        Assert.Throws<InvalidDataException>(() => ShaderInspectionCompute.Validate(desc, 7, 6, default));
        Assert.Throws<InvalidDataException>(() => ShaderInspectionCompute.ParseWords("1,,0"));
        Assert.Throws<InvalidDataException>(() => ShaderInspectionCompute.ParseWords("0x100000000"));
        var mismatch = desc with { Kernel = desc.Kernel with { Outputs = [output with { Slot = 1 }] } };
        Assert.Throws<InvalidDataException>(() => ShaderInspectionCompute.Validate(mismatch, 4, 6, default));
        Assert.Throws<InvalidDataException>(() => SerializedComputeShaderPreview.PrepareSelection(report, kernel with { UniqueVariantIndex = 2 }));
        Assert.Throws<OperationCanceledException>(() => ShaderInspectionCompute.Validate(desc, 4, 6, new CancellationToken(true)));
    }

    [Fact]
    public async Task ReadingAndPinningNeverDispatchAndLateResultsCannotReplaceTheNextSelection()
    {
        using var session = new PreviewSessionViewModel();
        session.ShowComputeShaderPreview(null, SampleReport());
        var vm = session.ShaderInspection;
        int calls = 0;
        var complete = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        vm.TestVariantAsync = (_, _, _) => throw new InvalidOperationException("No implicit pipeline tests.");
        vm.DispatchAsync = (_, _, _, _) =>
        {
            calls++;
            return complete.Task;
        };
        vm.OpenCommand.Execute();
        await vm.Pending;
        string reflection = vm.Text;
        Assert.Contains("workgroupSize", reflection, StringComparison.Ordinal);
        vm.PinCommand.Execute();
        vm.OutputIndex = (int)InspectionOutput.Glsl;
        await vm.Pending;
        Assert.Equal(reflection, vm.PinnedText);
        Assert.StartsWith("#version", vm.Text, StringComparison.Ordinal);
        Assert.Equal(0, calls);
        var execution = vm.DispatchCommand.ExecuteAsync();
        Assert.Equal(1, calls);
        vm.CloseCommand.Execute();
        complete.SetResult("stale readback");
        await execution;
        Assert.False(vm.HasTestResult);
        Assert.False(vm.HasPinnedText);
        Assert.Equal(1, calls);
    }

    internal static ComputeShaderInspectionReport SampleReport()
    {
        var bytes = ShaderSamples.Kernel();
        var output = new ComputeShaderResourceReport("Values", "Values", 0, new(0, 0, -1, 0, 0, false),
            -1, -1, -1, 0, ComputeShaderResourceKind.RWStructuredBuffer);
        var kernel = new ComputeShaderKernelVariantReport("main", 0, ComputeShaderRenderer.Vulkan, "main", [], [],
            1, 1, 1, 0, ComputeShaderBytecodeFormat.SpirV, bytes.Length, bytes, [], [], [], [], [], [output], [], [],
            ComputeShaderBytecodeReflection.Empty, []);
        var parent = new ComputeShaderKernelParentReport("main", [], [], [], [], [], [], [kernel]);
        var variant = new ComputeShaderVariantReport(ComputeShaderRenderer.Vulkan, (int)ComputeShaderRenderer.Vulkan,
            ShaderCompilerPlatform.Vulkan, 0, true, [], [parent]);
        return new(true, "Grid", [2022, 3], [2022, 3], false, bytes.Length, bytes.Length, 0, [variant], []);
    }

    [Fact]
    public void AutomaticTranslationRequiresMatchingReadbacksAndTheExactExperiment()
    {
        var validation = new ComputeValidation();
        var input = new ComputeValidation.Experiment("program", "CS main", 4, 1, 0, ShaderContentDigest.Compute("values"u8));
        var native = new ComputeValidation.Device(ShaderPreviewBackendKind.Vulkan, "source",
            new(true, false, false, false, false, false, false, 1, true), ShaderInspectionService.GeneratorId);
        var target = native with { Backend = ShaderPreviewBackendKind.OpenGL, Adapter = "target" };
        var expected = ShaderContentDigest.Compute("result"u8);
        validation.Observe(input, target, true, expected);
        Assert.Null(validation.Allowed(input, target.Backend));
        validation.Observe(input, native, false, expected);
        validation.Observe(input, target, false, expected);
        Assert.Null(validation.Allowed(input, target.Backend));
        validation.Observe(input, target, true, expected);
        Assert.Equal(target, validation.Allowed(input, target.Backend));
        Assert.Null(validation.Allowed(input, ShaderPreviewBackendKind.Direct3D11));
        Assert.Null(validation.Allowed(input with { Groups = 2 }, target.Backend));
        Assert.Null(validation.Allowed(input with { Kernel = "CS other" }, target.Backend));
        Assert.Null(validation.Allowed(input with { Slot = 1 }, target.Backend));
        Assert.Null(validation.Allowed(input with { Program = "different" }, target.Backend));
        Assert.Null(validation.Allowed(input with { Input = ShaderContentDigest.Compute("other"u8) }, target.Backend));
        var second = target with { Backend = ShaderPreviewBackendKind.Direct3D11 };
        validation.Observe(input, second, true, expected);
        Assert.Throws<InvalidDataException>(() => validation.Observe(input, second, true, ShaderContentDigest.Compute("changed"u8)));
        Assert.Null(validation.Allowed(input, second.Backend));
        Assert.Equal(target, validation.Allowed(input, target.Backend));
        validation.BeginSubmission(input, target);
        Assert.Null(validation.Allowed(input, target.Backend));
        validation.Observe(input, target, true, expected);
        Assert.Equal(target, validation.Allowed(input, target.Backend));
        Assert.Throws<InvalidDataException>(() => validation.Observe(input, target, true, ShaderContentDigest.Compute("wrong"u8)));
        Assert.Null(validation.Allowed(input, target.Backend));
    }

    public static IEnumerable<object[]> DispatchScenarios()
    {
        yield return ["Cancelled"];
        if (Environment.GetEnvironmentVariable("ASSETSTUDIO_INSPECTION_DEVICES") is { Length: > 0 } devices)
            foreach (var name in devices.Split(',', StringSplitOptions.TrimEntries))
                yield return [name];
    }

    [Theory]
    [MemberData(nameof(DispatchScenarios))]
    [Trait("Category", "Graphics")]
    public async Task ExplicitDispatchHasOneConfirmedReadbackOrCancellation(string name)
    {
        var report = SampleReport();
        var kernel = report.Variants[0].KernelParents[0].UniqueVariants[0];
        var input = ShaderInspectionCatalog.Compute("Grid", 0, 0, kernel) with { Entry = "main", ComputeReport = report };
        const string words = "0,1,7,15,0x12345678,0xAABBCCDD";
        var probe = new ShaderInspectionProbe();
        if (name == "Cancelled")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                probe.DispatchAsync(input, "4", words, new CancellationToken(true)));
        }
        else
        {
            var backend = Enum.Parse<ShaderPreviewBackendKind>(name);
            bool native = backend == ShaderPreviewBackendKind.Vulkan;
            var route = new GraphicsRoute(backend, native ? ShaderTranslationPolicy.Compatibility : ShaderTranslationPolicy.Require);
            using var scope = GraphicsRouting.Push(route);
            string result = await probe.DispatchAsync(input, "4", words, default);
            Assert.EndsWith("[1, 4, 22, 46, 305419896, 2864434397]", result, StringComparison.Ordinal);
            var executed = Assert.Single(route.Executions.Snapshot());
            Assert.Equal(backend, executed.Backend);
            Assert.Equal(!native, executed.Translated);
            Assert.False(executed.Rejected);
            if (!native && DispatchScenarios().Any(row => Equals(row[0], "Vulkan")))
            {
                var automatic = new GraphicsRoute(backend, ShaderTranslationPolicy.Automatic);
                using (GraphicsRouting.Push(automatic))
                    await Assert.ThrowsAsync<NotSupportedException>(() => probe.DispatchAsync(input, "4", words, default));
                using (GraphicsRouting.Push(new(ShaderPreviewBackendKind.Vulkan, ShaderTranslationPolicy.Compatibility)))
                    Assert.EndsWith("[1, 4, 22, 46, 305419896, 2864434397]",
                        await probe.DispatchAsync(input, "4", words, default), StringComparison.Ordinal);
                Assert.Equal(result, await probe.DispatchAsync(input, "4", words, default));
                using (GraphicsRouting.Push(automatic))
                {
                    string verified = await probe.DispatchAsync(input, "4", words, default);
                    Assert.StartsWith("Automatic", verified, StringComparison.Ordinal);
                    Assert.EndsWith(result, verified, StringComparison.Ordinal);
                    var record = Assert.Single(automatic.Executions.Snapshot());
                    Assert.True(record.Translated);
                    Assert.Contains("Vulkan", record.Reason, StringComparison.Ordinal);
                    await Assert.ThrowsAsync<NotSupportedException>(() => probe.DispatchAsync(input, "3", words, default));
                }
            }
        }
    }
}
