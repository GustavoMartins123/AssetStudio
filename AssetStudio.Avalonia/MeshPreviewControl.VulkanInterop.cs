#nullable enable
using System;
using System.Threading;
using AssetStudio.Avalonia.Services;
using AssetStudio.Avalonia.Services.Vulkan;
using Avalonia.OpenGL;
using OpenTK.Graphics.OpenGL;

namespace AssetStudio.Avalonia
{
    /// <summary>
    /// Vulkan → OpenGL zero-copy GPU presentation bridge for <see cref="MeshPreviewControl"/>.
    /// Imports Vulkan external memory &amp; semaphore handles ONCE per resize into Avalonia's active
    /// OpenGL viewport context via <see cref="VulkanGlZeroCopyInterop"/> and blits directly on GPU
    /// with zero <c>ReadPixels</c> stalls, falling back deterministically to the reusable ring-buffer
    /// PBO upload path only when the host driver lacks external memory interop.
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
        private long _vulkanFallbackReadbackFrames;
        private long _vulkanFallbackGpuToCpuBytes;
        private long _vulkanLastPresentedFrameSequence;
        private string? _vulkanZeroCopyFallbackReason;
        private Func<int, (bool Success, PreviewZeroCopyExportInfo ExportInfo)>? _vulkanExportSlotCallback;
        private Action<int, bool>? _vulkanConsumerCompleteCallback;
        private Action<int>? _vulkanFenceConsumerCallback;

        internal void ConfigureVulkanZeroCopyCallbacks(
            Func<int, (bool Success, PreviewZeroCopyExportInfo ExportInfo)> exportSlotCallback,
            Action<int, bool> consumerCompleteCallback,
            Action<int> fenceConsumerCallback)
        {
            ArgumentNullException.ThrowIfNull(exportSlotCallback);
            ArgumentNullException.ThrowIfNull(consumerCompleteCallback);
            ArgumentNullException.ThrowIfNull(fenceConsumerCallback);
            _vulkanExportSlotCallback = exportSlotCallback;
            _vulkanConsumerCompleteCallback = consumerCompleteCallback;
            _vulkanFenceConsumerCallback = fenceConsumerCallback;
        }

        internal void ClearVulkanZeroCopyCallbacks()
        {
            _vulkanExportSlotCallback = null;
            _vulkanConsumerCompleteCallback = null;
            _vulkanFenceConsumerCallback = null;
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
            FallbackReadbackFramesPresented: Volatile.Read(ref _vulkanFallbackReadbackFrames),
            TotalGpuToCpuBytesCopied: Volatile.Read(ref _vulkanFallbackGpuToCpuBytes),
            ResizeReallocations: 0L,
            RingBufferAllocations: 0L,
            Handles: VulkanZeroCopyHandleTracker.CaptureSnapshot());

        internal bool InitializeVulkanZeroCopyInterop(GlInterface gl, nint eglDisplay = 0)
        {
            ArgumentNullException.ThrowIfNull(gl);
            DisposeVulkanZeroCopyInterop();

            if (VulkanGlZeroCopyInterop.TryCreate(gl.GetProcAddress, out var interop, eglDisplay) && interop != null)
            {
                _vulkanGlZeroCopyInterop = interop;
                _vulkanZeroCopyFallbackReason = null;
                return true;
            }

            using var probe = new VulkanGlZeroCopyInterop(gl.GetProcAddress, eglDisplay);
            _vulkanZeroCopyFallbackReason = probe.UnavailableReason;
            return false;
        }

        internal bool InitializeVulkanZeroCopyInterop(Func<string, nint> getProcAddress, nint eglDisplay = 0)
        {
            ArgumentNullException.ThrowIfNull(getProcAddress);
            DisposeVulkanZeroCopyInterop();

            if (VulkanGlZeroCopyInterop.TryCreate(getProcAddress, out var interop, eglDisplay) && interop != null)
            {
                _vulkanGlZeroCopyInterop = interop;
                _vulkanZeroCopyFallbackReason = null;
                return true;
            }

            using var probe = new VulkanGlZeroCopyInterop(getProcAddress, eglDisplay);
            _vulkanZeroCopyFallbackReason = probe.UnavailableReason;
            return false;
        }

        internal void DisposeVulkanZeroCopyInterop()
        {
            ClearVulkanZeroCopyCallbacks();
            var interop = _vulkanGlZeroCopyInterop;
            _vulkanGlZeroCopyInterop = null;
            _vulkanZeroCopyRuntimeDisabled = false;
            _vulkanZeroCopyConsecutiveFailures = 0;
            _vulkanZeroCopyLastFailedGeneration = 0L;
            _vulkanZeroCopyLastFailedWidth = 0;
            _vulkanZeroCopyLastFailedHeight = 0;
            _vulkanLastPresentedFrameSequence = 0;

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
            Volatile.Write(ref _vulkanLastPresentedFrameSequence, 0L);
            try
            {
                _vulkanGlZeroCopyInterop?.ReleaseAllSurfaces();
            }
            catch
            {
            }
        }

