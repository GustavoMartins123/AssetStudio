#nullable enable
using System;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia.OpenGL;

namespace AssetStudio.Avalonia
{
    /// <summary>
    /// Vulkan → OpenGL zero-copy GPU presentation bridge for <see cref="MeshPreviewControl"/>.
    /// Imports Vulkan external memory &amp; semaphore handles ONCE per resize into Avalonia's active
    /// OpenGL viewport context via <see cref="VulkanGlZeroCopyInterop"/> and blits directly on GPU
    /// without copying pixels back to the CPU.
    /// </summary>
    public partial class MeshPreviewControl
    {
        internal const int VulkanZeroCopyMaxConsecutiveFailures = 3;

        private VulkanGlZeroCopyInterop? _vulkanGlZeroCopyInterop;
        private volatile bool _vulkanZeroCopyRuntimeDisabled;
        private int _vulkanZeroCopyConsecutiveFailures;
        private long _vulkanZeroCopyLastFailedGeneration;
        private int _vulkanZeroCopyLastFailedWidth;
        private int _vulkanZeroCopyLastFailedHeight;
        private long _vulkanZeroCopyPresentedFrames;
        private VulkanZeroCopyFramePacket _displayedVulkanFrame;
        private VulkanGlImportedSurface? _displayedVulkanSurface;
        private Action<VulkanZeroCopyFramePacket, bool>? _completeDisplayedVulkanFrame;
        private string? _vulkanZeroCopyFallbackReason;
        private Func<VulkanZeroCopyFramePacket, (bool Success, PreviewZeroCopyExportInfo ExportInfo)>? _vulkanExportSlotCallback;
        private Action<VulkanZeroCopyFramePacket, bool>? _vulkanConsumerCompleteCallback;
        private Func<VulkanZeroCopyFramePacket, bool>? _vulkanFenceConsumerCallback;
        private Action<VulkanZeroCopyFramePacket>? _vulkanDiscardCallback;

        internal void ConfigureVulkanZeroCopyCallbacks(
            Func<VulkanZeroCopyFramePacket, (bool Success, PreviewZeroCopyExportInfo ExportInfo)> exportSlotCallback,
            Action<VulkanZeroCopyFramePacket, bool> consumerCompleteCallback,
            Func<VulkanZeroCopyFramePacket, bool> fenceConsumerCallback,
            Action<VulkanZeroCopyFramePacket> discardCallback)
        {
            ArgumentNullException.ThrowIfNull(exportSlotCallback);
            ArgumentNullException.ThrowIfNull(consumerCompleteCallback);
            ArgumentNullException.ThrowIfNull(fenceConsumerCallback);
            ArgumentNullException.ThrowIfNull(discardCallback);
            _vulkanExportSlotCallback = exportSlotCallback;
            _vulkanConsumerCompleteCallback = consumerCompleteCallback;
            _vulkanFenceConsumerCallback = fenceConsumerCallback;
            _vulkanDiscardCallback = discardCallback;
        }

        internal void ClearVulkanZeroCopyCallbacks()
        {
            _vulkanExportSlotCallback = null;
            _vulkanConsumerCompleteCallback = null;
            _vulkanFenceConsumerCallback = null;
            _vulkanDiscardCallback = null;
        }

        internal bool IsRequestedVulkanSize(in VulkanZeroCopyFramePacket packet) =>
            packet.Width == Volatile.Read(ref _lastRequestedSceneShaderWidth) &&
            packet.Height == Volatile.Read(ref _lastRequestedSceneShaderHeight);

        private bool IsDisplayedVulkanFrame(in VulkanZeroCopyFramePacket packet) =>
            _displayedVulkanSurface != null && packet.GenerationId == _displayedVulkanFrame.GenerationId &&
            packet.FrameSequence == _displayedVulkanFrame.FrameSequence;

        private void DiscardPendingVulkanFrame()
        {
            if (pendingScene3DShaderFrame?.VulkanPresentPacket is { } packet && !IsDisplayedVulkanFrame(packet))
                _vulkanDiscardCallback?.Invoke(packet);
        }

        // Only the GL thread can signal completion after the last repaint.
        private void ReleaseDisplayedVulkanFrame()
        {
            if (_displayedVulkanSurface is not { } surface) return;
            var frame = _displayedVulkanFrame;
            var complete = _completeDisplayedVulkanFrame;
            var interop = _vulkanGlZeroCopyInterop;
            _displayedVulkanFrame = default;
            _displayedVulkanSurface = null;
            _completeDisplayedVulkanFrame = null;

            bool signaled = false;
            try
            {
                if (interop != null)
                {
                    signaled = interop.EndSample(surface, waitForGlCompletion: !surface.HasExternalSemaphores);
                }
            }
            finally
            {
                complete?.Invoke(frame, signaled);
            }
        }

