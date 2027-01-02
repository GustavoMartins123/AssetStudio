#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using AssetStudio.Avalonia.Services.OpenGl;
using AssetStudio.Avalonia.Services.Vulkan;

namespace AssetStudio.Avalonia.Services;

internal readonly record struct ViewportTransferId(int Generation, long Sequence, int Width, int Height);

/// <summary>
/// CPU mirrors with frame-local views, explicit owned copies and a four-slot
/// presentation ring. Neither shared nor external presentation requires a copy.
/// </summary>
internal sealed class SceneFrameReadback(IShaderPreviewDevice device)
{
    private readonly IShaderPreviewDevice _device = device;
    private const int ReadbackRingSlotCount = 4;
    private readonly ViewportBuffer?[] _readbackBufferRing = new ViewportBuffer?[ReadbackRingSlotCount];
    private int _readbackRingCursor;
    private int _readbackWidth;
    private int _readbackHeight;
    private Half[]? _hdrReadbackScratch;
    private Half[]? _legacySrpHdrScratch;
    private float[]? _legacySrpDepthScratch;

    internal double LastPresentationMilliseconds { get; private set; }
    internal long LastComposeStartTimestamp { get; private set; }
    internal long LastComposeEndTimestamp { get; private set; }
    internal ulong LastGpuSubmission => (_device as D3D12PreviewDevice)?.LastSubmission ?? 0;
    internal string? PresentationFallbackReason => (_device as D3D12PreviewDevice)?.CompositionFallbackReason;
    internal D3D12BridgeSlotTelemetry[] CaptureBridgeSlotTelemetry() =>
        (_device as D3D12PreviewDevice)?.CaptureBridgeSlotTelemetry() ?? Array.Empty<D3D12BridgeSlotTelemetry>();
    internal D3D12CpuWaitSummary? CaptureD3D12WaitDiagnostics() =>
        (_device as D3D12PreviewDevice)?.CaptureWaitDiagnostics();

    internal long ManagedBytes
    {
        get
        {
            long bytes = ((_hdrReadbackScratch?.LongLength ?? 0) + (_legacySrpHdrScratch?.LongLength ?? 0)) * sizeof(ushort)
                + (_legacySrpDepthScratch?.LongLength ?? 0) * sizeof(float);
            foreach (var buffer in _readbackBufferRing)
                bytes += buffer?.Pixels.LongLength ?? 0;
            return bytes;
        }
    }

    internal void UpdateReadbackStorage(int width, int height, Scene3DShaderRenderOptions options)
    {
        bool readback = !options.UnifiedMode || options.RequireCpuReadback;
        if (_readbackWidth != 0 && (!readback || _readbackWidth != width || _readbackHeight != height))
        {
            if (_device is D3D11PreviewDevice dx11)
                dx11.ReleaseReadback();
            else if (_device is OpenGlPreviewDevice gl)
                gl.TrimReadback();
            else
                _device.ReleaseReadback();
            Clear();
        }
        _readbackWidth = readback ? width : 0;
        _readbackHeight = readback ? height : 0;
    }

    internal byte[] AcquireReadbackBuffer(int width, int height)
    {
        int byteCount = checked(width * height * 4);
        int idx = _readbackRingCursor;
        for (int i = 0; i < _readbackBufferRing.Length && _readbackBufferRing[idx] is { InUse: true }; i++)
            idx = (idx + 1) % _readbackBufferRing.Length;
        _readbackRingCursor = (idx + 1) % _readbackBufferRing.Length;
        var slot = _readbackBufferRing[idx];
        if (slot == null || slot.Pixels.Length != byteCount || slot.InUse)
        {
            slot = new ViewportBuffer(byteCount);
            _readbackBufferRing[idx] = slot;
        }
        return slot.Pixels;
    }

    internal ViewportBuffer? FindViewportBuffer(byte[] pixels)
    {
        foreach (var buffer in _readbackBufferRing)
            if (ReferenceEquals(buffer?.Pixels, pixels)) return buffer;
        return null;
    }

