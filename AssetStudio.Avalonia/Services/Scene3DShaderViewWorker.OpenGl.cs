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
    }

    // Only the owner thread touches the queue, device resources and fences. A pending
    // read owns the result of its exact draw, including all its scene metadata.
    private readonly record struct Transfer(RenderWorkItem Item, ViewportTransferId Id,
        byte[] Pixels, long Started, bool Discard);
    private Queue<Transfer>? _copies;
    private int _pendingCopies;

    internal Task<Scene3DShaderRenderOutcome> ScheduleViewportRender(int generation, long sequence,
        int width, int height, Func<ShaderPreviewRenderer.SceneRenderer, CancellationToken, Scene3DShaderRenderOutcome> work,
        CancellationToken token = default) =>
        ScheduleRenderCore(work, token, _activePresentationPath == Scene3DShaderPresentationPath.OpenGlReadback ||
            (ActiveBackendKind ?? _graphicsRoute.Backend) == ShaderPreviewBackendKind.Direct3D12
            ? new ViewportTransferId(generation, sequence, width, height) : null);

    private bool TransferRingFull => Volatile.Read(ref _pendingCopies) > 0 &&
        Volatile.Read(ref _pendingCopies) >= _renderer?.FrameReadback.TransferCapacity;

    private static Scene3DShaderFrame? TransferFrame(RenderWorkItem item) =>
        (item as RenderWorkItem<Scene3DShaderRenderOutcome>)?.Result.Frame;

    private void RetireTransfer(Transfer copy, bool discard, Exception? error = null)
    {
        _copies!.Dequeue();
        Volatile.Write(ref _pendingCopies, _copies.Count);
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
            ? new ViewportTransferException(render.Result.Signature, error)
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
                bool discard = copy.Discard || copy.Item.CallerToken.IsCancellationRequested
                    || copy.Item.Epoch != Volatile.Read(ref _workEpoch);
                if (!device.CollectViewport(copy.Id, copy.Pixels, discard))
                {
                    if (Stopwatch.GetElapsedTime(copy.Started).TotalMilliseconds < SceneRenderingCoordinator.ActivePresentWatchdogTimeoutMs)
                        break;
                    // A slow transfer must not cancel a newer scene queued behind it.
                    if (!device.CollectViewport(copy.Id, default, true))
                        throw new InvalidOperationException("Lost the pending viewport presentation transfer.");
                    bool canceled = _disposed || copy.Item.CallerToken.IsCancellationRequested
                        || copy.Item.Epoch != Volatile.Read(ref _workEpoch);
                    RetireTransfer(copy, true, canceled ? null :
                        new TimeoutException($"{ActiveBackendKind} presentation stalled for generation {copy.Id.Generation}, frame {copy.Id.Sequence}."));
                    continue;
                }
                RetireTransfer(copy, discard || _disposed || copy.Item.CallerToken.IsCancellationRequested
                    || copy.Item.Epoch != Volatile.Read(ref _workEpoch));
            }
        }
        catch (Exception error)
        {
            CancelTransfers(error);
        }
    }
}
