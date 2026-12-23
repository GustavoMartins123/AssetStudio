#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using static AssetStudio.Avalonia.Services.Vulkan.VulkanApi;

namespace AssetStudio.Avalonia.Services.Vulkan;

internal sealed class VulkanZeroCopyPresentRing : IDisposable
{
    internal const int DefaultSlotCount = 3;

    private sealed class RetiredSlotEntry(
        GpuTextureHandle texture,
        long generationId,
        long frameSequence,
        bool isZeroCopyMode)
    {
        public GpuTextureHandle Texture { get; } = texture;
        public long GenerationId { get; } = generationId;
        public long FrameSequence { get; set; } = frameSequence;
        public bool IsZeroCopyMode { get; } = isZeroCopyMode;
    }

    private readonly VulkanPreviewDevice _device;
    private readonly int _slotCount;
    private readonly GpuTextureHandle[] _slots;
    private readonly long[] _pendingFrames;
    private readonly List<RetiredSlotEntry> _retiredSlots = new();
    private readonly byte[]?[] _fallbackBuffers;
    private int _width;
    private int _height;
    private PreviewTextureFormat _format = PreviewTextureFormat.Rgba8Unorm;
    private bool _isZeroCopyMode;
    private bool _consumerSupportsExternalSemaphores = true;
    private string? _fallbackReason;
    private int _nextSlotIndex;
    private long _zeroCopyFrames;
    private long _fallbackFrames;
    private long _totalGpuToCpuBytes;
    private long _resizeCount;
    private long _ringBufferAllocations;
    private long _frameSequence;
    private bool _disposed;

    internal VulkanZeroCopyPresentRing(VulkanPreviewDevice device, int slotCount = DefaultSlotCount)
    {
        ArgumentNullException.ThrowIfNull(device);
        if (slotCount < 1 || slotCount > 4)
        {
            throw new ArgumentOutOfRangeException(nameof(slotCount), slotCount, "Slot count must be between 1 and 4.");
        }
        _device = device;
        _slotCount = slotCount;
        _slots = new GpuTextureHandle[slotCount];
        _pendingFrames = new long[slotCount];
        _fallbackBuffers = new byte[slotCount][];
    }

    internal int Width => _width;
    internal int Height => _height;
    internal int SlotCount => _slotCount;
    internal int RetiredSlotCount => _retiredSlots.Count;
    internal int PendingFrameCount => CountPendingFrames();
    internal bool IsZeroCopyActive => _isZeroCopyMode;
    internal bool UsesExternalSemaphores =>
        _isZeroCopyMode && _device.Capabilities.SupportsZeroCopyExternalSemaphores && _consumerSupportsExternalSemaphores;
    internal string? FallbackReason => _fallbackReason;

    private int CountPendingFrames()
    {
        int pending = 0;
        for (int i = 0; i < _pendingFrames.Length; i++)
        {
            if (_pendingFrames[i] != 0)
            {
                pending++;
            }
        }
        for (int i = 0; i < _retiredSlots.Count; i++)
        {
            if (_retiredSlots[i].FrameSequence != 0)
            {
                pending++;
            }
        }
        return pending;
    }

    internal void SetConsumerExternalSemaphoreSupport(bool supported)
    {
        _consumerSupportsExternalSemaphores = supported;
        if (!supported)
        {
            DisableExternalSemaphoresOnAllSlots();
        }
    }

    internal VulkanZeroCopyTelemetry CaptureTelemetry() => new(
        IsZeroCopyActive: _isZeroCopyMode,
        HandleType: _isZeroCopyMode ? _device.Capabilities.ZeroCopyHandleType : PreviewZeroCopyHandleType.None,
        UsesExternalSemaphores: UsesExternalSemaphores,
        FallbackReason: _fallbackReason,
        ZeroCopyFramesPresented: Volatile.Read(ref _zeroCopyFrames),
        FallbackReadbackFramesPresented: Volatile.Read(ref _fallbackFrames),
        TotalGpuToCpuBytesCopied: Volatile.Read(ref _totalGpuToCpuBytes),
        ResizeReallocations: Volatile.Read(ref _resizeCount),
        RingBufferAllocations: Volatile.Read(ref _ringBufferAllocations),
        Handles: VulkanZeroCopyHandleTracker.CaptureSnapshot());

    private void ClearAllFallbackBuffers()
    {
        for (int i = 0; i < _fallbackBuffers.Length; i++)
        {
            if (_fallbackBuffers[i] is { } existing)
            {
                _device.AdjustManagedFallbackBufferBytes(-existing.Length);
                _fallbackBuffers[i] = null;
            }
        }
    }