    // Publication and consumption can run on different threads. Replacing a pending
    // frame on the UI thread must not release pixels still being uploaded by GL.
    internal sealed class ViewportBuffer(int byteCount)
    {
        private Scene3DShaderFrame? _owner;
        private int _readers;
        internal byte[] Pixels { get; } = GC.AllocateUninitializedArray<byte>(byteCount);
        internal BitsetReadOnlySet Indices { get; } = new();
        internal bool InUse => Volatile.Read(ref _owner) != null || Volatile.Read(ref _readers) != 0;

        internal void Publish(Scene3DShaderFrame frame)
        {
            if (!ReferenceEquals(Pixels, frame.RgbaPixels) || Interlocked.CompareExchange(ref _owner, frame, null) != null)
                throw new InvalidOperationException("The viewport buffer is already in use or belongs to another image.");
        }

        internal bool BeginRead(Scene3DShaderFrame frame)
        {
            Interlocked.Increment(ref _readers);
            if (ReferenceEquals(Volatile.Read(ref _owner), frame)) return true;
            EndRead();
            return false;
        }

        internal void EndRead() => Interlocked.Decrement(ref _readers);
        internal void Release(Scene3DShaderFrame frame) => Interlocked.CompareExchange(ref _owner, null, frame);
    }

    internal readonly record struct Image(int Width, int Height, byte[] Rgba);
    private TaskCompletionSource<Image>? _capture;

    // Called on the renderer lane only. Diagnostics get independent storage
    // even when the viewport owns a reusable buffer.
    internal Task<Image> RequestCapture()
    {
        _capture ??= new(TaskCreationOptions.RunContinuationsAsynchronously);
        return _capture.Task;
    }

    private ViewportTransferId? _request;
    // These requests survive a resize of the managed pixel ring. The worker
    // still owns the old frames and will either collect or discard each ticket.
    private Queue<(ViewportTransferId Id, VulkanReadbackTicket Ticket)>? _vulkanCopies;
    private bool _checkVulkanReadbackCapacity;
    private byte[]? _queuedPixels;
    private GpuTextureHandle _bridgeSource;
    private (BitsetReadOnlySet? Set, D3D12PreviewDevice.CompositionPacket? Owner)[]? _bridgeIndices;
    private int _bridgeIndex = -1;
    private ViewportBuffer? _drawing;

    internal BitsetReadOnlySet? AcquireViewportIndices()
    {
        if (_request is not { } id) return null;
        if (_device is D3D12PreviewDevice dx && dx.UsesCompositionBridge && dx.TryEnsureCompositionBridgeAvailable(out _))
        {
            _bridgeIndices ??= new (BitsetReadOnlySet?, D3D12PreviewDevice.CompositionPacket?)[TransferCapacity];
            for (int i = 0; i < _bridgeIndices.Length; i++)
            {
                ref var entry = ref _bridgeIndices[i];
                if (entry.Owner is { Active: true }) continue;
                _bridgeIndex = i;
                entry.Set ??= new();
                entry.Set.Reset();
                return entry.Set;
            }
            throw new D3D11SharedPresentBusyException("The compositor still owns every D3D12 frame.");
        }
        if (_capture != null) return null;
        // Keep coverage on the pixel lease. A delayed UI callback can outlive
        // any fixed number of subsequent renders, even after a resize.
        _drawing = FindViewportBuffer(AcquireReadbackBuffer(id.Width, id.Height))!;
        _drawing.Indices.Reset();
        return _drawing.Indices;
    }

    internal OpenGlPreviewDevice? OpenGl => _device as OpenGlPreviewDevice;
    internal VulkanPreviewDevice? Vulkan => _device as VulkanPreviewDevice;
    internal Guid? CompositionGeneration => _device is D3D12PreviewDevice { UsesCompositionBridge: true } dx
        ? dx.Generation : null;

