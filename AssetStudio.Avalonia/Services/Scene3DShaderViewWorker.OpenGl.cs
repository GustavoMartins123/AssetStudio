using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Scene3D;

namespace AssetStudio.Avalonia.Services;

internal sealed partial class Scene3DShaderViewWorker
{
    internal sealed class ViewportTransferException(int signature, Exception cause) : Exception(cause.Message, cause)
    {
        internal int Signature { get; } = signature;
        internal ulong CompletedVulkanReadbackBatch { get; init; }
    }

    // Only the owner thread touches the queue, device resources and fences. A pending
    // read owns the result of its exact draw, including all its scene metadata.
    private readonly record struct Transfer(RenderWorkItem Item, ViewportTransferId Id,
        byte[] Pixels, long Started, bool Discard);
    private Queue<Transfer>? _copies;
    private int _pendingCopies;
    private readonly bool _vulkanViewportReadback;
    private ViewportTransferId? _lastVulkanViewport;
    private long _vulkanViewportEpoch;
    private long _deliveredVulkanViewportEpoch;

    // Rendering records its signature before the readback completes. Do not let
    // a canceled image suppress a subsequent draw of the same size and scene.
    internal bool RequiresViewportRedraw => _vulkanViewportReadback &&
        Volatile.Read(ref _deliveredVulkanViewportEpoch) != Volatile.Read(ref _vulkanViewportEpoch);

    internal Task<Scene3DShaderRenderOutcome> ScheduleViewportRender(int generation, long sequence,
        int width, int height, Func<ShaderPreviewRenderer.SceneRenderer, CancellationToken, Scene3DShaderRenderOutcome> work,
        CancellationToken token = default) =>
        ScheduleRenderCore(work, token, _vulkanViewportReadback ||
            _activePresentationPath == Scene3DShaderPresentationPath.OpenGlReadback ||
            (ActiveBackendKind ?? _graphicsRoute.Backend) == ShaderPreviewBackendKind.Direct3D12
            ? new ViewportTransferId(generation, sequence, width, height) : null);

    private bool TransferRingFull => Volatile.Read(ref _pendingCopies) > 0 &&
        Volatile.Read(ref _pendingCopies) >= _renderer?.FrameReadback.TransferCapacity;

    private static Scene3DShaderFrame? TransferFrame(RenderWorkItem item) =>
        (item as RenderWorkItem<Scene3DShaderRenderOutcome>)?.Result.Frame;

    // Called under the scheduling lock. A resize can race an already submitted
    // transfer, including a resize back to an earlier extent before its fence signals.
    private long RegisterViewport(ViewportTransferId? viewport)
    {
        if (!_vulkanViewportReadback || viewport is not { } id) return 0;
        if (_lastVulkanViewport is not { } previous || previous.Generation != id.Generation ||
            previous.Width != id.Width || previous.Height != id.Height)
        {
            _lastVulkanViewport = id;
            Interlocked.Increment(ref _vulkanViewportEpoch);
        }
        return _vulkanViewportEpoch;
    }

    private bool TransferCanceled(RenderWorkItem item) =>
        _disposed || item.CallerToken.IsCancellationRequested || item.Epoch != Volatile.Read(ref _workEpoch) ||
        (_vulkanViewportReadback && item.ViewportEpoch != Volatile.Read(ref _vulkanViewportEpoch));

    private void RetireTransfer(Transfer copy, bool discard, Exception? error = null, ulong completedReadbackBatch = 0)
    {
        _copies!.Dequeue();
        Volatile.Write(ref _pendingCopies, _copies.Count);
        if (_vulkanViewportReadback)
            Volatile.Write(ref _deliveredVulkanViewportEpoch, discard || error != null ? 0 : copy.Item.ViewportEpoch);
        if (!discard && error == null)
        {
            copy.Item.PublishResult();
            return;
        }
        if (TransferFrame(copy.Item) is { } frame) frame.ViewportBuffer?.Release(frame);
        if (error == null)
        {
            copy.Item.Cancel();
            return;
        }
        copy.Item.Fail(copy.Item is RenderWorkItem<Scene3DShaderRenderOutcome> render
            ? new ViewportTransferException(render.Result.Signature, error) { CompletedVulkanReadbackBatch = completedReadbackBatch }
            : error);
    }

    private void CancelTransfers(Exception? error = null)
    {
        if (_copies is not { Count: > 0 }) return;
        try
        {
            var device = _renderer!.FrameReadback;
            using var scope = device.EnterTransferScope();
            device.CancelViewport();
        }
        catch (Exception teardown)
        {
            error ??= teardown;
        }
        while (_copies.TryPeek(out var copy))
            RetireTransfer(copy, true, error);
    }

    private bool _retirementFailed;

    private bool PollOpenGlRetirements()
    {
        if (_disposed || _retirementFailed || _renderer?.FrameReadback?.OpenGl is not { HasRetirements: true } gl)
            return false;
        try
        {
            gl.PollDeferredDestructions();
            return gl.HasRetirements;
        }
        catch (Exception error)
        {
            // The device still owns the unconfirmed batch. Never spin on a failed fence.
            _retirementFailed = true;
            CancelTransfers(error);
            Logger.Warning($"Could not retire OpenGL scene resources: {error.Message}");
            return false;
        }
    }

    private void PumpTransfers()
    {
        if (_copies is not { Count: > 0 } || _disposed) return;
        try
        {
            var device = _renderer!.FrameReadback;
            using var scope = device.EnterTransferScope();
            while (_copies.TryPeek(out var copy))
            {
                bool discard = copy.Discard || TransferCanceled(copy.Item);
                if (!device.CollectViewport(copy.Id, copy.Pixels, discard))
                {
                    if (Stopwatch.GetElapsedTime(copy.Started).TotalMilliseconds < SceneRenderingCoordinator.ActivePresentWatchdogTimeoutMs)
                        break;
                    // A slow transfer must not cancel a newer scene queued behind it.
                    if (!device.CollectViewport(copy.Id, default, true))
                        throw new InvalidOperationException("Lost the pending viewport presentation transfer.");
                    bool canceled = TransferCanceled(copy.Item);
                    RetireTransfer(copy, true, canceled ? null :
                        new TimeoutException($"{ActiveBackendKind} presentation stalled for generation {copy.Id.Generation}, frame {copy.Id.Sequence}."),
                        canceled ? 0 : device.Vulkan?.PollCompletedReadbackBatch() ?? 0);
                    continue;
                }
                RetireTransfer(copy, discard || TransferCanceled(copy.Item));
            }
        }
        catch (Exception error)
        {
            CancelTransfers(error);
        }
    }
}
