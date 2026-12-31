#nullable enable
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
public sealed class VulkanVsDx11PerformanceBenchmarkTests(ITestOutputHelper output)
{
    private readonly ITestOutputHelper _output = output;
    private static bool ForceSoftware => GraphicsTestProfile.Software;

    [Fact]
    [Trait("Category", "VisualRegression")]
    public void HighDrawCountScene_RendersWithParityAndCleanVramReset_AcrossDx11AndVulkan()
    {
        bool hasD3D11 = OperatingSystem.IsWindows() && Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11, ForceSoftware);
        bool hasVulkan = Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, ForceSoftware);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(hasD3D11, "Direct3D 11 backend must be available on Windows.");
        }
        Assert.True(hasVulkan, "Vulkan backend must be available for Vulkan vs DX11 benchmark verification.");

        var opts = new HighDrawSceneBenchmarkOptions(
            ForceSoftware: ForceSoftware,
            Width: 640,
            Height: 360,
            DrawCount: 512,
            MaterialVariants: 32,
            IncludeExtendedPbr: true,
            EnableShadows: true,
            EnableGpuOcclusionCulling: false,
            SteadyStateFrames: 8);

        if (hasD3D11)
        {
            var (dx11, vk, parity) = VisualPerformanceBenchmark.CompareHighDrawCountBackends(
                ShaderPreviewBackendKind.Direct3D11,
                ShaderPreviewBackendKind.Vulkan,
                opts);

            WriteMeasurement("DX11", dx11);
            WriteMeasurement("Vulkan", vk);
            _output.WriteLine($"[Parity HighDraw] SSIM={parity.Ssim:F6}, MAE={parity.MaeRgb:F4}, RMSE={parity.RmseRgb:F4}, MaxDiff={parity.MaxAbsDiffRgb}, PSNR={parity.PsnrDb:F2}dB");

            AssertMeasurementHealthy(dx11, opts.SteadyStateFrames);
            AssertMeasurementHealthy(vk, opts.SteadyStateFrames);
            Assert.True(parity.Ssim >= 0.99, $"Expected high visual parity (SSIM >= 0.99), got {parity.Ssim:F6} (MAE={parity.MaeRgb:F4}).");
        }
        else
        {
            var vk = VisualPerformanceBenchmark.MeasureHighDrawCountScene(ShaderPreviewBackendKind.Vulkan, opts);
            WriteMeasurement("Vulkan", vk);
            AssertMeasurementHealthy(vk, opts.SteadyStateFrames);
        }
    }

    [Fact]
    [Trait("Category", "VisualRegression")]
    public void UnityVisualReferenceBundles_RenderAndCompareDx11VsVulkan_WithShaderRouteTelemetry()
    {
        bool hasD3D11 = OperatingSystem.IsWindows() && Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Direct3D11, ForceSoftware);
        bool hasVulkan = Scene3DVisualCaptureService.IsBackendAvailable(ShaderPreviewBackendKind.Vulkan, ForceSoftware);
        if (OperatingSystem.IsWindows())
        {
            Assert.True(hasD3D11, "Direct3D 11 backend must be available on Windows.");
        }
        Assert.True(hasVulkan, "Vulkan backend must be available for real Unity bundle comparison.");

        string corpusRoot = Path.Combine(SyntheticSerializedFile.LocateRepositoryRoot(), "AssetStudio.Tests", "Fixtures", "VisualReference");
        var manifest = VisualReferenceManifest.ReadJson(Path.Combine(corpusRoot, "manifest.json"));
        var overviewEntries = manifest.Entries
            .Where(static e => string.Equals(e.ViewName, "OverviewMain", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(e.BundlePath))
            .ToArray();

        Assert.NotEmpty(overviewEntries);

        foreach (var entry in overviewEntries)
        {
            string bundlePath = Path.Combine(corpusRoot, entry.BundlePath!.Replace('/', Path.DirectorySeparatorChar));
            string metaPath = Path.Combine(corpusRoot, entry.MetadataPath.Replace('/', Path.DirectorySeparatorChar));
            var metadata = JsonSerializer.Deserialize<VisualReferenceMetadata>(File.ReadAllText(metaPath), VisualComparisonReport.JsonOptions)
                ?? throw new InvalidDataException($"Failed to read metadata for '{entry.ReferenceId}'.");

            var opts = new UnitySceneBenchmarkOptions(
                ForceSoftware: ForceSoftware,
                Width: metadata.Resolution.Width,
                Height: metadata.Resolution.Height,
                Camera: metadata.CameraSettings,
                EnableShadows: true,
                EnableSkybox: true,
                EnableFog: metadata.VolumeSettings.FogEnabled,
                SteadyStateFrames: 6,
                AnimationTimeSeconds: metadata.AnimationTime.AnimationTimeSeconds,
                UseRealShaders: true,
                ColorSpaceOverride: metadata.ColorSpace);

            if (hasD3D11)
            {
                var (dx11, vk, parity) = VisualPerformanceBenchmark.CompareUnitySceneFromPath(
                    bundlePath,
                    ShaderPreviewBackendKind.Direct3D11,
                    ShaderPreviewBackendKind.Vulkan,
                    opts);

                WriteMeasurement($"DX11 {entry.ReferenceId}", dx11);
                WriteMeasurement($"Vulkan {entry.ReferenceId}", vk);
                _output.WriteLine($"[Parity {entry.ReferenceId}] SSIM={parity.Ssim:F6}, MAE={parity.MaeRgb:F4}, MaxDiff={parity.MaxAbsDiffRgb}, PSNR={parity.PsnrDb:F2}dB");

                AssertMeasurementHealthy(dx11, opts.SteadyStateFrames);
                AssertMeasurementHealthy(vk, opts.SteadyStateFrames);
                Assert.NotNull(dx11.ShaderRoutes);
                Assert.NotNull(vk.ShaderRoutes);
                Assert.True(dx11.ShaderRoutes!.TotalRenderedDraws > 0, $"DX11 rendered zero draws for {entry.ReferenceId}.");
                Assert.True(vk.ShaderRoutes!.TotalRenderedDraws > 0, $"Vulkan rendered zero draws for {entry.ReferenceId}.");
                Assert.True(parity.Ssim >= 0.99, $"Expected SSIM >= 0.99 for {entry.ReferenceId}, got {parity.Ssim:F6} (MAE={parity.MaeRgb:F4}).");
            }
            else
            {
                var vk = VisualPerformanceBenchmark.MeasureUnitySceneFromPath(bundlePath, ShaderPreviewBackendKind.Vulkan, opts);
                WriteMeasurement($"Vulkan {entry.ReferenceId}", vk);
                AssertMeasurementHealthy(vk, opts.SteadyStateFrames);
                Assert.NotNull(vk.ShaderRoutes);
                Assert.True(vk.ShaderRoutes!.TotalRenderedDraws > 0);
            }
        }
    }

    private void WriteMeasurement(string label, ExtendedVisualPerformanceMeasurement m)
    {
        var c = m.Core;
        var routes = m.ShaderRoutes;
        _output.WriteLine(
            $"[{label}] software={c.IsSoftwareBackend} {c.Width}x{c.Height} TTFF={c.TimeToFirstFrameMs:F2}ms Prep={c.ShaderPreparationMs:F2}ms " +
            $"CPU={c.CpuFrameMeanMs:F3}ms (Med={c.CpuFrameMedianMs:F3}ms P99/Med={m.P99ToMedianRatio:F2}) " +
            $"GPU={(c.GpuFrameMeanMs.HasValue ? $"{c.GpuFrameMeanMs.Value:F3}ms" : "N/A")} FPS={c.SteadyStateFps:F1} " +
            $"Draws={c.DrawCallsPerFrame} Inst={c.InstancedDrawCallsPerFrame} MDI={m.MdiCallsPerFrame}({m.MdiDrawsPerFrame}d/{m.MdiCommandsPerFrame}c) " +
            $"Bindless={m.BindlessActive} IndCount={m.IndirectCountActive} DescAlloc/f={m.DescriptorSetsAllocatedPerFrame} DescReuse/f={m.DescriptorSetsReusedPerFrame} " +
            $"RP/f={m.RenderPassesBegunPerFrame} PsoDraw={m.DrawTimePipelineCompilations} Sub/f={m.SubmissionsPerFrame} Waits/f={m.GpuWaitsPerFrame} " +
            $"VRAMPeak={c.VramTotalPeakBytes / 1048576.0:F2}MiB Reset={c.VramAfterResetBytes / 1048576.0:F2}MiB LeakDelta={m.VramLeakDeltaBytes}B " +
            $"Budget={m.BudgetLocalUsageBytes / 1048576.0:F1}/{m.BudgetLocalBytes / 1048576.0:F1}MiB " +
            $"Routes={(routes == null ? "none" : $"SPV={routes.NativeSpirVDrawCount},DXBC={routes.TranslatedDxbcDrawCount},DXIL={routes.TranslatedDxilDrawCount},FB={routes.FallbackPbrDrawCount}(ext={routes.ExtendedFallbackDrawCount}),SkipMat={routes.SkippedOrFailedMaterialCount},SkipDraw={routes.SkippedOrFailedDrawCount}")}");
    }

    private static void AssertMeasurementHealthy(ExtendedVisualPerformanceMeasurement m, int expectedFrames)
    {
        var c = m.Core;
        Assert.Equal(ForceSoftware, c.IsSoftwareBackend);
        Assert.Equal(expectedFrames, c.SampleCount);
        Assert.True(c.TimeToFirstFrameMs > 0.0 && double.IsFinite(c.TimeToFirstFrameMs));
        Assert.True(c.CpuFrameMeanMs > 0.0 && double.IsFinite(c.CpuFrameMeanMs));
        Assert.True(c.SteadyStateFps > 0.0);
        Assert.True(c.DrawCallsPerFrame > 0);
        Assert.Equal(0, c.ReadbacksPerFrameSteadyState);
        Assert.Equal(0, c.ShaderRecompilationsSteadyState);
        Assert.True(c.VramTotalPeakBytes > 0L);
        Assert.True(c.VramAfterResetBytes <= c.VramTotalPeakBytes);
    }
}
