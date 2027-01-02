using System;
using System.IO;
using System.Linq;
using System.Text.Json;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.VisualComparison;
using Xunit;
using Xunit.Abstractions;

namespace AssetStudio.Tests.VisualComparison;

[Collection("ProjectCloseMemoryRelease")]
public sealed class OffscreenParityTests(ITestOutputHelper output)
{
    [Fact]
    public void OnlyDeclaredEmptyTriangleSlicesCanAccountForMissingGeometry()
    {
        SubMesh[] parts =
        [
            new() { indexCount = 798, vertexCount = 555 },
            new() { topology = GfxPrimitiveType.Triangles },
            new() { indexCount = 387, vertexCount = 172 }
        ];
        Assert.True(VisualPerformanceBenchmark.IsEmptyTriangleSlice(parts, 1, 1));
        Assert.False(VisualPerformanceBenchmark.IsEmptyTriangleSlice(parts, 0, 2));
        Assert.False(VisualPerformanceBenchmark.IsEmptyTriangleSlice(parts, 1, 2));
        Assert.False(VisualPerformanceBenchmark.IsEmptyTriangleSlice(parts, 1, int.MaxValue));
        Assert.False(VisualPerformanceBenchmark.IsEmptyTriangleSlice(parts, 1, 0));
        Assert.False(VisualPerformanceBenchmark.IsEmptyTriangleSlice(parts, -1, 1));
        Assert.False(VisualPerformanceBenchmark.IsEmptyTriangleSlice(null, 1, 1));
        parts[1].vertexCount = 1;
        Assert.False(VisualPerformanceBenchmark.IsEmptyTriangleSlice(parts, 1, 1));
        parts[1].vertexCount = 0;
        parts[1].topology = GfxPrimitiveType.Lines;
        Assert.False(VisualPerformanceBenchmark.IsEmptyTriangleSlice(parts, 1, 1));
    }

