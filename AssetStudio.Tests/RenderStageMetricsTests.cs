#nullable enable
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class RenderStageMetricsTests
{
    [Theory]
    [InlineData("DX11")]
    [InlineData("Vulkan")]
    [InlineData("OpenGL")]
    public void GpuMetrics_TrackOnlyTheRequestedFrameAndPreservePixels(string backend)
    {
        if (backend == "DX11" && (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost()))
            return;
        if (backend == "Vulkan" && !VulkanPreviewDevice.IsAvailable(out _, forceSoftware: false))
            return;
        if (backend == "OpenGL" && OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        IShaderPreviewDevice device = backend switch
        {
            "DX11" => new D3D11PreviewDevice(),
            "Vulkan" => new VulkanPreviewDevice(forceSoftware: false),
            "OpenGL" => new OpenGlPreviewDevice(forceSoftware: null),
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        var eye = new NumericsVector3(0, 0, 3);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4, 1, .1f, 100);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with { EnableShadows = false, EnableSkybox = false };
        Scene3DShaderFrame Draw(Scene3DShaderRenderOptions settings) =>
            renderer.Render([], view, projection, eye, 63, 63, 0, CancellationToken.None, settings);

        byte[] original = Draw(options).RgbaPixels;
        Assert.Null(renderer.LastFrameGpuMetrics);
        for (int i = 0; i < 2; ++i)
        {
            Assert.Equal(original, Draw(options with { MeasureGpuTime = true }).RgbaPixels);
            var metrics = Assert.IsType<GpuFrameMetrics>(renderer.LastFrameGpuMetrics);
            Assert.Equal(63 * 63 * 4, metrics.ReadbackBytes);
            Assert.True(metrics.UploadBytes > 0);
            Assert.Equal(backend == "OpenGL", metrics.SynchronousReadMilliseconds.HasValue);
            Assert.Equal(backend != "OpenGL", metrics.CpuCopyMilliseconds.HasValue);
            foreach (double time in new[] { metrics.DrawMilliseconds, metrics.PostProcessingMilliseconds,
                         metrics.OutputMilliseconds, metrics.TransferMilliseconds, metrics.WaitMilliseconds,
                         (metrics.CpuCopyMilliseconds ?? metrics.SynchronousReadMilliseconds)!.Value })
                Assert.True(double.IsFinite(time) && time >= 0);
        }
        var drainedPrior = new List<GpuFrameMetrics>();
        renderer.DrainCompletedGpuSamples(drainedPrior, waitPending: true);
        renderer.ClearCompletedGpuSamples();
        renderer.SetRetainCompletedGpuSamples(true);
        var submitOnly = Draw(options with { MeasureGpuTime = true, RequireCpuReadback = false });
        Assert.Empty(submitOnly.RgbaPixels);
        Assert.NotNull(renderer.LastFrameGpuMetrics);
        var drained = new List<GpuFrameMetrics>();
        renderer.DrainCompletedGpuSamples(drained, waitPending: true);
        renderer.SetRetainCompletedGpuSamples(false);
        var zeroReadbackSample = Assert.Single(drained);
        Assert.True(zeroReadbackSample.HasFreshTimestamps);
        Assert.False(zeroReadbackSample.IncludesTransfer);
        Assert.Equal(0, zeroReadbackSample.ReadbackBytes);
        Assert.Equal((ulong)renderer.LastFrameId, zeroReadbackSample.SourceFrameId);

        Assert.Throws<NotSupportedException>(() => Draw(options with { MeasureGpuTime = true, UnifiedMode = false }));
        Assert.Null(renderer.LastFrameGpuMetrics);
        Assert.Throws<NotSupportedException>(() => Draw(options with { MeasureGpuTime = true, UseSharedPresent = true }));
        Assert.Null(renderer.LastFrameGpuMetrics);
        Assert.Equal(original, Draw(options).RgbaPixels);
        Assert.Null(renderer.LastFrameGpuMetrics);
    }

    [Fact]
    public void D3D11SceneRenderer_ReportsFiniteTimesForEveryStage()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        var eye = new NumericsVector3(0f, 0f, 3f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, 1f, 0.1f, 100f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            RequireCpuReadback = true
        };

        var frame = renderer.Render([], view, projection, eye, 32, 32, 0f,
            CancellationToken.None, options, null, 0.1f, 100f);

        Assert.Equal(32 * 32 * 4, frame.RgbaPixels.Length);
        Assert.True(double.IsFinite(renderer.LastFrameCpuMilliseconds));
        Assert.True(double.IsFinite(renderer.LastFramePreparationMilliseconds));
        Assert.True(double.IsFinite(renderer.LastFrameDrawMilliseconds));
        Assert.True(double.IsFinite(renderer.LastFramePostProcessingMilliseconds));
        Assert.True(double.IsFinite(renderer.LastFrameFinalCopyMilliseconds));
        Assert.True(renderer.LastFramePreparationMilliseconds >= 0d);
        Assert.True(renderer.LastFrameDrawMilliseconds >= 0d);
        Assert.True(renderer.LastFramePostProcessingMilliseconds >= 0d);
        Assert.True(renderer.LastFrameFinalCopyMilliseconds >= 0d);
    }

    [Fact]
    public void VulkanSceneRenderer_ReportsFiniteTimesForEveryStage()
    {
        if (!VulkanPreviewDevice.IsAvailable(out _, forceSoftware: false))
        {
            return;
        }

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(new VulkanPreviewDevice(forceSoftware: false));
        var eye = new NumericsVector3(0f, 0f, 3f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, 1f, 0.1f, 100f);
        var options = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            RequireCpuReadback = true
        };

        var frame = renderer.Render([], view, projection, eye, 32, 32, 0f,
            CancellationToken.None, options, null, 0.1f, 100f);

        Assert.Equal(32 * 32 * 4, frame.RgbaPixels.Length);
        Assert.True(double.IsFinite(renderer.LastFrameCpuMilliseconds));
        Assert.True(double.IsFinite(renderer.LastFramePreparationMilliseconds));
        Assert.True(double.IsFinite(renderer.LastFrameDrawMilliseconds));
        Assert.True(double.IsFinite(renderer.LastFramePostProcessingMilliseconds));
        Assert.True(double.IsFinite(renderer.LastFrameFinalCopyMilliseconds));
        Assert.True(renderer.LastFramePreparationMilliseconds >= 0d);
        Assert.True(renderer.LastFrameDrawMilliseconds >= 0d);
        Assert.True(renderer.LastFramePostProcessingMilliseconds >= 0d);
        Assert.True(renderer.LastFrameFinalCopyMilliseconds >= 0d);
    }
}
