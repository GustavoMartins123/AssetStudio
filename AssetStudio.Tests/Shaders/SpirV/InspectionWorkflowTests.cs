using System;
using System.Collections.Concurrent;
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

public sealed class InspectionWorkflowTests
{
    [Fact]
    [Trait("Category", "Direct3D11")]
    public void OfflineInspectionDoesNotRemoveLayerOutputsForADeviceProfile()
    {
        const string vertex = """
            struct Out { float4 p : SV_Position; uint layer : SV_RenderTargetArrayIndex; };
            Out main(float4 p : POSITION, uint id : SV_InstanceID)
            {
                Out o;
                o.p = p;
                o.layer = id & 1u;
                return o;
            }
            """;
        if (OperatingSystem.IsWindows())
        {
            byte[] input = FlowAndTextureTests.Compile(vertex, "vs_5_0");
            using var hub = Isolated();
            var service = new ShaderInspectionService(hub);
            var selection = new InspectionInput("Layer", "Stereo", ShaderStageKind.Vertex, ShaderIrFormat.Dxbc, input, "main");
            var reflection = service.Inspect(selection, InspectionOutput.Reflection, null, default);
            Assert.NotNull(reflection.Document);
            using var json = JsonDocument.Parse(reflection.Document.Text);
            Assert.Contains(json.RootElement.GetProperty("interface").GetProperty("outputs").EnumerateArray(),
                output => output.GetProperty("builtIn").ToString() == "9");
            var hlsl = service.Inspect(selection, InspectionOutput.Hlsl, null, default);
            Assert.NotNull(hlsl.Document);
            Assert.Contains("SV_RenderTargetArrayIndex", hlsl.Document.Text, StringComparison.Ordinal);
            Assert.True(FlowAndTextureTests.Compile(hlsl.Document.Text, "vs_5_0").AsSpan().StartsWith("DXBC"u8));
            var gl = service.Inspect(selection, InspectionOutput.Glsl, null, default);
            Assert.NotNull(gl.Document);
            Assert.Contains("GL_ARB_shader_viewport_layer_array : require", gl.Document.Text, StringComparison.Ordinal);
            Assert.Contains("gl_Layer", gl.Document.Text, StringComparison.Ordinal);
        }
        else
            Assert.Throws<PlatformNotSupportedException>(() => FlowAndTextureTests.Compile(vertex, "vs_5_0"));
    }

    private static InspectionInput Fragment(byte[] bytes) =>
        new("Surface", "Vulkan_s0_p1_v2_tier1", ShaderStageKind.Fragment, ShaderIrFormat.SpirV, bytes, "main");

    private static ShaderArtifactShareHub Isolated() =>
        ShaderArtifactShareHub.CreateIsolated(new ShaderDiskCacheOptions(Enabled: false));

    [Fact]
    public async Task PreviewAndConcurrentInspectionShareFactsAndEmitOnlyRequestedProfiles()
    {
        using var hub = Isolated();
        var inspector = new ShaderInspectionService(hub);
        var bytes = ShaderSamples.Colors();
        var input = Fragment(bytes);
        var original = (byte[])bytes.Clone();
        var query = PreviewSpirv.Resolve(bytes, "main", ShaderPreviewProgramKind.Pixel, ShaderContentDigest.Compute(bytes), hub);
        Assert.Equal(2, query.Interface.Outputs.Length);

        var document = inspector.Inspect(input, InspectionOutput.Reflection, null, default).Document;
        Assert.NotNull(document);
        using var json = JsonDocument.Parse(document.Text);
        Assert.Equal(1, json.RootElement.GetProperty("schemaVersion").GetInt32());
        var outputs = json.RootElement.GetProperty("interface").GetProperty("outputs");
        Assert.Equal(new uint[] { 0, 2 }, outputs.EnumerateArray().Select(static row => row.GetProperty("location").GetUInt32()));
        Assert.Equal(0, inspector.Emissions);

        var interests = Enumerable.Range(0, 6)
            .Select(_ => Task.Run(() => inspector.Inspect(input, InspectionOutput.Glsl, "main", default))).ToArray();
        var complete = await Task.WhenAll(interests);
        Assert.All(complete, result =>
        {
            Assert.Null(result.Diagnostic);
            Assert.True(result.Document?.Generated);
            Assert.Equal(complete[0].Document?.Text, result.Document?.Text);
        });
        Assert.Equal(1, inspector.Reads);
        Assert.Equal(1, inspector.Reflections);
        Assert.Equal(1, inspector.Emissions);
        var metal = inspector.Inspect(input, InspectionOutput.Msl, "main", default);
        Assert.Null(metal.Diagnostic);
        Assert.NotEqual(complete[0].Document?.Text, metal.Document?.Text);
        Assert.Equal(2, inspector.Emissions);
        Assert.True(inspector.EstimatedBytes > bytes.Length);
        Assert.Equal(original, bytes);
        hub.ClearMemoryCaches();
        Assert.Equal(0, inspector.EstimatedBytes);
    }