    [Fact]
    [Trait("Category", "VisualRegression")]
    public void RunScenario()
    {
        string? path = Environment.GetEnvironmentVariable("ASSETSTUDIO_OFFSCREEN_SCENARIO");
        var temporary = string.IsNullOrWhiteSpace(path) ? Directory.CreateTempSubdirectory("assetstudio-offscreen-") : null;
        try
        {
            var request = temporary == null
                ? OffscreenScenario.Read(path!)
                : new OffscreenScenario("local-test", temporary.FullName,
                    OperatingSystem.IsWindows() ? ShaderPreviewBackendKind.Direct3D11 : ShaderPreviewBackendKind.Vulkan,
                    128, 96, 1, 3, DrawCount: 16, MaterialVariants: 2, Capture: true,
                    ForceSoftware: GraphicsTestProfile.Software);
            output.WriteLine($"Offscreen report directory: {request.OutputDirectory}");
            VisualPerformanceBenchmark.RunOffscreen(request);

            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(request.OutputDirectory, "report.json")));
            var result = json.RootElement;
            var device = result.GetProperty("device");
            Assert.Equal(request.ForceSoftware, device.GetProperty("isSoftwareRenderer").GetBoolean());
            Assert.Equal(request.Backend, Enum.Parse<ShaderPreviewBackendKind>(
                device.GetProperty("backendKind").GetString()!, ignoreCase: true));
            output.WriteLine($"Adapter: {device.GetProperty("adapterName")} LUID={device.GetProperty("adapterLuid")}");
            output.WriteLine($"Content status: {result.GetProperty("status")}");
            Assert.False(result.GetProperty("presentationVerified").GetBoolean());
            Assert.False(result.GetProperty("imageParityVerified").GetBoolean());
            Assert.Equal(request.Frames, result.GetProperty("timings").GetProperty("wallMs").GetProperty("count").GetInt32());
            Assert.Equal(request.Frames + request.Warmup + 1, File.ReadLines(Path.Combine(request.OutputDirectory, "frames.jsonl")).Count());
            Assert.Equal(request.Frames + request.Warmup + 2, File.ReadLines(Path.Combine(request.OutputDirectory, "frames.csv")).Count());
            Assert.Equal(request.Capture, File.Exists(Path.Combine(request.OutputDirectory, "initial.png")));
            Assert.Equal(request.Capture, File.Exists(Path.Combine(request.OutputDirectory, "final.png")));
            Assert.True(result.GetProperty("preparedColorItems").GetInt32() > 0);
            int eligible = result.GetProperty("eligibleItems").GetInt32();
            int prepared = result.GetProperty("preparedItems").GetInt32();
            Assert.True(prepared >= result.GetProperty("preparedColorItems").GetInt32());
            Assert.Equal(eligible, prepared + result.GetProperty("emptySubMeshItems").GetInt32() +
                result.GetProperty("failedMeshItems").GetInt32());
            Assert.Equal(0, result.GetProperty("incompleteFrames").GetInt32());
            Assert.Equal(0, result.GetProperty("issues").GetInt32());
            bool coverage = request.InstrumentationMode != OffscreenInstrumentationMode.Minimal;
            Assert.Equal(coverage, result.GetProperty("coverageSampled").GetBoolean());
            Assert.Equal(coverage ? "content-accounted" : "timing-completed", result.GetProperty("status").GetString());
        }
        finally
        {
            temporary?.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(ShaderPreviewBackendKind.Direct3D11, 1234L, false)]
    [InlineData(ShaderPreviewBackendKind.Vulkan, 1234L, true)]
    [InlineData(ShaderPreviewBackendKind.Vulkan, 0L, false)]
    [InlineData(ShaderPreviewBackendKind.Vulkan, 4321L, false)]
    public void RejectsWrongBackendSoftwareOrUnverifiedAdapter(ShaderPreviewBackendKind actual, long luid, bool software)
    {
        var request = new OffscreenScenario("test", ".", ShaderPreviewBackendKind.Vulkan, 16, 16, 0, 1, AdapterLuid: 1234);
        Assert.Throws<InvalidOperationException>(() => request.VerifyDevice(actual, luid, software));
        request.VerifyDevice(ShaderPreviewBackendKind.Vulkan, 1234, software: false);
    }

    [Fact]
    public void WarpCannotVerifyHardwareOrAnUnrelatedAdapter()
    {
        var request = new OffscreenScenario("test", ".", ShaderPreviewBackendKind.Direct3D11, 16, 16, 0, 1);
        Assert.Throws<InvalidOperationException>(() => request.VerifyDevice(request.Backend, 1234L, software: true));
        if (OperatingSystem.IsWindows())
        {
            using var warp = new D3D11PreviewDevice(null, singleThreaded: false, forceSoftware: true);
            Assert.True(warp.Capabilities.IsSoftwareRenderer);
            long luid = warp.AdapterLuid;
            (request with { ForceSoftware = true, AdapterLuid = luid }).VerifyDevice(warp.BackendKind, luid, true);
            Assert.Throws<InvalidOperationException>(() =>
                new D3D11PreviewDevice(luid ^ 1L, singleThreaded: false, forceSoftware: true));
        }
    }

    [Fact]
    public void GpuTimingIsSupportedOnBothReadbackAndSubmissionOnlyPaths()
    {
        var request = new OffscreenScenario("test", ".", ShaderPreviewBackendKind.Vulkan, 16, 16, 0, 1, GpuTiming: true);
        request.Validate();
        (request with { Capture = true }).Validate();
        (request with { GpuTiming = false }).Validate();
        (request with { Backend = ShaderPreviewBackendKind.Direct3D12 }).Validate();
        (request with { Backend = ShaderPreviewBackendKind.Direct3D11 }).Validate();
        (request with { Backend = ShaderPreviewBackendKind.OpenGL }).Validate();
    }

    [Fact]
    public void MissingGpuTimingStaysUnknownAndSlowFramesRemainInTheDistribution()
    {
        Assert.Null(VisualPerformanceBenchmark.FrameDistribution([]));
        var results = VisualPerformanceBenchmark.FrameDistribution([1, 3, 2, 4, 104]);
        var json = JsonSerializer.SerializeToElement(results);
        Assert.Equal(3, json.GetProperty("p50").GetDouble());
        Assert.Equal(84, json.GetProperty("p95").GetDouble(), 6);
        Assert.Equal(100, json.GetProperty("p99").GetDouble(), 6);
        Assert.Equal(104, json.GetProperty("worst").GetDouble());
    }

    [Fact]
    public void InvalidScenarioWritesADiagnosticWithoutCreatingAnyDevice()
    {
        var temporary = Directory.CreateTempSubdirectory("assetstudio-offscreen-invalid-");
        try
        {
            var trajectory = Path.Combine(temporary.FullName, "camera.json");
            File.WriteAllText(trajectory, "[]");
            var request = new OffscreenScenario("test", Path.Combine(temporary.FullName, "run"),
                ShaderPreviewBackendKind.Vulkan, 16, 16, 0, 1, CameraPath: trajectory);
            Assert.Throws<InvalidDataException>(() => VisualPerformanceBenchmark.RunOffscreen(request));
            using var json = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(request.OutputDirectory, "report.json")));
            Assert.Equal("failed", json.RootElement.GetProperty("status").GetString());
            Assert.Equal(JsonValueKind.Null, json.RootElement.GetProperty("device").ValueKind);
            Assert.Throws<IOException>(() => VisualPerformanceBenchmark.RunOffscreen(request));
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }
}
