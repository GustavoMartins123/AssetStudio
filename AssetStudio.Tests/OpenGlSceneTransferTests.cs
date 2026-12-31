using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;
using Xunit;

namespace AssetStudio.Tests;

public sealed class OpenGlSceneTransferTests
{
    [Fact]
    public void TransferFailureOnlyInvalidatesTheUndeliveredImage()
    {
        using var state = new Scene3DShaderViewSessionState
        {
            Generation = 4, LastAppliedRenderSequence = 12, LastRenderedSignature = 178
        };
        var failure = new Scene3DShaderViewWorker.ViewportTransferException(178, new TimeoutException());
        Assert.False(SceneRenderingCoordinator.AcceptRenderFailure(state, 3, 14, failure));
        Assert.False(SceneRenderingCoordinator.AcceptRenderFailure(state, 4, 11, failure));
        Assert.True(SceneRenderingCoordinator.AcceptRenderFailure(state, 4, 11, new OutOfMemoryException()));
        Assert.Equal(178, state.LastRenderedSignature);
        Assert.True(SceneRenderingCoordinator.AcceptRenderFailure(state, 4, 13, failure));
        Assert.Equal(0, state.LastRenderedSignature);
        state.LastRenderedSignature = 185;
        Assert.True(SceneRenderingCoordinator.AcceptRenderFailure(state, 4, 13, failure));
        Assert.Equal(185, state.LastRenderedSignature);
    }

