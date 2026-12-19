#nullable enable
using System;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia;
using Avalonia.Controls;
using Avalonia.OpenGL;
using Avalonia.OpenGL.Controls;
using OpenTK;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia;

internal sealed class VulkanPreviewSurface : OpenGlControlBase
{
    private sealed class Bindings(GlInterface gl) : IBindingsContext
    {
        public nint GetProcAddress(string name) => gl.GetProcAddress(name);
    }

    private VulkanGlZeroCopyInterop? _interop;
    private VulkanGlImportedSurface? _image;
    private int _readFramebuffer;
    private TaskCompletionSource? _pending;
    private VulkanPreviewDevice? _device;
    private GpuTextureHandle _target;

    internal Task PresentAsync(VulkanPreviewDevice device, GpuTextureHandle target, int width, int height)
    {
        if (_pending != null) throw new InvalidOperationException("A Vulkan preview is already pending.");
        if (_image != null && (_target != target || _device != device || _image.Width != width || _image.Height != height))
            throw new InvalidOperationException("Release the imported Vulkan image before changing the preview target.");
        _device = device;
        _target = target;
        _pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
        RequestNextFrameRendering();
        return _pending.Task;
    }

    internal void CancelPending()
    {
        _pending?.TrySetCanceled();
        _pending = null;
    }

    protected override void OnOpenGlInit(GlInterface gl)
    {
        GL.LoadBindings(new Bindings(gl));
        _interop = new VulkanGlZeroCopyInterop(gl.GetProcAddress);
        _readFramebuffer = GL.GenFramebuffer();
    }

    private VulkanGlImportedSurface Import(VulkanPreviewDevice device, VulkanGlZeroCopyInterop interop)
    {
        if (!interop.IsCompatibleWithVulkanDevice(device.ZeroCopyCapabilities, out string? error))
            throw new NotSupportedException(error);
        if (!interop.SupportsExternalSemaphores || !device.TryExportTextureZeroCopy(_target, out var exported))
            throw new NotSupportedException("The Vulkan preview requires an exportable image and semaphores.");
        if (!interop.TryImportSurface(ref exported, out var image) || image is not { HasExternalSemaphores: true })
            throw new InvalidOperationException($"Vulkan preview import failed with OpenGL error 0x{interop.LastGlError:X}.");
        return image;
    }

    protected override void OnOpenGlRender(GlInterface gl, int fb)
    {
        if (_pending is not { } pending || _device is not { } device) return;
        _pending = null;
        try
        {
            var interop = _interop ?? throw new InvalidOperationException("The viewport is not initialized.");
            using var scope = device.EnterContextScope();
            var image = _image ??= Import(device, interop);
            GL.BindFramebuffer(FramebufferTarget.ReadFramebuffer, _readFramebuffer);
            GL.FramebufferTexture2D(FramebufferTarget.ReadFramebuffer, FramebufferAttachment.ColorAttachment0,
                TextureTarget.Texture2D, (int)image.GlTexture, 0);
            if (GL.CheckFramebufferStatus(FramebufferTarget.ReadFramebuffer) != FramebufferErrorCode.FramebufferComplete)
                throw new InvalidOperationException("The imported Vulkan image cannot be read by the viewport.");
            if (!device.SubmitSharedTextureForPresent(_target))
                throw new InvalidOperationException("The Vulkan preview did not signal the shared semaphore.");
            interop.BeginSample(image);
            try
            {
                GL.BindFramebuffer(FramebufferTarget.DrawFramebuffer, fb);
                double scale = TopLevel.GetTopLevel(this)!.RenderScaling;
                int width = Math.Max(1, (int)(Bounds.Width * scale));
                int height = Math.Max(1, (int)(Bounds.Height * scale));
                GL.BlitFramebuffer(0, image.Height, image.Width, 0, 0, 0, width, height,
                    ClearBufferMask.ColorBufferBit, BlitFramebufferFilter.Nearest);
                if (GL.GetError() is { } err && err != ErrorCode.NoError)
                    throw new InvalidOperationException($"Vulkan preview transfer failed with {err}.");
            }
            finally
            {
                bool signaled = interop.EndSample(image);
                device.CompleteSharedTexturePresent(_target, signaled);
                if (!signaled) throw new InvalidOperationException("The viewport did not release the Vulkan image.");
            }
            pending.SetResult();
        }
        catch (Exception e) { pending.SetException(e); }
        finally { GL.BindFramebuffer(FramebufferTarget.Framebuffer, fb); }
    }

    protected override void OnOpenGlDeinit(GlInterface gl)
    {
        if (_readFramebuffer != 0) GL.DeleteFramebuffer(_readFramebuffer);
        _interop?.Dispose();
        Clear();
    }

    protected override void OnOpenGlLost() => Clear();

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        CancelPending();
        base.OnDetachedFromVisualTree(e);
    }

    private void Clear()
    {
        CancelPending();
        _device = null;
        _target = default;
        _image = null;
        _interop = null;
        _readFramebuffer = 0;
    }
}