    internal int TransferCapacity => _device switch
    {
        D3D12PreviewDevice dx => dx.TransferCapacity,
        VulkanPreviewDevice vk => vk.AsyncReadbackCapacity,
        _ => OpenGlReadback.PackRingSlotCount
    };

    internal IDisposable EnterTransferScope() => _device.EnterContextScope();

    internal void CancelViewport()
    {
        if (_device is D3D12PreviewDevice dx) dx.CancelViewport();
        else if (_device is VulkanPreviewDevice vk)
        {
            if (_vulkanCopies != null)
                while (_vulkanCopies.TryDequeue(out var copy)) DiscardVulkanCopy(vk, copy.Ticket);
        }
        else if (OpenGl != null) OpenGl.CancelPendingPresentationReadback();
        else throw new NotSupportedException(_device.BackendName);
    }

    internal bool CollectViewport(ViewportTransferId id, Span<byte> pixels, bool discard) => _device switch
    {
        D3D12PreviewDevice dx => dx.CollectViewport(id, pixels, discard),
        VulkanPreviewDevice vk => CollectVulkanViewport(vk, id, pixels, discard),
        OpenGlPreviewDevice gl => gl.TryCollectPresentation(new(id.Generation, id.Sequence, id.Width, id.Height), pixels, discard, 0),
        _ => throw new NotSupportedException(_device.BackendName)
    };

    private void DiscardVulkanCopy(VulkanPreviewDevice vk, VulkanReadbackTicket ticket)
    {
        vk.DiscardRgba8Readback(ticket);
        _checkVulkanReadbackCapacity = true;
    }

    private bool CollectVulkanViewport(VulkanPreviewDevice vk, ViewportTransferId id, Span<byte> pixels, bool discard)
    {
        if (_vulkanCopies == null || !_vulkanCopies.TryPeek(out var copy) || copy.Id != id)
            throw new InvalidOperationException("The Vulkan viewport transfer does not match the queued frame.");
        if (discard)
            DiscardVulkanCopy(vk, copy.Ticket);
        else
        {
            if (pixels.Length != copy.Ticket.ByteCount)
                throw new ArgumentException("Incorrect Vulkan viewport storage size.", nameof(pixels));
            if (!vk.TryCompleteRgba8Readback(copy.Ticket, pixels)) return false;
        }
        _vulkanCopies.Dequeue();
        return true;
    }

    internal void BeginViewportTransfer(ViewportTransferId id)
    {
        if (_request.HasValue || _device is not (D3D12PreviewDevice or OpenGlPreviewDevice or VulkanPreviewDevice))
            throw new InvalidOperationException("Invalid viewport readback scope.");
        if (_checkVulkanReadbackCapacity && _capture == null && _device is VulkanPreviewDevice vk)
        {
            // An abandoned transfer can still own both staging and a command slot.
            // Reject a busy retry before the renderer can block recycling that slot.
            using var scope = EnterTransferScope();
            if (!vk.CanBeginViewportAfterDiscard(out bool pendingDiscard)) throw new VulkanPresentBusyException();
            _checkVulkanReadbackCapacity = pendingDiscard;
        }
        _request = id;
        LastComposeStartTimestamp = 0;
        LastComposeEndTimestamp = 0;
    }

    internal byte[]? EndViewportTransfer()
    {
        var pixels = _queuedPixels;
        _bridgeSource = default;
        _bridgeIndex = -1;
        _request = null;
        _queuedPixels = null;
        _drawing = null;
        return pixels;
    }

