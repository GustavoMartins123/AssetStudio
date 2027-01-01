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

    [Theory]
    [InlineData("DX11")]
    [InlineData("DX12")]
    [InlineData("Vulkan")]
    public void UnifiedSceneRenderer_DirectAdditiveTimingBreakdown_TracksRecordAndReadbackWithoutResidualSubtraction(string backend)
    {
        if (backend == "DX11")
        {
            if (!OperatingSystem.IsWindows()) return;
            GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        }
        else if (backend == "DX12")
        {
            if (!OperatingSystem.IsWindows()) return;
            Assert.True(Environment.Is64BitProcess, "Direct3D 12 requires a 64-bit Windows process.");
            GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D12);
        }
        else if (backend == "Vulkan")
        {
            GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Vulkan);
        }

        IShaderPreviewDevice device = backend switch
        {
            "DX11" => new D3D11PreviewDevice(),
            "DX12" => new D3D12PreviewDevice(forceSoftware: false),
            "Vulkan" => new VulkanPreviewDevice(forceSoftware: false),
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };
        using var renderer = new ShaderPreviewRenderer.SceneRenderer(device);
        var eye = new NumericsVector3(0f, 0f, 3f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4f, 1f, 0.1f, 100f);

        foreach (bool measureGpu in new[] { false, true })
        {
            foreach (bool readback in new[] { true, false })
            {
                var options = Scene3DShaderRenderOptions.UnifiedDefault with
                {
                    EnableShadows = false,
                    EnableSkybox = false,
                    MeasureGpuTime = measureGpu,
                    RequireCpuReadback = readback
                };
                var frame = renderer.Render([], view, projection, eye, 48, 48, 0f, CancellationToken.None, options);
                var b = renderer.LastFrameTimingBreakdown;

                Assert.Equal(readback ? 48 * 48 * 4 : 0, frame.RgbaPixels.Length);
                Assert.Equal(b.CommandRecordMilliseconds, renderer.LastFrameRecordMilliseconds);
                Assert.Equal(b.CullAndPackMilliseconds, renderer.LastFrameCullAndPackMilliseconds);
                Assert.Equal(b.BufferUploadMilliseconds, renderer.LastFrameBufferUploadMilliseconds);
                Assert.Equal(b.ReadbackCopyMilliseconds, renderer.LastFrameReadbackCopyMilliseconds);
                Assert.Equal(b.SubmitMilliseconds, renderer.LastFrameSubmitMilliseconds);
                Assert.Equal(b.PresentMilliseconds, renderer.LastFramePresentMilliseconds);

                foreach (double v in new[]
                {
                    b.PreparationMilliseconds, b.CullAndPackMilliseconds, b.BufferUploadMilliseconds,
                    b.CommandRecordMilliseconds, b.SubmitMilliseconds, b.WaitMilliseconds,
                    b.ReadbackCopyMilliseconds, b.PresentMilliseconds
                })
                {
                    Assert.True(double.IsFinite(v) && v >= 0.0, $"[{backend}] Non-finite or negative timing component: {v}");
                }

                Assert.True(b.AdditiveTotalMilliseconds > 0.0);
                // Mutually exclusive buckets must conserve wall-clock frame time without double-counting GPU waits.
                Assert.True(b.AdditiveTotalMilliseconds <= renderer.LastFrameCpuMilliseconds + 1.0,
                    $"[{backend} measureGpu={measureGpu} readback={readback}] AdditiveTotalMilliseconds ({b.AdditiveTotalMilliseconds:F3} ms) exceeded LastFrameCpuMilliseconds ({renderer.LastFrameCpuMilliseconds:F3} ms) — check for wait double-counting.");
                if (readback)
                {
                    Assert.True(b.ReadbackCopyMilliseconds > 0.0,
                        $"[{backend} measureGpu={measureGpu}] Expected explicit ReadbackCopyMilliseconds > 0 during CPU readback.");
                }
                else
                {
                    Assert.Equal(0.0, b.ReadbackCopyMilliseconds);
                    Assert.True(b.SubmitMilliseconds > 0.0,
                        $"[{backend} measureGpu={measureGpu}] Expected explicit SubmitMilliseconds > 0 in submit-only mode.");
                }
            }
        }
    }

    [Theory]
    [InlineData("DX11")]
    [InlineData("DX12")]
    [InlineData("Vulkan")]
    public void MapDynamicBuffer_RecordsExactWrittenBytesOnce_AcrossBackends(string backend)
    {
        if (backend == "DX11")
        {
            if (!OperatingSystem.IsWindows()) return;
            GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);
        }
        else if (backend == "DX12")
        {
            if (!OperatingSystem.IsWindows()) return;
            Assert.True(Environment.Is64BitProcess, "Direct3D 12 requires a 64-bit Windows process.");
            GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D12);
        }
        else if (backend == "Vulkan")
        {
            GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Vulkan);
        }

        using IShaderPreviewDevice device = backend switch
        {
            "DX11" => new D3D11PreviewDevice(),
            "DX12" => new D3D12PreviewDevice(forceSoftware: false),
            "Vulkan" => new VulkanPreviewDevice(forceSoftware: false),
            _ => throw new ArgumentOutOfRangeException(nameof(backend))
        };

        using var scope = device.EnterContextScope();
        byte[] zeros = new byte[4096];
        var dynamicBuf = device.CreateBuffer(zeros, PreviewBufferKind.Constant, mutable: true);
        try
        {
            using var profiler = GpuFrameProfiler.Create(device);
            profiler.RetainCompletedSamples = true;

            profiler.Begin(1);
            profiler.BeginDraw();

            const int writtenSlice = 512;
            byte[] slicePattern = new byte[writtenSlice];
            Array.Fill(slicePattern, (byte)0x5A);
            nint mapped = device.MapDynamicBuffer(dynamicBuf, noOverwrite: false);
            Assert.NotEqual(nint.Zero, mapped);
            System.Runtime.InteropServices.Marshal.Copy(slicePattern, 0, mapped, writtenSlice);
            device.UnmapDynamicBuffer(dynamicBuf, writtenSlice);

            profiler.BeginPostProcessing();
            profiler.BeginOutput();
            profiler.EndOutputWithoutTransfer();
            device.SubmitOffscreenFrame();
            _ = profiler.Complete();

            // Second frame: 1-arg UnmapDynamicBuffer falls back to full buffer size rather than reporting 0.
            profiler.Begin(2);
            profiler.BeginDraw();
            nint mapped2 = device.MapDynamicBuffer(dynamicBuf, noOverwrite: false);
            Assert.NotEqual(nint.Zero, mapped2);
            device.UnmapDynamicBuffer(dynamicBuf);
            profiler.BeginPostProcessing();
            profiler.BeginOutput();
            profiler.EndOutputWithoutTransfer();
            device.SubmitOffscreenFrame();
            _ = profiler.Complete();

            var samples = new List<GpuFrameMetrics>();
            profiler.DrainPending(samples);
            var frame1Sample = Assert.Single(samples, s => s.SourceFrameId == 1UL);
            var frame2Sample = Assert.Single(samples, s => s.SourceFrameId == 2UL);
            Assert.Equal(writtenSlice, frame1Sample.UploadBytes);
            Assert.Equal(zeros.Length, frame2Sample.UploadBytes);
        }
        finally
        {
            device.DestroyBuffer(dynamicBuf);
        }
    }

    [Fact]
    public void D3D11FallbackSceneRenderer_UploadBytes_IncludesCbRingDynamicWrites()
    {
        if (!OperatingSystem.IsWindows())
            return;
        GraphicsTestProfile.AssertBackendAvailable(ShaderPreviewBackendKind.Direct3D11);

        using var renderer = new ShaderPreviewRenderer.SceneRenderer(new D3D11PreviewDevice());
        ShaderPreviewRenderer.Vertex[] verts =
        [
            new(new(-1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), System.Numerics.Vector4.One, default, BlendWeights: System.Numerics.Vector4.UnitX),
            new(new( 1f, -1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), System.Numerics.Vector4.One, default, BlendWeights: System.Numerics.Vector4.UnitX),
            new(new( 0f,  1f, 0f, 1f), new(0f, 0f, 1f, 0f), new(1f, 0f, 0f, 1f), System.Numerics.Vector4.One, default, BlendWeights: System.Numerics.Vector4.UnitX)
        ];
        renderer.SetFallbackMaterial(1, new FallbackPbrMaterialData(
            BaseColorLinear: new(0.8f, 0.2f, 0.2f, 1f),
            EmissionColorLinear: default,
            UvScaleOffset: new(1f, 1f, 0f, 0f),
            IsDoubleSided: true));

        // Use distinct meshes with GPU culling disabled so every FallbackObjectCb is packed via PackStructToRing
        // into the CB ring buffer (256 * 256 B aligned = 65,536 B) and verify UploadBytes records it ONCE (no double-counting).
        const int count = 256;
        var draws = new Scene3DShaderDraw[count];
        for (int i = 0; i < count; i++)
        {
            renderer.AddMesh(i + 1, verts, [0u, 1u, 2u]);
            float x = (i % 16 - 8) * 0.5f;
            float y = (i / 16 - 8) * 0.5f;
            draws[i] = new Scene3DShaderDraw(
                i, 1, i + 1,
                NumericsMatrix4x4.CreateScale(0.2f) * NumericsMatrix4x4.CreateTranslation(x, y, 0f),
                5f,
                IsFallbackPbr: true,
                CastShadows: 0,
                ReceiveShadows: 0);
        }

        var eye = new NumericsVector3(0f, 0f, 12f);
        var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
        var projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 3f, 1f, 0.1f, 100f);
        var opts = Scene3DShaderRenderOptions.UnifiedDefault with
        {
            EnableShadows = false,
            EnableSkybox = false,
            EnableGpuOcclusionCulling = false,
            MeasureGpuTime = true,
            RequireCpuReadback = true
        };

        // Warm-up then measure steady-state frame upload bytes including CB ring object slices (256 * 256 B = 65,536 B).
        _ = renderer.Render(draws, view, projection, eye, 64, 64, 0f, CancellationToken.None, opts);
        _ = renderer.Render(draws, view, projection, eye, 64, 64, 0.1f, CancellationToken.None, opts);
        var metrics = Assert.IsType<GpuFrameMetrics>(renderer.LastFrameGpuMetrics);
        const long expectedRingObjectBytes = count * 256L;
        Assert.True(renderer.LastFrameCbRingMapCount > 0, "Expected DX11 CB ring mapping to be active.");
        Assert.True(metrics.UploadBytes >= expectedRingObjectBytes,
            $"Expected DX11 UploadBytes ({metrics.UploadBytes}) to include CB ring PackStructToRing writes (>= {expectedRingObjectBytes}).");
        // If PackStructToRing double-counted alongside UnmapDynamicBuffer, UploadBytes would exceed 2 * expectedRingObjectBytes (> 131,072 B).
        Assert.True(metrics.UploadBytes < expectedRingObjectBytes + 16_384L,
            $"Expected DX11 UploadBytes ({metrics.UploadBytes}) to count CB ring dynamic writes once without double-counting (< {expectedRingObjectBytes + 16_384L}).");
    }
}
