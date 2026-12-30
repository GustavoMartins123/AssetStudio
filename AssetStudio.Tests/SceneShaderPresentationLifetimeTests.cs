#nullable enable
using System;
using System.Collections.Generic;
using System.Reflection;
using AssetStudio.Avalonia;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.OpenGl;
using OpenTK;
using OpenTK.Graphics.OpenGL;
using Xunit;

namespace AssetStudio.Tests;

public sealed class SceneShaderPresentationLifetimeTests
{
    [Fact]
    public void SnapshotRetainsOnlyTheCompletedImageAndNeedsNoProducer()
    {
        byte[] pixels = [255, 0, 0, 255, 0, 255, 0, 255];
        var image = MeshPreviewControl.CreateViewportSnapshot(2, 1, pixels);
        Assert.Same(pixels, image.RgbaPixels);
        Assert.True(MeshPreviewControl.IsValidSceneShaderFrame(image));
        Assert.Null(image.OpenGlPresentPacket);
        Assert.Null(image.VulkanPresentPacket);
        Assert.Null(image.ViewportBuffer);
        Assert.Equal(0, image.SharedPresentHandle);
        Assert.Empty(image.RenderedItemIndices);
        Assert.Throws<InvalidOperationException>(() => MeshPreviewControl.CreateViewportSnapshot(2, 2, pixels));
    }

    [Fact]
    public void SceneClearSurvivesReplacementBeforeTheNextPaint()
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var context = OpenGlOffscreenContext.Create();
        using var current = context.EnterScope();
        GL.LoadBindings(new Bindings(context));
        var control = new MeshPreviewControl();
        var frame = CpuFrame();
        control.SetScene3DShaderFrame(frame);
        var upload = AllocateUpload(control, frame);

        control.SetScene3DShaderFrame(null);
        var replacement = CpuFrame();
        control.SetScene3DShaderFrame(replacement);
        Assert.True(GL.IsTexture(upload.Texture));
        Assert.True(ReleasePending(control, replacement));
        AssertReleased(control, upload);
        Assert.True(control.HasPendingScene3DShaderFrame);