        /// <summary>
        /// Presents a Vulkan-rendered <see cref="VulkanZeroCopyFramePacket"/> inside Avalonia's active
        /// OpenGL viewport context. Uses GPU-to-GPU imported external memory textures with zero
        /// <c>ReadPixels</c> when supported, or cleanly uploads the pre-allocated fallback ring buffer.
        /// </summary>
        internal bool TryPresentVulkanZeroCopyFrame(
            in VulkanZeroCopyFramePacket packet,
            Func<int, (bool Success, PreviewZeroCopyExportInfo ExportInfo)>? exportSlotCallback = null,
            Action<int, bool>? onConsumerComplete = null,
            Action<int>? waitSlotReadyForNonSemaphoreConsumer = null)
        {
            if (sceneShaderCompositeFailed || !EnsureSceneShaderCompositeProgram())
            {
                return false;
            }

            if (sceneShaderUnifiedPresentProgram == 0 || sceneShaderCompositeVao == 0)
            {
                return false;
            }

            if (packet.IsZeroCopy && packet.GenerationId != 0 && SupportsZeroCopyVulkanInterop && _vulkanGlZeroCopyInterop != null)
            {
                exportSlotCallback ??= _vulkanExportSlotCallback;
                onConsumerComplete ??= _vulkanConsumerCompleteCallback;
                waitSlotReadyForNonSemaphoreConsumer ??= _vulkanFenceConsumerCallback;
                var interop = _vulkanGlZeroCopyInterop;
        if (packet.FrameSequence != 0
            && packet.FrameSequence == Volatile.Read(ref _vulkanLastPresentedFrameSequence)
            && interop.TryGetSurface(packet.GenerationId, out var currentSurface)
            && currentSurface != null)
        {
            DrawUnifiedFullscreenBlit((int)currentSurface.GlTexture, alreadyBoundOnUnit0: false);
            return true;
        }
                if (TryResolveVulkanImportedSurface(interop, in packet, exportSlotCallback, out var surface) && surface != null)
                {
                    _vulkanZeroCopyConsecutiveFailures = 0;
                    _vulkanZeroCopyLastFailedGeneration = 0L;
                    _vulkanZeroCopyFallbackReason = null;

                    // If Vulkan submitted async expecting external semaphore sync (e.g. frame 0 before import)
                    // but the GL consumer does not support external semaphores, flush the Vulkan fence before sampling.
                    if (packet.UsesExternalSemaphores && !surface.HasExternalSemaphores)
                    {
                        waitSlotReadyForNonSemaphoreConsumer?.Invoke(packet.SlotIndex);
                    }

                    uint glTex = interop.BeginSample(surface);
                    DrawUnifiedFullscreenBlit((int)glTex, alreadyBoundOnUnit0: false);
                    bool signaledExternalSemaphore = interop.EndSample(surface, waitForGlCompletion: !surface.HasExternalSemaphores);
                    onConsumerComplete?.Invoke(packet.SlotIndex, signaledExternalSemaphore);
            Volatile.Write(ref _vulkanLastPresentedFrameSequence, packet.FrameSequence);
                    Interlocked.Increment(ref _vulkanZeroCopyPresentedFrames);
                    return true;
                }

                int expectedW = Volatile.Read(ref _lastRequestedSceneShaderWidth);
                int expectedH = Volatile.Read(ref _lastRequestedSceneShaderHeight);
                if (ShouldDisableVulkanZeroCopyAfterFailure(
                    packet.Width,
                    packet.Height,
                    packet.GenerationId,
                    expectedW,
                    expectedH,
                    ref _vulkanZeroCopyConsecutiveFailures,
                    ref _vulkanZeroCopyLastFailedGeneration,
                    ref _vulkanZeroCopyLastFailedWidth,
                    ref _vulkanZeroCopyLastFailedHeight))
                {
                    _vulkanZeroCopyRuntimeDisabled = true;
                    _vulkanZeroCopyFallbackReason = $"Vulkan OpenGL external memory import failed consecutively (glErr=0x{interop.LastGlError:X4}); fell back to reusable ring-buffer readback.";
                }

                if (packet.FallbackRgbaPixels == null)
                {
                _vulkanZeroCopyFallbackReason ??= $"Vulkan external image import failed (glErr=0x{interop.LastGlError:X4}).";
                    MarkSceneShaderDirty();
                    SceneShaderLiveUpdateRequested?.Invoke();
                    return false;
                }
            }

            // Explicit deterministic fallback: reusable ring-buffer PBO upload.
            long requiredBytes = (long)packet.Width * packet.Height * 4;
            if (packet.FallbackRgbaPixels == null || packet.FallbackRgbaPixels.Length < requiredBytes)
            {
                return false;
            }

            UploadSceneShaderTexture(
                ref sceneShaderColorTexture,
                ref sceneShaderColorTexWidth,
                ref sceneShaderColorTexHeight,
                ref sceneShaderColorPbos,
                packet.Width,
                packet.Height,
                PixelInternalFormat.Rgba8,
                PixelFormat.Rgba,
                PixelType.UnsignedByte,
                packet.FallbackRgbaPixels);

            if (sceneShaderColorTexture == 0)
            {
                return false;
            }

            if (!string.IsNullOrEmpty(packet.FallbackReason))
            {
                _vulkanZeroCopyFallbackReason = packet.FallbackReason;
            }

            DrawUnifiedFullscreenBlit(sceneShaderColorTexture, alreadyBoundOnUnit0: false);
            Interlocked.Increment(ref _vulkanFallbackReadbackFrames);
            Interlocked.Add(ref _vulkanFallbackGpuToCpuBytes, Math.Max(0L, packet.GpuToCpuBytesCopiedThisFrame));
            return true;
        }

        private static bool TryResolveVulkanImportedSurface(
            VulkanGlZeroCopyInterop interop,
            in VulkanZeroCopyFramePacket packet,
            Func<int, (bool Success, PreviewZeroCopyExportInfo ExportInfo)>? exportSlotCallback,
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

            var (ok, exportInfo) = exportSlotCallback(packet.SlotIndex);
            if (!ok || !exportInfo.IsValid)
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