    [Fact]
    public void UnityExtractionSharesOneReadAndCannotPublishStaleMetadata()
    {
        using var hub = Isolated();
        var inspector = new ShaderInspectionService(hub);
        var stage = Assert.Single(MultiIrShaderExtractor.ExtractVulkanSpirVStages(ShaderSamples.Colors(), []));
        Assert.NotNull(stage.ParsedModule);
        var original = AssetStudio.Shaders.SpirV.SpirvProgram.Read(stage.Payload).Value;
        stage = stage with { ParsedModule = new(original) };
        var input = Fragment(stage.Payload) with { Metadata = stage };
        Assert.NotNull(inspector.Inspect(input, InspectionOutput.Reflection, null, default).Document);
        var preview = PreviewSpirv.Resolve(stage.Payload, "main", ShaderPreviewProgramKind.Pixel, ShaderContentDigest.Compute(stage.Payload), hub);
        Assert.Same(original, preview.Program);
        var stale = input with { Bytes = ShaderSamples.Position() };
        var rejected = inspector.Inspect(stale, InspectionOutput.Reflection, null, default);
        Assert.NotNull(rejected.Diagnostic);
        Assert.Null(rejected.Document);
    }

    [Fact]
    public void KernelSelectionAndSpecializationDoNotLeakIntoEachOther()
    {
        using var hub = Isolated();
        var inspector = new ShaderInspectionService(hub);
        var input = new InspectionInput("Grid", "Two", ShaderStageKind.Compute, ShaderIrFormat.SpirV, ShaderSamples.Specialized(), null);
        var ambiguous = inspector.Inspect(input, InspectionOutput.Reflection, null, default);
        Assert.Equal(new[] { "first", "second" }, ambiguous.Entries);
        Assert.Null(ambiguous.Document);
        Assert.NotNull(ambiguous.Diagnostic);
        uint X(string name, uint? value)
        {
            var selection = inspector.Inspect(input, InspectionOutput.Reflection, name, default,
                value.HasValue ? new Dictionary<uint, ulong> { [0] = value.Value } : null);
            Assert.Null(selection.Diagnostic);
            using var json = JsonDocument.Parse(selection.Document!.Text);
            var report = json.RootElement.GetProperty("interface");
            Assert.Equal(name, report.GetProperty("entry").GetProperty("name").GetString());
            return report.GetProperty("workgroupSize")[0].GetUInt32();
        }
        Assert.Equal(4u, X("first", null));
        Assert.Equal(8u, X("first", 8));
        Assert.Equal(2u, X("second", null));
        Assert.Equal(4u, X("first", null));
        Assert.Equal(3, inspector.Reflections);
        Assert.Equal(1, inspector.Reads);
        Assert.Equal(0, inspector.Emissions);
    }

    [Fact]
    public void CancellationAndInvalidInputLeaveNoPublishedFailure()
    {
        using var hub = Isolated();
        var inspector = new ShaderInspectionService(hub);
        var input = Fragment(ShaderSamples.Colors());
        Assert.Throws<OperationCanceledException>(() => inspector.Inspect(input, InspectionOutput.Glsl, null, new CancellationToken(true)));
        Assert.Equal(0, inspector.Reads);
        var incomplete = input with { Bytes = input.Bytes[..^4] };
        Assert.Throws<AssetStudio.Shaders.SpirV.ShaderFault>(() => inspector.Inspect(incomplete, InspectionOutput.Glsl, null, default));
        Assert.Equal(0, inspector.EstimatedBytes);
        var mismatch = inspector.Inspect(input with { Stage = ShaderStageKind.Vertex }, InspectionOutput.Glsl, null, default);
        Assert.Null(mismatch.Document);
        Assert.NotNull(mismatch.Diagnostic);
        Assert.NotNull(inspector.Inspect(input, InspectionOutput.Glsl, null, default).Document);
        Assert.Equal(1, inspector.Emissions);
    }