    internal void AttachComposition(Scene3DShaderFrame? frame)
    {
        if (!_bridgeSource.IsValid) return;
        if (_device is not D3D12PreviewDevice dx || frame == null || _request is not { } request ||
            frame.Width != request.Width || frame.Height != request.Height || frame.SharedPresentHandle != 0 ||
            frame.RgbaPixels.Length != 0 || frame.D3D12Composition != null)
            throw new InvalidOperationException("Invalid D3D12 composition request.");
        long start = Stopwatch.GetTimestamp();
        using var scope = EnterTransferScope();
        frame.D3D12Composition = dx.ComposeViewport(_bridgeSource, request);
        long end = Stopwatch.GetTimestamp();
        LastComposeStartTimestamp = start;
        LastComposeEndTimestamp = end;
        LastPresentationMilliseconds = (end - start) * 1000.0 / Stopwatch.Frequency;
        if (_bridgeIndex >= 0) _bridgeIndices![_bridgeIndex].Owner = frame.D3D12Composition;
    }

    internal byte[] CompletePresentation(GpuTextureHandle target, int width, int height,
        bool readback, bool reuse)
    {
        long start = Stopwatch.GetTimestamp();
        if (readback && reuse && _request is { } bridge && _device is D3D12PreviewDevice dxBridge && dxBridge.UsesCompositionBridge)
        {
            if (dxBridge.TryEnsureCompositionBridgeAvailable(out _))
            {
                if (_bridgeSource.IsValid || bridge.Width != width || bridge.Height != height)
                    throw new InvalidOperationException("Ambiguous D3D12 composition target.");
                _bridgeSource = target;
                readback = false;
            }
            else
            {
                _bridgeIndex = -1;
            }
        }
        // Exact captures and exports keep their synchronous contract. Only the
        // scene worker may defer publication until the matching fence has signaled.
        if (readback && reuse && _capture == null && _request is { } requestId)
        {
            if (_queuedPixels != null || width != requestId.Width || height != requestId.Height)
                throw new InvalidOperationException("Unexpected presentation target or dimensions.");
            var destination = _drawing?.Pixels ?? AcquireReadbackBuffer(width, height);
            if (_device is D3D12PreviewDevice dx)
                dx.QueueViewport(target, requestId);
            else if (_device is VulkanPreviewDevice vk)
            {
                _vulkanCopies ??= new(vk.AsyncReadbackCapacity);
                if (!vk.TryQueueRgba8Readback(target, width, height, out var ticket))
                    throw new VulkanPresentBusyException();
                _vulkanCopies.Enqueue((requestId, ticket));
            }
            else if (!OpenGl!.TryQueuePresentationReadback(target, new(requestId.Generation, requestId.Sequence, width, height)))
                throw new OpenGlPreviewDevice.OpenGlPresentBusyException();
            long end = Stopwatch.GetTimestamp();
            LastComposeStartTimestamp = start;
            LastComposeEndTimestamp = end;
            LastPresentationMilliseconds = (end - start) * 1000.0 / Stopwatch.Frequency;
            return _queuedPixels = destination;
        }
        byte[] pixels = readback ? ReadPresentPixels(target, width, height, reuse) : [];
        if (_capture is { } request)
        {
            _capture = null;
            try
            {
                byte[] copy = readback ? (byte[])pixels.Clone() : ReadPresentPixels(target, width, height, false);
                request.TrySetResult(new(width, height, copy));
            }
            catch (Exception failure)
            {
                request.TrySetException(failure);
                throw;
            }
        }
        if (!_bridgeSource.IsValid)
        {
            long finish = Stopwatch.GetTimestamp();
            LastComposeStartTimestamp = start;
            LastComposeEndTimestamp = finish;
            LastPresentationMilliseconds = (finish - start) * 1000.0 / Stopwatch.Frequency;
        }
        return pixels;
    }

    internal byte[] ReadPresentPixels(
        GpuTextureHandle source,
        int width,
        int height,
        bool reuseBuffer)
    {
        if (reuseBuffer)
        {
            var buf = AcquireReadbackBuffer(width, height);
            _device.ReadPixelsInto(source, width, height, PreviewTextureFormat.Rgba8Unorm, buf);
            return buf;
        }

        return _device.ReadPixels(source, width, height, PreviewTextureFormat.Rgba8Unorm);
    }

