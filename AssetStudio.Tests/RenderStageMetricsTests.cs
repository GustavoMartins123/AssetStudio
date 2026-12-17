#nullable enable
using System;
using System.Numerics;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;

namespace AssetStudio.Tests;

public sealed class RenderStageMetricsTests
{
    [Fact]
    public void D3D11SceneRenderer_ReportsFiniteTimesForEveryStage()
    {
        if (!OperatingSystem.IsWindows() || !D3D11PreviewDevice.IsSupportedOnCurrentHost())
        {
            return;
        }

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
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

        using var renderer = new D3D11ShaderPreviewRenderer.SceneRenderer(new VulkanPreviewDevice(forceSoftware: false));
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