        public bool SupportsZeroCopyVulkanInterop =>
            !_vulkanZeroCopyRuntimeDisabled && _vulkanGlZeroCopyInterop?.IsAvailable == true;

        public bool SupportsAnyZeroCopyGpuInterop =>
            SupportsZeroCopyD3D11Interop || SupportsZeroCopyVulkanInterop || SharedOpenGlViewport != null;

        internal string? VulkanZeroCopyUnavailableReason =>
            _vulkanZeroCopyFallbackReason ?? _vulkanGlZeroCopyInterop?.UnavailableReason;

        internal VulkanZeroCopyTelemetry CaptureVulkanViewportTelemetry() => new(
            IsZeroCopyActive: SupportsZeroCopyVulkanInterop,
            HandleType: _vulkanGlZeroCopyInterop switch
            {
                { SupportsMemoryObjectWin32: true } => PreviewZeroCopyHandleType.VulkanOpaqueWin32,
                { SupportsMemoryObjectFd: true } => PreviewZeroCopyHandleType.VulkanOpaqueFd,
                { SupportsEglDmaBufImport: true } => PreviewZeroCopyHandleType.VulkanDmaBufFd,
                _ => PreviewZeroCopyHandleType.None
            },
            UsesExternalSemaphores: _vulkanGlZeroCopyInterop is { SupportsSemaphoreWin32: true } or { SupportsSemaphoreFd: true },
            FallbackReason: VulkanZeroCopyUnavailableReason,
            ZeroCopyFramesPresented: Volatile.Read(ref _vulkanZeroCopyPresentedFrames),
            FallbackReadbackFramesPresented: 0L,
            TotalGpuToCpuBytesCopied: 0L,
            ResizeReallocations: 0L,
            RingBufferAllocations: 0L,
            Handles: VulkanZeroCopyHandleTracker.CaptureSnapshot());

        internal bool InitializeVulkanZeroCopyInterop(GlInterface gl, nint eglDisplay = 0)
        {
            ArgumentNullException.ThrowIfNull(gl);
            return InitializeVulkanZeroCopyInterop(gl.GetProcAddress, eglDisplay);
        }

        internal bool InitializeVulkanZeroCopyInterop(Func<string, nint> getProcAddress, nint eglDisplay = 0)
        {
            ArgumentNullException.ThrowIfNull(getProcAddress);
            DisposeVulkanZeroCopyInterop();

            var candidate = new VulkanGlZeroCopyInterop(getProcAddress, eglDisplay);
            if (candidate.IsAvailable)
            {
                _vulkanGlZeroCopyInterop = candidate;
                _vulkanZeroCopyFallbackReason = null;
                return true;
            }

            _vulkanZeroCopyFallbackReason = candidate.UnavailableReason;
            candidate.Dispose();
            return false;
        }

        internal void DisposeVulkanZeroCopyInterop()
        {
            ReleaseDisplayedVulkanFrame();
            ClearVulkanZeroCopyCallbacks();
            var interop = _vulkanGlZeroCopyInterop;
            _vulkanGlZeroCopyInterop = null;
            _vulkanZeroCopyRuntimeDisabled = false;
            _vulkanZeroCopyConsecutiveFailures = 0;
            _vulkanZeroCopyLastFailedGeneration = 0L;
            _vulkanZeroCopyLastFailedWidth = 0;
            _vulkanZeroCopyLastFailedHeight = 0;

            if (interop != null)
            {
                try
                {
                    interop.Dispose();
                }
                catch
                {
                }
            }
        }

        internal void ReleaseVulkanZeroCopySurfaces()
        {
            ReleaseDisplayedVulkanFrame();
            try
            {
                _vulkanGlZeroCopyInterop?.ReleaseAllSurfaces();
            }
            catch
            {
            }
        }