    internal ReadOnlySpan<Half> ReadRawHdrPixelsView(GpuTextureHandle colorTarget, int width, int height)
    {
        int halfCount = checked(width * height * 4);
        if (_hdrReadbackScratch == null || _hdrReadbackScratch.Length < halfCount)
            _hdrReadbackScratch = GC.AllocateUninitializedArray<Half>(halfCount);
        var span = _hdrReadbackScratch.AsSpan(0, halfCount);
        _device.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(span));
        return span;
    }

    internal Span<Half> ReadRawHdrPixelsSecondaryView(GpuTextureHandle colorTarget, int width, int height)
    {
        int halfCount = checked(width * height * 4);
        if (_legacySrpHdrScratch == null || _legacySrpHdrScratch.Length < halfCount)
            _legacySrpHdrScratch = GC.AllocateUninitializedArray<Half>(halfCount);
        var span = _legacySrpHdrScratch.AsSpan(0, halfCount);
        _device.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(span));
        return span;
    }

    internal Half[] ReadRawHdrPixelsCopy(GpuTextureHandle colorTarget, int width, int height)
    {
        int halfCount = checked(width * height * 4);
        var copy = GC.AllocateUninitializedArray<Half>(halfCount);
        _device.ReadPixelsInto(colorTarget, width, height, PreviewTextureFormat.Rgba16Float, MemoryMarshal.AsBytes(copy.AsSpan()));
        return copy;
    }

    internal byte[] ReadHdrColorPixels(
        GpuTextureHandle colorTarget,
        int width,
        int height,
        bool transparent,
        float[]? unblendedDepth = null,
        bool reuseBuffer = false)
    {
        var hdr = ReadRawHdrPixelsView(colorTarget, width, height);
        int pixelCount = checked(width * height);
        if (reuseBuffer)
        {
            var buf = AcquireReadbackBuffer(width, height);
            ShaderPreviewRenderer.ResolveHdrToRgba8(hdr, pixelCount, transparent, buf, unblendedDepth);
            return buf;
        }
        return ShaderPreviewRenderer.ResolveHdrToRgba8(hdr, pixelCount, transparent, unblendedDepth);
    }

    internal ReadOnlySpan<float> ReadDepthPixelsView(GpuTextureHandle depthTarget, int width, int height)
    {
        int pixelCount = checked(width * height);
        if (_legacySrpDepthScratch == null || _legacySrpDepthScratch.Length < pixelCount)
            _legacySrpDepthScratch = GC.AllocateUninitializedArray<float>(pixelCount);
        var depth = _legacySrpDepthScratch.AsSpan(0, pixelCount);
        ReadDepthPixelsCore(depthTarget, width, height, depth);
        return depth;
    }

    internal float[] ReadDepthPixels(GpuTextureHandle depthTarget, int width, int height)
    {
        var depth = GC.AllocateUninitializedArray<float>(checked(width * height));
        ReadDepthPixelsCore(depthTarget, width, height, depth);
        return depth;
    }

    private void ReadDepthPixelsCore(GpuTextureHandle depthTarget, int width, int height, Span<float> depth)
    {
        _device.ReadPixelsInto(depthTarget, width, height, PreviewTextureFormat.Depth32Float, MemoryMarshal.AsBytes(depth));

        for (int i = 0; i < depth.Length; i++)
        {
            float rev = depth[i];
            depth[i] = float.IsFinite(rev) ? Math.Clamp(1f - rev, 0f, 1f) : 1f;
        }
    }

    internal void Clear()
    {
        _capture?.TrySetCanceled();
        _capture = null;
        _hdrReadbackScratch = null;
        _legacySrpHdrScratch = null;
        _legacySrpDepthScratch = null;
        Array.Clear(_readbackBufferRing);
        _readbackRingCursor = 0;
        _readbackWidth = _readbackHeight = 0;
    }
}