    [Fact]
    public void DroppingOneGenerationRetiresOnlyItsStorageWithoutWaiting()
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        const int width = 9, height = 5, length = width * height * 4;
        var target = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        try
        {
            var previous = new OpenGlReadbackId(7, 1, width, height);
            var current = new OpenGlReadbackId(8, 1, width, height);
            device.ClearColor(target, new System.Numerics.Vector4(1, 0, 0, 1));
            Assert.True(device.TryQueuePresentationReadback(target, previous));
            device.ClearColor(target, new System.Numerics.Vector4(0, 1, 0, 1));
            Assert.True(device.TryQueuePresentationReadback(target, current));
            Assert.Throws<InvalidOperationException>(() => device.TryCollectPresentation(current, default, true, 0));
            Assert.Equal(2 * length, device.TransferMetrics.ReservedBytes);
            Assert.True(device.TryCollectPresentation(previous, default, true, 0));
            var metrics = device.TransferMetrics;
            Assert.Equal(0, metrics.PollMilliseconds);
            Assert.Equal(0, metrics.CopiedBytes);
            Assert.Equal(1, metrics.Discarded);
            Assert.Equal(1, metrics.Pending);
            Assert.Equal(length, metrics.ReservedBytes);
            byte[] pixels = new byte[length];
            Assert.True(device.TryCollectPresentation(current, pixels, false, 5_000_000_000));
            for (int i = 0; i < length; i++)
                Assert.Equal((byte)(i % 2 == 1 ? 255 : 0), pixels[i]);
            Assert.Equal(1, device.TransferMetrics.Completed);
            Assert.False(device.HasPendingPresentation);
        }
        finally
        {
            device.DestroyTexture(target);
        }
    }

    [Fact]
    public async Task ContinuousRedrawAllowsPendingWorkBetweenFramesWithoutDelayingInteractiveRequests()
    {
        var device = new Scene3DShaderViewTests.RecordingScenePreviewDevice(ShaderPreviewBackendKind.OpenGL, "OpenGL");
        using var worker = new Scene3DShaderViewWorker(() => new ShaderPreviewRenderer.SceneRenderer(device));
        var order = new List<string>();
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var first = worker.ScheduleRender((_, token) =>
        {
            entered.Set();
            release.Wait(token);
            return true;
        });
        Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));
        int Mark(string name)
        {
            order.Add(name);
            return order.Count;
        }
        var capture = worker.InvokeAsync(_ => Mark("capture"));
        var upload = worker.InvokeAsync(_ => Mark("upload"));
        var second = worker.ScheduleRender((_, _) => Mark("render"));
        release.Set();
        await Task.WhenAll(first, second, capture, upload).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(new[] { "capture", "render", "upload" }, order);
    }

    [Fact]
    public async Task WorkerPublishesTheExactCompletedSceneAndDrainsWhileIdle()
    {
        using var worker = new Scene3DShaderViewWorker(viewport: null);
        const int width = 31, height = 17;
        var eye = new System.Numerics.Vector3(0, 0, 3);
        var view = System.Numerics.Matrix4x4.CreateLookAt(eye, System.Numerics.Vector3.Zero, System.Numerics.Vector3.UnitY);
        var projection = System.Numerics.Matrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4, width / (float)height, .1f, 100);
        Scene3DShaderFrame Draw(ShaderPreviewRenderer.SceneRenderer renderer, CancellationToken token) =>
            renderer.Render([], view, projection, eye, width, height, 0, token,
                Scene3DShaderRenderOptions.UnifiedDefault with
                {
                    RequireCpuReadback = true, ReuseReadbackBuffer = true, RetainViewportPixels = true,
                    UseSharedPresent = false
                });

        var reference = await worker.InvokeAsync(r => Draw(r, default));
        var before = await worker.InvokeAsync(r => r.FrameReadback.OpenGl!.TransferMetrics);
        var outcome = await worker.ScheduleViewportRender(4, 11, width, height,
            (renderer, token) => new(false, Draw(renderer, token), false, 15, 0, 0));
        var frame = Assert.IsType<Scene3DShaderFrame>(outcome.Frame);
        Assert.True(ScenePresentationChange.HasPayload(frame, ShaderPreviewBackendKind.OpenGL, true, false));
        Assert.Equal(reference.RgbaPixels, frame.RgbaPixels);
        Assert.NotSame(reference.RgbaPixels, frame.RgbaPixels);
        Assert.Equal(width * height * 4, frame.RgbaPixels.Length);
        worker.RecordViewportReadback(frame);
        var lease = Assert.IsType<SceneFrameReadback.ViewportBuffer>(frame.ViewportBuffer);
        Assert.True(lease.BeginRead(frame));
        try
        {
            frame.CompleteViewportDraw(true);
            frame.CompleteViewportDraw(true);
            Assert.Equal(1, worker.CapturePresentationStats().ReadbackFramesPresented);
        }
        finally
        {
            lease.EndRead();
            lease.Release(frame);
            reference.ViewportBuffer?.Release(reference);
        }
        var after = await worker.InvokeAsync(r => r.FrameReadback.OpenGl!.TransferMetrics);
        Assert.Equal(1, after.Queued - before.Queued);
        Assert.Equal(after.Queued, after.Completed);
        Assert.Equal(0, after.Pending);
        Assert.Equal(width * height * 4, after.CopiedBytes);
        Assert.Equal(before.DirectReads, after.DirectReads);
        Assert.False(worker.IsRenderBusy);
    }

    [Fact]
    public async Task CancellationAfterSubmissionCannotPublishStalePixelsOnResize()
    {
        using var worker = new Scene3DShaderViewWorker(viewport: null);
        using var canceled = new CancellationTokenSource();
        Task<Scene3DShaderRenderOutcome> Submit(int generation, int width, System.Numerics.Vector4 color, CancellationTokenSource? cancel = null) =>
            worker.ScheduleViewportRender(generation, 1, width, 3, (renderer, token) =>
            {
                var readback = renderer.FrameReadback;
                var gl = readback.OpenGl!;
                using var scope = gl.EnterContextScope();
                var target = gl.CreateTexture(new PreviewTextureDesc(width, 3, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                try
                {
                    gl.ClearColor(target, color);
                    byte[] pixels = readback.CompletePresentation(target, width, 3, true, true);
                    var frame = new Scene3DShaderFrame(width, 3, pixels, [], new HashSet<int> { generation },
                        IsUnifiedSceneFrame: true) { ViewportBuffer = readback.FindViewportBuffer(pixels) };
                    cancel?.Cancel();
                    return new(false, frame, false, generation, 1, 0);
                }
                finally { gl.DestroyTexture(target); }
            }, cancel?.Token ?? default);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Submit(1, 17, System.Numerics.Vector4.One, canceled));
        var result = await Submit(2, 13, new System.Numerics.Vector4(0, 0, 0, 1));
        var frame = Assert.IsType<Scene3DShaderFrame>(result.Frame);
        Assert.Equal(2, Assert.Single(frame.RenderedItemIndices));
        Assert.Equal(13 * 3 * 4, frame.RgbaPixels.Length);
        for (int offset = 0; offset < frame.RgbaPixels.Length; offset += 4)
            Assert.Equal(new byte[] { 0, 0, 0, 255 }, frame.RgbaPixels[offset..(offset + 4)]);
        frame.ViewportBuffer!.Release(frame);
        var metrics = await worker.InvokeAsync(r => r.FrameReadback.OpenGl!.TransferMetrics);
        Assert.Equal(2, metrics.Queued);
        Assert.Equal(1, metrics.Completed);
        Assert.Equal(1, metrics.Discarded);
        Assert.Equal(0, metrics.Pending);
    }

    [Fact]
    public async Task HeldViewportRetainsCoverageAndPixelsAcrossWrapAndResize()
    {
        using var worker = new Scene3DShaderViewWorker(viewport: null);
        Task<Scene3DShaderRenderOutcome> Draw(int id, int width) =>
            worker.ScheduleViewportRender(42, id, width, 9, (renderer, token) =>
            {
                var readback = renderer.FrameReadback;
                var coverage = Assert.IsType<BitsetReadOnlySet>(readback.AcquireViewportIndices());
                coverage.Add(id);
                var gl = readback.OpenGl!;
                using var scope = gl.EnterContextScope();
                var target = gl.CreateTexture(new PreviewTextureDesc(width, 9, PreviewTextureFormat.Rgba8Unorm,
                    PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
                try
                {
                    gl.ClearColor(target, new System.Numerics.Vector4(id / 255f, 0, 1, 1));
                    var pixels = readback.CompletePresentation(target, width, 9, true, true);
                    return new(false, new Scene3DShaderFrame(width, 9, pixels, [], coverage, IsUnifiedSceneFrame: true)
                    {
                        ViewportBuffer = readback.FindViewportBuffer(pixels)
                    }, false, id, 1, 0);
                }
                finally { gl.DestroyTexture(target); }
            });
        var held = (await Draw(17, 13)).Frame!;
        for (int id = 18; id <= 28; id++)
        {
            var next = (await Draw(id, id < 24 ? 13 : 21)).Frame!;
            Assert.Equal(id, Assert.Single(next.RenderedItemIndices));
            Assert.Equal(id, next.RgbaPixels[0]);
            next.ViewportBuffer!.Release(next);
        }
        Assert.Equal(17, Assert.Single(held.RenderedItemIndices));
        Assert.Equal(17, held.RgbaPixels[0]);
        held.ViewportBuffer!.Release(held);
        var reserved = await worker.InvokeAsync(r =>
        {
            var gl = r.FrameReadback.OpenGl!;
            gl.ReleaseReadback();
            return gl.TransferMetrics.ReservedBytes;
        });
        Assert.Equal(0, reserved);
    }

    [UnsafeAccessor(UnsafeAccessorKind.Field, Name = "_gl")]
    private static extern ref GlDispatchTable Dispatch(OpenGlPreviewDevice device);

    [Fact]
    public unsafe void PackStateAndImageIdentitySurviveDelayedCollectionAndQueueSaturation()
    {
        using var device = new OpenGlPreviewDevice();
        using var scope = device.EnterContextScope();
        var api = Dispatch(device);
        const uint pack = OpenGlReadback.GL_PIXEL_PACK_BUFFER;
        const int width = 7, height = 5;
        const int length = width * height * 4;
        uint savedFbo = api.GenFramebuffer(), savedBuffer = api.GenBuffer();
        var target = device.CreateTexture(new PreviewTextureDesc(width, height, PreviewTextureFormat.Rgba8Unorm,
            PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        void VerifyPackState()
        {
            Assert.Equal((int)savedFbo, api.GetInteger(0x8CAA));
            Assert.Equal((int)savedBuffer, api.GetInteger(0x88ED));
            Assert.Equal(8, api.GetInteger(GlDispatchTable.GL_PACK_ALIGNMENT));
            Assert.Equal(15, api.GetInteger(0x0D02));
            Assert.Equal(3, api.GetInteger(0x0D03));
            Assert.Equal(1, api.GetInteger(0x0D04));
        }

        try
        {
            byte[] pixels = new byte[length + 8];
            pixels.AsSpan().Fill(0xcd);
            System.Numerics.Vector4[] colors = [new(1, 0, 0, 1), new(0, 1, 0, 1), new(0, 0, 1, 1)];
            for (int i = 0; i < colors.Length; i++)
            {
                device.ClearColor(target, colors[i]);
                api.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, savedFbo);
                api.BindBuffer(pack, savedBuffer);
                api.PixelStorei(GlDispatchTable.GL_PACK_ALIGNMENT, 8);
                api.PixelStorei(0x0D02, 15);
                api.PixelStorei(0x0D03, 3);
                api.PixelStorei(0x0D04, 1);
            api.PixelStorei(0x806B, 2);
            api.PixelStorei(0x806C, 8);
            using (new OpenGlReadback.PixelPackScope(api, layered: true))
            {
                Assert.Equal(0, api.GetInteger(0x806B));
                Assert.Equal(0, api.GetInteger(0x806C));
            }
            Assert.Equal(2, api.GetInteger(0x806B));
            Assert.Equal(8, api.GetInteger(0x806C));
                Assert.True(device.TryQueuePresentationReadback(target, new(5, i, width, height)));
                VerifyPackState();
            }
            Assert.False(device.TryQueuePresentationReadback(target, width, height));
            Assert.Throws<InvalidOperationException>(() =>
                device.TryCollectPresentation(new(6, 0, width, height), pixels, false, 0));
            Assert.Throws<ArgumentException>(() => device.TryCompletePresentationReadbackInto(new byte[length - 1]));
            Assert.Equal(3, device.TransferMetrics.Pending);
            for (int i = 0; i < colors.Length; i++)
            {
                Assert.True(device.TryCollectPresentation(new(5, i, width, height), pixels.AsSpan(4, length),
                    false, 5_000_000_000));
                VerifyPackState();
                for (int j = 0; j < length; j++)
                    Assert.Equal((byte)(j % 4 == i || j % 4 == 3 ? 255 : 0), pixels[j + 4]);
            }
            var exact = device.ReadPixels(target, width, height, PreviewTextureFormat.Rgba8Unorm);
            Assert.Equal(exact, pixels[4..^4]);
            VerifyPackState();
            Assert.False(pixels.AsSpan(0, 4).ContainsAnyExcept((byte)0xcd));
            Assert.False(pixels.AsSpan(length + 4).ContainsAnyExcept((byte)0xcd));
            Assert.Equal(3, device.TransferMetrics.PeakPending);
            Assert.False(device.HasPendingPresentation);
        }
        finally
        {
            api.BindBuffer(pack, 0);
            api.BindFramebuffer(GlDispatchTable.GL_READ_FRAMEBUFFER, 0);
            api.DeleteBuffer(savedBuffer);
            api.DeleteFramebuffer(savedFbo);
            device.DestroyTexture(target);
        }
    }
}