        private bool TryPresentVulkanZeroCopyFrame(in VulkanZeroCopyFramePacket packet, out bool packetDiscarded)
        {
            packetDiscarded = false;
            if (!packet.IsZeroCopy || packet.GenerationId == 0 || !SupportsZeroCopyVulkanInterop ||
                _vulkanGlZeroCopyInterop is not { } interop || _vulkanConsumerCompleteCallback is not { } complete ||
                !IsRequestedVulkanSize(packet))
                return false;

            if (IsDisplayedVulkanFrame(packet))
            {
                DrawUnifiedFullscreenBlit((int)_displayedVulkanSurface!.GlTexture, alreadyBoundOnUnit0: false);
                return true;
            }

            ReleaseDisplayedVulkanFrame();
            if (!TryResolveVulkanImportedSurface(interop, in packet, _vulkanExportSlotCallback, out var surface) || surface == null)
            {
                if (ShouldDisableVulkanZeroCopyAfterFailure(
                    packet.Width, packet.Height, packet.GenerationId,
                    Volatile.Read(ref _lastRequestedSceneShaderWidth), Volatile.Read(ref _lastRequestedSceneShaderHeight),
                    ref _vulkanZeroCopyConsecutiveFailures, ref _vulkanZeroCopyLastFailedGeneration,
                    ref _vulkanZeroCopyLastFailedWidth, ref _vulkanZeroCopyLastFailedHeight))
                    _vulkanZeroCopyRuntimeDisabled = true;
                _vulkanZeroCopyFallbackReason = $"Vulkan external image import failed (glErr=0x{interop.LastGlError:X4}).";
                return false;
            }

            if (packet.UsesExternalSemaphores && !surface.HasExternalSemaphores &&
                _vulkanFenceConsumerCallback?.Invoke(packet) != true)
            {
                _vulkanZeroCopyFallbackReason = "Vulkan presentation did not complete before the viewport deadline.";
                _vulkanDiscardCallback?.Invoke(packet);
                packetDiscarded = true;
                return false;
            }
            if (!packet.UsesExternalSemaphores && surface.HasExternalSemaphores)
            {
                _vulkanZeroCopyFallbackReason = "The Vulkan frame did not signal the imported OpenGL semaphore.";
                _vulkanDiscardCallback?.Invoke(packet);
                packetDiscarded = true;
                return false;
            }

            uint glTex = interop.BeginSample(surface);
            _displayedVulkanFrame = packet;
            _displayedVulkanSurface = surface;
            _completeDisplayedVulkanFrame = complete;
            DrawUnifiedFullscreenBlit((int)glTex, alreadyBoundOnUnit0: false);
            _vulkanZeroCopyConsecutiveFailures = 0;
            _vulkanZeroCopyLastFailedGeneration = 0L;
            _vulkanZeroCopyFallbackReason = null;
            Interlocked.Increment(ref _vulkanZeroCopyPresentedFrames);
            return true;
        }

        private static bool TryResolveVulkanImportedSurface(
            VulkanGlZeroCopyInterop interop,
            in VulkanZeroCopyFramePacket packet,
            Func<VulkanZeroCopyFramePacket, (bool Success, PreviewZeroCopyExportInfo ExportInfo)>? exportSlotCallback,
            out VulkanGlImportedSurface? surface)
        {
            if (interop.TryGetSurface(packet.GenerationId, out surface) && surface != null)
            {
                if (surface.Width == packet.Width && surface.Height == packet.Height)
                {
                    return true;
                }
                interop.EvictSurface(packet.GenerationId);
                surface = null;
            }

            interop.EvictStaleSurfaces(packet.Width, packet.Height, keepGenerationId: packet.GenerationId);

            if (exportSlotCallback == null)
            {
                return false;
            }

            var (ok, exportInfo) = exportSlotCallback(packet);
            if (!ok || !exportInfo.IsValid || exportInfo.GenerationId != packet.GenerationId ||
                exportInfo.Width != packet.Width || exportInfo.Height != packet.Height || exportInfo.Format != packet.Format)
            {
                VulkanZeroCopyHandleTracker.CloseExportInfoHandles(ref exportInfo);
                return false;
            }

            return interop.TryImportSurface(ref exportInfo, out surface);
        }

        internal static bool ShouldDisableVulkanZeroCopyAfterFailure(
            int frameWidth,
            int frameHeight,
            long generationId,
            int expectedWidth,
            int expectedHeight,
            ref int consecutiveFailures,
            ref long lastFailedGeneration,
            ref int lastFailedWidth,
            ref int lastFailedHeight,
            int maxConsecutiveFailures = VulkanZeroCopyMaxConsecutiveFailures)
        {
            if (expectedWidth > 0 && expectedHeight > 0
                && (frameWidth != expectedWidth || frameHeight != expectedHeight))
            {
                return false;
            }

            if (generationId != 0
                && generationId == lastFailedGeneration
                && frameWidth == lastFailedWidth
                && frameHeight == lastFailedHeight)
            {
                return false;
            }

            lastFailedGeneration = generationId;
            lastFailedWidth = frameWidth;
            lastFailedHeight = frameHeight;
            consecutiveFailures++;
            return consecutiveFailures >= Math.Max(1, maxConsecutiveFailures);
        }
    }
}
