using System;
using System.Threading;
using System.Threading.Tasks;

namespace AssetStudio.Avalonia.Services.Scene3D;

internal sealed class ScenePresentationChange(ShaderPreviewBackendKind backend, bool expectGeometry = false)
{
    private readonly TaskCompletionSource _completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly TaskCompletionSource _submitted = new(TaskCreationOptions.RunContinuationsAsynchronously);
    internal Task Completion => _completion.Task;
    internal bool CanPresentContent(int objects, bool preparing)
    {
        if (!expectGeometry || objects > 0) return true;
        if (!preparing) Fail(new InvalidOperationException("The new renderer did not draw any of the previous scene's geometry."));
        return false;
    }

    internal void Submitted() => _submitted.TrySetResult();
    // Exhausted present slots are already transport time, even without a submitted image.
    internal void TransportBusy() => _submitted.TrySetResult();

    internal async Task WaitAsync(TimeSpan presentationTimeout, CancellationToken token)
    {
        // Preparing a large scene is not time spent waiting for the compositor.
        await Task.WhenAny(_submitted.Task, Completion).WaitAsync(token).ConfigureAwait(false);
        await Completion.WaitAsync(presentationTimeout, token).ConfigureAwait(false);
    }

    internal void Confirm(ShaderPreviewBackendKind? actual)
    {
        if (actual == backend) _completion.TrySetResult();
        else Fail(new InvalidOperationException($"Expected {backend}, received {actual}."));
    }

    internal void Fail(Exception exception) => _completion.TrySetException(exception);
    internal void Cancel() => _completion.TrySetCanceled();

    internal static bool IsCurrent(int generation, int currentGeneration, long sequence, long latest,
        int width, int height, (int Width, int Height) requested) =>
        generation == currentGeneration && sequence == latest && width > 0 && height > 0
        && requested == (width, height);

    internal static bool HasPayload(Scene3DShaderFrame? frame, ShaderPreviewBackendKind? backend,
        bool viewportAvailable, bool sharedViewportActive)
    {
        if (frame is not { Width: > 0, Height: > 0, IsUnifiedSceneFrame: true }) return false;
        if (frame.D3D12Composition is { } bridge)
            return backend == ShaderPreviewBackendKind.Direct3D12 && bridge.Active && bridge.SharedHandle != 0 &&
                bridge.Id.Width == frame.Width && bridge.Id.Height == frame.Height && bridge.Slot >= 0 && bridge.Ready > 0 &&
                frame.SharedPresentHandle == 0 && frame.OpenGlPresentPacket == null && frame.VulkanPresentPacket == null &&
                frame.RgbaPixels.Length == 0;
        if (frame.VulkanPresentPacket is { } packet)
        {
            if (backend != ShaderPreviewBackendKind.Vulkan || packet.Width != frame.Width
                || packet.Height != frame.Height || frame.OpenGlPresentPacket != null || frame.SharedPresentHandle != 0)
                return false;
            if (packet.IsZeroCopy)
                return packet.GenerationId > 0 && packet.FrameSequence > 0 && packet.SlotIndex >= 0
                    && packet.VulkanTexture.IsValid;
        }
        if (frame.SharedPresentHandle != 0)
            return backend == ShaderPreviewBackendKind.Direct3D11 && frame.PresentSlotIndex >= 0
                && frame.OpenGlPresentPacket == null;
        if (!viewportAvailable) return false;
        if (frame.OpenGlPresentPacket is { } gl)
            return backend == ShaderPreviewBackendKind.OpenGL && sharedViewportActive
                && gl.CanPresent(frame.Width, frame.Height);
        return backend.HasValue && frame.RgbaPixels is { } pixels
            && pixels.LongLength / 4 >= (long)frame.Width * frame.Height;
    }
}