    [Fact]
    public async Task SaveCannotTraverseOrOverwriteAndPreservesTheSource()
    {
        var directory = Directory.CreateTempSubdirectory();
        var input = Fragment(ShaderSamples.Colors()) with { AssetName = @"../a:\b\*", Variant = "variant/one" };
        var document = new InspectionDocument("é\n", "Reflection v1", ".json", []);
        var name = ShaderInspectionExport.FileName(input, "../main", InspectionOutput.Reflection, document);
        string? path = null;
        try
        {
            Assert.DoesNotContain("/", name);
            Assert.DoesNotContain("\\", name);
            Assert.NotEqual(name, ShaderInspectionExport.FileName(input with { Variant = "variant?one" }, "../main", InspectionOutput.Reflection, document));
            await Assert.ThrowsAsync<InvalidDataException>(() => ShaderInspectionExport.SaveAsync(directory.FullName, "../escape", "x", default));
            path = await ShaderInspectionExport.SaveAsync(directory.FullName, name, document.Text, default);
            await Assert.ThrowsAsync<IOException>(() => ShaderInspectionExport.SaveAsync(directory.FullName, name, "wrong", default));
            Assert.Equal(document.Text, await File.ReadAllTextAsync(path));
            Assert.Single(directory.EnumerateFiles());
        }
        finally
        {
            if (path != null)
                File.Delete(path);
            directory.Delete();
        }
    }

    [Fact]
    public async Task QueuedResultsCannotOverwriteAnotherSelectionOrAClosedSession()
    {
        var queue = new ConcurrentQueue<Action>();
        void Drain() { while (queue.TryDequeue(out var action)) action(); }
        using var session = new PreviewSessionViewModel(queue.Enqueue);
        session.ShowComputeShaderPreview(null, KernelReport());
        Drain();
        var vm = session.ShaderInspection;
        Assert.False(vm.IsOpen);
        vm.OpenCommand.Execute();
        await vm.Pending;
        vm.OutputIndex = (int)InspectionOutput.Hlsl;
        await vm.Pending;
        vm.OutputIndex = (int)InspectionOutput.Diagnostics;
        await vm.Pending;
        Drain();
        using var latest = JsonDocument.Parse(vm.Text);
        Assert.Equal("main", latest.RootElement.GetProperty("selected").GetString());
        Assert.False(latest.RootElement.GetProperty("executed").GetBoolean());
        vm.OutputIndex = (int)InspectionOutput.Glsl;
        await vm.Pending;
        vm.CloseCommand.Execute();
        Drain();
        Assert.False(vm.IsOpen);
        Assert.Empty(vm.Text);
        Assert.Empty(vm.Entries);
        vm.OpenCommand.Execute();
        await vm.Pending;
        Drain();
        Assert.Contains("workgroupSize", vm.Text);
        session.ActiveKind = PreviewSurfaceKind.None;
        Assert.False(vm.IsOpen);
        Assert.Empty(vm.Text);
        session.Dispose();
        vm.OpenCommand.Execute();
        Assert.False(vm.IsOpen);
    }

    private static ComputeShaderInspectionReport KernelReport()
    {
        var bytes = ShaderSamples.Kernel();
        var kernel = new ComputeShaderKernelVariantReport("main", 0, ComputeShaderRenderer.Vulkan, "main", [], [],
            1, 1, 1, 0, ComputeShaderBytecodeFormat.SpirV, bytes.Length, bytes, [], [], [], [], [], [], [], [],
            ComputeShaderBytecodeReflection.Empty, []);
        var parent = new ComputeShaderKernelParentReport("main", [], [], [], [], [], [], [kernel]);
        var variant = new ComputeShaderVariantReport(ComputeShaderRenderer.Vulkan, (int)ComputeShaderRenderer.Vulkan,
            ShaderCompilerPlatform.Vulkan, 0, true, [], [parent]);
        return new(true, "Grid", [2022, 3], [2022, 3], false, bytes.Length, bytes.Length, 0, [variant], []);
    }
}