    private void ReplaceFallbackBuffer(int slotIndex, byte[]? next)
    {
        if (_fallbackBuffers[slotIndex] is { } existing)
        {
            _device.AdjustManagedFallbackBufferBytes(-existing.Length);
        }
        _fallbackBuffers[slotIndex] = next;
        if (next != null)
        {
            _device.AdjustManagedFallbackBufferBytes(next.Length);
        }
    }

    internal void EnsureSize(
        int width,
        int height,
        PreviewTextureFormat format = PreviewTextureFormat.Rgba8Unorm,
        bool forceFallbackReadback = false)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "Present ring dimensions must be positive.");
        }

        bool wantZeroCopy = !forceFallbackReadback;
        if (wantZeroCopy && !_device.Capabilities.SupportsZeroCopyPresentation)
            throw new PlatformNotSupportedException(_device.ZeroCopyCapabilities.UnavailableReason);

        if (_width == width && _height == height && _format == format && _isZeroCopyMode == wantZeroCopy)
        {
            return;
        }

        if (CountPendingFrames() >= _slotCount)
            throw new VulkanPresentBusyException();
        RetireActiveSlotsForResize();
        _resizeCount++;

        int requiredFallbackBytes = checked(width * height * 4);
        if (wantZeroCopy)
        {
            ClearAllFallbackBuffers();
        }
        else
        {
            for (int i = 0; i < _fallbackBuffers.Length; i++)
            {
                if (_fallbackBuffers[i]?.Length != requiredFallbackBytes)
                {
                    ReplaceFallbackBuffer(i, null);
                }
            }
        }
        _width = width;
        _height = height;
        _format = format;
        _isZeroCopyMode = wantZeroCopy;
        _fallbackReason = wantZeroCopy ? null : "CPU readback requested.";
        _nextSlotIndex = 0;
    }

    internal GpuTextureHandle AcquireNextWriteSlot(out int slotIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_width <= 0 || _height <= 0)
        {
            throw new InvalidOperationException("Call EnsureSize before acquiring a Vulkan present slot.");
        }
        if (CountPendingFrames() >= _slotCount)
        {
            throw new VulkanPresentBusyException();
        }

        for (int i = 0; i < _slotCount; i++)
        {
            slotIndex = (_nextSlotIndex + i) % _slotCount;
            if (_pendingFrames[slotIndex] != 0) continue;
            ref var handle = ref _slots[slotIndex];
            if (!handle.IsValid)
            {
                handle = _device.CreateTexture(new PreviewTextureDesc(
                    Width: _width,
                    Height: _height,
                    Format: _format,
                    Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource |
                           PreviewTextureUsage.CopySource | PreviewTextureUsage.CopyDestination,
                    SharedKeyedMutex: _isZeroCopyMode));
                if (_isZeroCopyMode && !_consumerSupportsExternalSemaphores)
                    _device.SetSharedTextureExternalSemaphoreSync(handle, enabled: false);
            }
            if (!_isZeroCopyMode || _device.AcquireSharedTexture(handle, timeoutMs: 0))
                return handle;
        }
        throw new VulkanPresentBusyException();
    }

    private bool IsPending(in VulkanZeroCopyFramePacket packet) =>
        !_disposed && _isZeroCopyMode && packet.IsZeroCopy &&
        (uint)packet.SlotIndex < (uint)_slotCount && packet.FrameSequence != 0 &&
        _pendingFrames[packet.SlotIndex] == packet.FrameSequence &&
        _slots[packet.SlotIndex] == packet.VulkanTexture && packet.GenerationId != 0 &&
        _device.GetZeroCopyGenerationId(packet.VulkanTexture) == packet.GenerationId;

    private bool TryFindRetiredPendingIndex(in VulkanZeroCopyFramePacket packet, out int retiredIndex)
    {
        retiredIndex = -1;
        if (_disposed || !packet.IsZeroCopy || packet.FrameSequence == 0 || packet.GenerationId == 0 || _retiredSlots.Count == 0)
        {
            return false;
        }

        for (int i = 0; i < _retiredSlots.Count; i++)
        {
            var entry = _retiredSlots[i];
            if (entry.IsZeroCopyMode
                && entry.FrameSequence == packet.FrameSequence
                && entry.Texture == packet.VulkanTexture
                && entry.GenerationId == packet.GenerationId)
            {
                retiredIndex = i;
                return true;
            }
        }
        return false;
    }

    internal bool TryExportSlot(in VulkanZeroCopyFramePacket packet, out PreviewZeroCopyExportInfo exportInfo)
    {
        exportInfo = default;
        if (IsPending(packet))
        {
            return _device.TryExportTextureZeroCopy(packet.VulkanTexture, out exportInfo);
        }
        if (TryFindRetiredPendingIndex(packet, out int retiredIdx))
        {
            return _device.TryExportTextureZeroCopy(_retiredSlots[retiredIdx].Texture, out exportInfo);
        }
        return false;
    }

    internal VulkanZeroCopyFramePacket EndFrameAndBuildPacket(int slotIndex)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if ((uint)slotIndex >= (uint)_slotCount || !_slots[slotIndex].IsValid)
        {
            throw new ArgumentOutOfRangeException(nameof(slotIndex));
        }

        GpuTextureHandle tex = _slots[slotIndex];
        if (_isZeroCopyMode)
        {
            if (_pendingFrames[slotIndex] != 0) throw new VulkanPresentBusyException();
            if (!_consumerSupportsExternalSemaphores)
            {
                _device.SetSharedTextureExternalSemaphoreSync(tex, enabled: false);
            }
            bool usedExternalSemaphores = _device.SubmitSharedTextureForPresent(tex);
            long genId = _device.GetZeroCopyGenerationId(tex);
            long sequence = Interlocked.Increment(ref _frameSequence);
            _pendingFrames[slotIndex] = sequence;
            _nextSlotIndex = (slotIndex + 1) % _slotCount;
            Interlocked.Increment(ref _zeroCopyFrames);
            return new VulkanZeroCopyFramePacket(
                GenerationId: genId,
                SlotIndex: slotIndex,
                Width: _width,
                Height: _height,
                Format: _format,
                IsZeroCopy: true,
                UsesExternalSemaphores: usedExternalSemaphores,
                VulkanTexture: tex,
                FallbackRgbaPixels: null,
                FallbackReason: null,
                GpuToCpuBytesCopiedThisFrame: 0L,
                FrameSequence: sequence);
        }

        int requiredFallbackBytes = checked(_width * _height * 4);
        if (_fallbackBuffers[slotIndex] == null || _fallbackBuffers[slotIndex]!.Length != requiredFallbackBytes)
        {
            ReplaceFallbackBuffer(slotIndex, GC.AllocateUninitializedArray<byte>(requiredFallbackBytes));
            _ringBufferAllocations++;
        }
        byte[] buffer = _fallbackBuffers[slotIndex]!;
        _device.ReadPixelsInto(tex, _width, _height, _format, buffer);
        _nextSlotIndex = (slotIndex + 1) % _slotCount;
        long bytesCopied = buffer.Length;
        Interlocked.Increment(ref _fallbackFrames);
        Interlocked.Add(ref _totalGpuToCpuBytes, bytesCopied);

        return new VulkanZeroCopyFramePacket(
            GenerationId: 0L,
            SlotIndex: slotIndex,
            Width: _width,
            Height: _height,
            Format: _format,
            IsZeroCopy: false,
            UsesExternalSemaphores: false,
            VulkanTexture: tex,
            FallbackRgbaPixels: buffer,
            FallbackReason: _fallbackReason,
            GpuToCpuBytesCopiedThisFrame: bytesCopied,
            FrameSequence: Interlocked.Increment(ref _frameSequence));
    }

    internal bool FlushSlotForNonSemaphoreConsumer(in VulkanZeroCopyFramePacket packet)
    {
        if (IsPending(packet))
        {
            _device.FlushSharedTextureForFenceConsumer(packet.VulkanTexture);
            _consumerSupportsExternalSemaphores = false;
            DisableExternalSemaphoresOnAllSlots();
            return true;
        }
        if (TryFindRetiredPendingIndex(packet, out int retiredIdx))
        {
            _device.FlushSharedTextureForFenceConsumer(_retiredSlots[retiredIdx].Texture);
            _consumerSupportsExternalSemaphores = false;
            DisableExternalSemaphoresOnAllSlots();
            return true;
        }
        return false;
    }

    internal bool NotifyConsumerCompleted(in VulkanZeroCopyFramePacket packet, bool consumerSignaledExternalSemaphore)
    {
        if (IsPending(packet))
        {
            if (consumerSignaledExternalSemaphore != (packet.UsesExternalSemaphores && _consumerSupportsExternalSemaphores))
                throw new InvalidOperationException("The viewport did not use the agreed Vulkan synchronization mode.");
            _device.CompleteSharedTexturePresent(packet.VulkanTexture, consumerSignaledExternalSemaphore);
            _pendingFrames[packet.SlotIndex] = 0;
            return true;
        }

        if (TryFindRetiredPendingIndex(packet, out int retiredIdx))
        {
            var entry = _retiredSlots[retiredIdx];
            if (consumerSignaledExternalSemaphore != (packet.UsesExternalSemaphores && _consumerSupportsExternalSemaphores))
                throw new InvalidOperationException("The viewport did not use the agreed Vulkan synchronization mode.");
            _device.CompleteSharedTexturePresent(entry.Texture, consumerSignaledExternalSemaphore);
            entry.FrameSequence = 0;
            _retiredSlots.RemoveAt(retiredIdx);
            bool waited = entry.IsZeroCopyMode && _device.WaitForSharedTextureConsumerIfNeeded(entry.Texture);
            _device.DestroyExportedTextureDeferred(entry.Texture, waited);
            return true;
        }

        return false;
    }

    internal bool DiscardFrame(in VulkanZeroCopyFramePacket packet)
    {
        if (IsPending(packet))
        {
            _device.DiscardSharedTexturePresentation(packet.VulkanTexture);
            _pendingFrames[packet.SlotIndex] = 0;
            return true;
        }

        if (TryFindRetiredPendingIndex(packet, out int retiredIdx))
        {
            var entry = _retiredSlots[retiredIdx];
            bool waited = entry.IsZeroCopyMode && _device.DiscardSharedTexturePresentationAndCheckWait(entry.Texture);
            entry.FrameSequence = 0;
            _retiredSlots.RemoveAt(retiredIdx);
            _device.DestroyExportedTextureDeferred(entry.Texture, waited);
            return true;
        }

        return false;
    }

    private void DisableExternalSemaphoresOnAllSlots()
    {
        for (int i = 0; i < _slotCount; i++)
        {
            if (_slots[i].IsValid)
            {
                _device.SetSharedTextureExternalSemaphoreSync(_slots[i], enabled: false);
            }
        }
        for (int i = 0; i < _retiredSlots.Count; i++)
        {
            if (_retiredSlots[i].Texture.IsValid)
            {
                _device.SetSharedTextureExternalSemaphoreSync(_retiredSlots[i].Texture, enabled: false);
            }
        }
    }

    internal GpuTextureHandle GetSlotTexture(int slotIndex) => _slots[slotIndex];

    private void RetireActiveSlotsForResize()
    {
        for (int i = 0; i < _slotCount; i++)
        {
            var tex = _slots[i];
            long pendingSeq = _pendingFrames[i];
            _slots[i] = default;
            _pendingFrames[i] = 0;
            if (!tex.IsValid)
            {
                continue;
            }

            if (pendingSeq != 0 && _isZeroCopyMode)
            {
                _retiredSlots.Add(new RetiredSlotEntry(
                    tex,
                    _device.GetZeroCopyGenerationId(tex),
                    pendingSeq,
                    _isZeroCopyMode));
            }
            else
            {
                bool waited = _isZeroCopyMode && _device.WaitForSharedTextureConsumerIfNeeded(tex);
                _device.DestroyExportedTextureDeferred(tex, waited);
            }
        }
        _width = 0;
        _height = 0;
    }

    private void ReleaseAllSlotsOnDispose()
    {
        List<Exception>? errors = null;
        bool destroyedAnyExported = false;
        for (int i = 0; i < _slotCount; i++)
        {
            var tex = _slots[i];
            long pendingSeq = _pendingFrames[i];
            _slots[i] = default;
            _pendingFrames[i] = 0;
            if (!tex.IsValid)
            {
                continue;
            }

            try
            {
                bool waited = false;
                if (_isZeroCopyMode)
                {
                    destroyedAnyExported = true;
                    if (pendingSeq != 0)
                    {
                        waited |= _device.DiscardSharedTexturePresentationAndCheckWait(tex);
                    }
                    waited |= _device.WaitForSharedTextureConsumerIfNeeded(tex);
                }
                _device.DestroyExportedTextureDeferred(tex, waited);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        for (int i = 0; i < _retiredSlots.Count; i++)
        {
            var entry = _retiredSlots[i];
            if (!entry.Texture.IsValid)
            {
                continue;
            }

            try
            {
                bool waited = false;
                if (entry.IsZeroCopyMode)
                {
                    destroyedAnyExported = true;
                    if (entry.FrameSequence != 0)
                    {
                        waited |= _device.DiscardSharedTexturePresentationAndCheckWait(entry.Texture);
                    }
                    waited |= _device.WaitForSharedTextureConsumerIfNeeded(entry.Texture);
                }
                _device.DestroyExportedTextureDeferred(entry.Texture, waited);
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }
        _retiredSlots.Clear();
        _width = 0;
        _height = 0;

        if (destroyedAnyExported)
        {
            try
            {
                _device.Flush();
            }
            catch (Exception ex)
            {
                (errors ??= []).Add(ex);
            }
        }

        if (errors != null)
        {
            throw new AggregateException(errors);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        try
        {
            ReleaseAllSlotsOnDispose();
        }
        finally
        {
            ClearAllFallbackBuffers();
        }
    }
}