        var active = AllocateUpload(control, replacement);
        Assert.True(ReleasePending(control, replacement));
        Assert.True(GL.IsTexture(active.Texture));
        Assert.True(GL.IsBuffer(active.First));
        Assert.True(GL.IsBuffer(active.Second));
        control.SetScene3DShaderFrame(null);
        Assert.True(ReleasePending(control, null));
        AssertReleased(control, active);
    }

    [Fact]
    public void SharedPresentationReleasesUploadsAndReusesTheSurfaceAcrossSlots()
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var context = OpenGlOffscreenContext.Create();
        using var current = context.EnterScope();
        GL.LoadBindings(new Bindings(context));
        var control = new MeshPreviewControl();
        var frame = CpuFrame();
        control.SetScene3DShaderFrame(frame);
        var upload = AllocateUpload(control, frame);

        var shared = frame with { RgbaPixels = [], SharedPresentHandle = 1 };
        control.SetScene3DShaderFrame(shared);
        Assert.False(ReleasePending(control, frame));
        Assert.True(GL.IsTexture(upload.Texture));
        Assert.True(ReleasePending(control, shared));
        AssertReleased(control, upload);

        int texture = CreateTexture(shared);
        Field("sceneShaderAngleSharedTexture").SetValue(control, texture);
        var otherSlot = shared with { SharedPresentHandle = 2 };
        control.SetScene3DShaderFrame(otherSlot);
        Assert.True(ReleasePending(control, otherSlot));
        Assert.True(GL.IsTexture(texture));

        var resized = otherSlot with { Width = 8, Height = 5 };
        control.SetScene3DShaderFrame(resized);
        Assert.True(ReleasePending(control, resized));
        Assert.False(GL.IsTexture(texture));
        Assert.True(control.HasPendingScene3DShaderFrame);
    }

    [Fact]
    public void ResizeReleasesBothUploadBuffersEvenIfOnlyOneNewFrameArrives()
    {
        if (OperatingSystem.IsWindows() && !OpenGlOffscreenContext.IsAvailable(out _))
            return;

        using var context = OpenGlOffscreenContext.Create();
        using var current = context.EnterScope();
        GL.LoadBindings(new Bindings(context));
        var control = new MeshPreviewControl();
        var frame = CpuFrame();
        control.SetScene3DShaderFrame(frame);
        var upload = AllocateUpload(control, frame);

        var next = CpuFrame();
        control.SetScene3DShaderFrame(next);
        Assert.True(ReleasePending(control, next));
        Assert.True(GL.IsTexture(upload.Texture));
        Assert.True(GL.IsBuffer(upload.First));
        Assert.True(GL.IsBuffer(upload.Second));

        var resized = CpuFrame(7, 5);
        control.SetScene3DShaderFrame(resized);
        Assert.True(ReleasePending(control, resized));
        AssertReleased(control, upload);
    }

    private static Scene3DShaderFrame CpuFrame(int width = 16, int height = 9) =>
        new(width, height, new byte[width * height * 4], [], new HashSet<int>(), IsUnifiedSceneFrame: true);

    private static int CreateTexture(Scene3DShaderFrame frame)
    {
        int texture = GL.GenTexture();
        GL.BindTexture(TextureTarget.Texture2D, texture);
        GL.TexImage2D(TextureTarget.Texture2D, 0, PixelInternalFormat.Rgba8, frame.Width, frame.Height,
            0, PixelFormat.Rgba, PixelType.UnsignedByte, IntPtr.Zero);
        GL.BindTexture(TextureTarget.Texture2D, 0);
        return texture;
    }

    private static (int Texture, int First, int Second) AllocateUpload(MeshPreviewControl control, Scene3DShaderFrame frame)
    {
        int texture = CreateTexture(frame);
        var pair = new MeshPreviewControl.SceneShaderPboPair { Pbo0 = GL.GenBuffer(), Pbo1 = GL.GenBuffer() };
        foreach (int buffer in new[] { pair.Pbo0, pair.Pbo1 })
        {
            GL.BindBuffer(BufferTarget.PixelUnpackBuffer, buffer);
            GL.BufferData(BufferTarget.PixelUnpackBuffer, (IntPtr)frame.RgbaPixels.Length, IntPtr.Zero, BufferUsageHint.StreamDraw);
        }
        GL.BindBuffer(BufferTarget.PixelUnpackBuffer, 0);
        Field("sceneShaderColorPbos").SetValue(control, pair);
        Field("sceneShaderColorTexture").SetValue(control, texture);
        Field("uploadedScene3DShaderFrame").SetValue(control, frame);
        Assert.Equal(ErrorCode.NoError, GL.GetError());
        return (texture, pair.Pbo0, pair.Pbo1);
    }

    private static void AssertReleased(MeshPreviewControl control, (int Texture, int First, int Second) upload)
    {
        Assert.False(GL.IsTexture(upload.Texture));
        Assert.False(GL.IsBuffer(upload.First));
        Assert.False(GL.IsBuffer(upload.Second));
        Assert.Null(Field("uploadedScene3DShaderFrame").GetValue(control));
        Assert.Equal(ErrorCode.NoError, GL.GetError());
    }

    private const BindingFlags PrivateInstance = BindingFlags.Instance | BindingFlags.NonPublic;
    private static FieldInfo Field(string name) => typeof(MeshPreviewControl).GetField(name, PrivateInstance)!;

    private static bool ReleasePending(MeshPreviewControl control, Scene3DShaderFrame? frame) =>
        (bool)typeof(MeshPreviewControl).GetMethod("TryReleasePendingSceneShaderTextures", PrivateInstance)!
            .Invoke(control, [frame])!;

    private sealed class Bindings(OpenGlOffscreenContext context) : IBindingsContext
    {
        public IntPtr GetProcAddress(string procName) => context.GetProcAddress(procName);
    }
}
