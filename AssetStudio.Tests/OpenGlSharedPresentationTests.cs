#nullable enable
using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using Xunit;
using NumericsMatrix4x4 = System.Numerics.Matrix4x4;
using NumericsVector3 = System.Numerics.Vector3;
using NumericsVector4 = System.Numerics.Vector4;

namespace AssetStudio.Tests;

public sealed class OpenGlSharedPresentationTests
{
    [Fact]
    public void SharedViewportReleasesReadbackTextureAndRecreatesItAtTheCaptureSize()
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var consumer = OpenGlOffscreenContext.Create();
        using var current = consumer.EnterScope();
        using var viewport = OpenGlOffscreenContext.Viewport.Capture(consumer.GetProcAddress);
        using var worker = new Scene3DShaderViewWorker(viewport);
        Scene3DShaderFrame Draw(int size, bool shared) => worker.InvokeAsync(renderer =>
        {
            var eye = new NumericsVector3(0, 0, 3);
            var view = NumericsMatrix4x4.CreateLookAt(eye, NumericsVector3.Zero, NumericsVector3.UnitY);
            var projection = NumericsMatrix4x4.CreatePerspectiveFieldOfView(MathF.PI / 4, 1, .1f, 100);
            return renderer.Render([], view, projection, eye, size, size, 0f, CancellationToken.None,
                Scene3DShaderRenderOptions.UnifiedDefault with
                {
                    EnableShadows = false, EnableSkybox = false,
                    UseSharedPresent = shared, RequireCpuReadback = !shared
                });
        }).GetAwaiter().GetResult();

        long TextureBytes() => worker.InvokeAsync(renderer => renderer.CaptureMemoryMetrics().TextureBytes)
            .GetAwaiter().GetResult();
        Assert.Equal(13 * 13 * 4, Draw(13, false).RgbaPixels.Length);
        // Allocate both shared textures before comparing live memory.
        for (int i = 0; i < 2; i++)
        {
            var frame = Draw(31, true);
            Assert.Empty(frame.RgbaPixels);
            Assert.True(frame.OpenGlPresentPacket.HasValue);
            frame.OpenGlPresentPacket.Value.Release();
        }
        long before = TextureBytes();
        var captured = Draw(31, false);
        Assert.Equal(31 * 31 * 4, captured.RgbaPixels.Length);
        Assert.Equal(31 * 31 * 4, TextureBytes() - before);
        Assert.Null(captured.OpenGlPresentPacket);
        var sharedAgain = Draw(31, true);
        Assert.True(sharedAgain.OpenGlPresentPacket.HasValue);
        sharedAgain.OpenGlPresentPacket.Value.Release();
        Assert.Equal(before, TextureBytes());
    }

    [Fact]
    public Task SharedTexture_PreservesColorsAcrossRepaintsResizeAndDroppedFrames()
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return Task.CompletedTask;

        return Task.Factory.StartNew(VerifySharedTexture, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    private static void VerifySharedTexture()
    {
        using var consumer = OpenGlOffscreenContext.Create();
        using var current = consumer.EnterScope();
        using var viewport = OpenGlOffscreenContext.Viewport.Capture(consumer.GetProcAddress);
        OpenGlPreviewDevice? producer = null;
        using var worker = new Scene3DShaderViewWorker(() =>
            new ShaderPreviewRenderer.SceneRenderer(producer = new OpenGlPreviewDevice(viewport), enableSharedPresent: true));

        OpenGlPreviewDevice.PresentPacket Render(int width, int height, NumericsVector4 color) =>
            worker.ScheduleRender((renderer, _) =>
            {
                Assert.True(renderer.SupportsSharedPresent);
                using var scope = producer!.EnterContextScope();
                var slot = producer.AcquirePresentation(width, height);
                producer.ClearColor(slot.Target, color);
                return slot.Publish();
            }).GetAwaiter().GetResult();

        var bind = Marshal.GetDelegateForFunctionPointer<BindTexture>(consumer.GetProcAddress("glBindTexture"));
        var getSize = Marshal.GetDelegateForFunctionPointer<GetTextureParameter>(consumer.GetProcAddress("glGetTexLevelParameteriv"));
        var getPixels = Marshal.GetDelegateForFunctionPointer<GetTextureImage>(consumer.GetProcAddress("glGetTexImage"));
        int Check(OpenGlPreviewDevice.PresentPacket packet, int width, int height, uint expected)
        {
            int texture = 0;
            Assert.True(packet.Draw(viewport, id =>
            {
                const uint target = GlDispatchTable.GL_TEXTURE_2D;
                texture = id;
                bind(target, id);
                getSize(target, 0, 0x1000, out int actualWidth);
                getSize(target, 0, 0x1001, out int actualHeight);
                Assert.Equal(width, actualWidth);
                Assert.Equal(height, actualHeight);
                var pixels = GC.AllocateArray<uint>(width * height, pinned: true);
                getPixels(target, 0, GlDispatchTable.GL_RGBA, GlDispatchTable.GL_UNSIGNED_BYTE,
                    Marshal.UnsafeAddrOfPinnedArrayElement(pixels, 0));
                bind(target, 0);
                consumer.Gl.CheckError("shared viewport read");
                Assert.False(pixels.AsSpan().ContainsAnyExcept(expected));
            }));
            return texture;
        }

        var red = Render(257, 129, new NumericsVector4(1, 0, 0, 1));
        Assert.True(red.CanPresent(257, 129));
        Assert.False(red.CanPresent(129, 257));
        var blue = Render(257, 129, new NumericsVector4(0, 0, 1, 1));
        Assert.Throws<OpenGlPreviewDevice.OpenGlPresentBusyException>(() => Render(257, 129, NumericsVector4.One));
        int first = Check(red, 257, 129, 0xff0000ff);
        byte[] detached = worker.InvokeAsync(_ => red.CopyForTransition(viewport, 257, 129)).GetAwaiter().GetResult();
        Assert.Equal(first, Check(red, 257, 129, 0xff0000ff));
        Assert.NotEqual(first, Check(blue, 257, 129, 0xffff0000));
        red.Release();
        var green = Render(257, 129, new NumericsVector4(0, 1, 0, 1));
        Assert.False(red.CanPresent(257, 129));
        Assert.Equal(first, Check(green, 257, 129, 0xff00ff00));
        Assert.Equal(257 * 129 * 4, detached.Length);
        Assert.False(MemoryMarshal.Cast<byte, uint>(detached.AsSpan()).ContainsAnyExcept(0xff0000ffu));
        Assert.False(red.Draw(viewport, _ => Assert.Fail("Stale frame was presented.")));
        red.Release();
        blue.Release();
        var dropped = Render(13, 7, NumericsVector4.Zero);
        dropped.Release();
        Check(green, 257, 129, 0xff00ff00);
        green.Release();
        var resized = Render(13, 7, NumericsVector4.One);
        Check(resized, 13, 7, 0xffffffff);
        using var replacement = OpenGlOffscreenContext.Viewport.Capture(consumer.GetProcAddress);
        Assert.False(resized.Draw(replacement, _ => Assert.Fail("Wrong share group was accepted.")));
        viewport.Dispose();
        Assert.False(resized.CanPresent(13, 7));
        Assert.False(resized.Draw(viewport, _ => Assert.Fail("Destroyed viewport was accepted.")));
        Assert.Throws<ObjectDisposedException>(() => viewport.CreateShared());
        resized.Release();
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void BindTexture(uint target, int texture);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void GetTextureParameter(uint target, int level, int parameter, out int value);
    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void GetTextureImage(uint target, int level, uint format, uint type, nint pixels);
}
