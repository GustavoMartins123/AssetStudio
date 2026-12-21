#nullable enable
using System;
using System.Collections.Generic;
using AssetStudio.Avalonia.Services.OpenGl;

namespace AssetStudio.Avalonia.Services;

/// <summary>
/// Fail-closed transient contention exception raised when all D3D11 shared keyed-mutex
/// present slots remain temporarily busy during continuous presentation. Derives from
/// <see cref="InvalidOperationException"/> and never falls back to CPU pixel readback.
/// </summary>
internal sealed class D3D11SharedPresentBusyException(string message)
    : InvalidOperationException(message);

/// <summary>
/// Render-thread owner of the scene's presentation surfaces. D3D11 owns a rotating
/// set of shared textures. A Vulkan or GL external target is borrowed for one
/// submission and must never be retired or destroyed here.
/// </summary>
internal sealed class ScenePresentTargets(IShaderPreviewDevice device) : IDisposable
{
    private readonly IShaderPreviewDevice _device = device;
    private bool _disposed;
    private GpuTextureHandle _externalPresentTarget;
    private const int SharedPresentSlotCount = 3;
    private readonly GpuTextureHandle[] _presentSlots = new GpuTextureHandle[SharedPresentSlotCount];
    private readonly nint[] _presentSlotHandles = new nint[SharedPresentSlotCount];
    private readonly Queue<(long RetireFrameId, GpuTextureHandle Texture)> _retiredPresentSlots = new();
    private GpuTextureHandle _presentReadbackTarget;
    private int _presentWidth;
    private int _presentHeight;
    private bool _presentIsShared;
    private int _nextPresentSlot;

    internal bool HasExternalPresentTarget => _externalPresentTarget.IsValid;

    internal void SetExternalPresentTarget(GpuTextureHandle target)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (!target.IsValid)
        {
            throw new ArgumentException("The external present target is invalid.", nameof(target));
        }

        if (_device.BackendKind != ShaderPreviewBackendKind.Vulkan && _device is not OpenGlPreviewDevice { SharesViewport: true })
        {
            throw new NotSupportedException("External present targets require Vulkan or a shared OpenGL context.");
        }

        _externalPresentTarget = target;
    }

    internal void ClearExternalPresentTarget() => _externalPresentTarget = default;

    internal GpuTextureHandle ExternalPresentTarget => _externalPresentTarget;

    // Scope this value with "using" so exceptions from the pass, overlay, or
    // optional readback also release the keyed mutex. No allocation or boxing.
    internal readonly ref struct FrameTarget(
        IShaderPreviewDevice device, GpuTextureHandle texture, int slot, nint sharedHandle)
    {
        internal GpuTextureHandle Texture { get; } = texture;
        internal int Slot { get; } = slot;
        internal nint SharedHandle { get; } = sharedHandle;

        public void Dispose()
        {
            if (Slot >= 0)
                device.ReleaseSharedTexture(Texture);
        }
    }

    internal FrameTarget Acquire(int width, int height, bool useSharedPresent, long frameId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        EnsureUnifiedPresentTargets(width, height, useSharedPresent, frameId);
        if (HasExternalPresentTarget)
            return new FrameTarget(_device, ExternalPresentTarget, -1, 0);
        if (!_presentIsShared)
            return new FrameTarget(_device, _presentReadbackTarget, -1, 0);

        if (!TryAcquireSharedPresentSlot(out int slot, out var texture))
        {
            throw new D3D11SharedPresentBusyException(
                "D3D11 shared present could not acquire any keyed-mutex slot while all shared slots were transiently busy. " +
                "Zero-copy presentation is fail-closed and will not read pixels back to CPU.");
        }
        return new FrameTarget(_device, texture, slot, _presentSlotHandles[slot]);
    }

    private void ReleaseTexture(GpuTextureHandle texture)
    {
        if (texture.IsValid)
            _device.DestroyTexture(texture);
    }

    private void EnsureUnifiedPresentTargets(int width, int height, bool useSharedPresent, long frameId)
    {
        if (HasExternalPresentTarget)
        {
            if (_presentReadbackTarget.IsValid)
            {
                ReleaseTexture(_presentReadbackTarget);
                _presentReadbackTarget = default;
            }
            return;
        }

        ReclaimRetiredPresentSlots(frameId, forceAll: false);

        bool effectiveShared = useSharedPresent && _device.BackendKind == ShaderPreviewBackendKind.Direct3D11;
        bool allSharedSlotsValid = effectiveShared;
        if (allSharedSlotsValid)
        {
            for (int i = 0; i < _presentSlots.Length; i++)
            {
                if (!_presentSlots[i].IsValid)
                {
                    allSharedSlotsValid = false;
                    break;
                }
            }
        }
        if (_presentWidth == width && _presentHeight == height && _presentIsShared == effectiveShared
            && (effectiveShared ? allSharedSlotsValid : _presentReadbackTarget.IsValid))
        {
            return;
        }

        // Defer destruction of active shared present slots across resize boundaries so the
        // presentation thread never dereferences a destroyed handle mid-resize.
        RetireActiveSharedPresentSlots(frameId);
        ReleaseTexture(_presentReadbackTarget);
        _presentReadbackTarget = default;
        _presentWidth = width;
        _presentHeight = height;
        _presentIsShared = effectiveShared;
        _nextPresentSlot = 0;

        if (effectiveShared)
        {
            try
            {
                for (int i = 0; i < _presentSlots.Length; i++)
                {
                    var slotTex = _device.CreateTexture(new PreviewTextureDesc(
                        Width: width,
                        Height: height,
                        Format: PreviewTextureFormat.Rgba8Unorm,
                        Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                        SharedKeyedMutex: true));
                    _presentSlots[i] = slotTex;
                    _presentSlotHandles[i] = _device.GetTextureSharedHandle(slotTex);
                }
            }
            catch
            {
                // No frame can reference a partially constructed ring.
                ReleaseActiveSlots();
                throw;
            }
        }
        else
        {
            _presentReadbackTarget = _device.CreateTexture(new PreviewTextureDesc(
                Width: width,
                Height: height,
                Format: PreviewTextureFormat.Rgba8Unorm,
                Usage: PreviewTextureUsage.RenderTarget | PreviewTextureUsage.CopySource));
        }
    }

    private void RetireActiveSharedPresentSlots(long frameId)
    {
        for (int i = 0; i < _presentSlots.Length; i++)
        {
            if (_presentSlots[i].IsValid)
            {
                _retiredPresentSlots.Enqueue((frameId, _presentSlots[i]));
                _presentSlots[i] = default;
                _presentSlotHandles[i] = 0;
            }
        }
        ReclaimRetiredPresentSlots(frameId, forceAll: false);
    }

    private void ReclaimRetiredPresentSlots(long currentFrameId, bool forceAll)
    {
        const long GraceFrames = 3;
        const int MaxRetiredSlots = 9;
        while (_retiredPresentSlots.Count > 0)
        {
            var head = _retiredPresentSlots.Peek();
            if (!forceAll && (currentFrameId - head.RetireFrameId) < GraceFrames && _retiredPresentSlots.Count <= MaxRetiredSlots)
            {
                break;
            }

            _retiredPresentSlots.Dequeue();
            ReleaseTexture(head.Texture);
        }
    }

    private void ReleaseActiveSlots()
    {
        for (int i = 0; i < _presentSlots.Length; i++)
        {
            ReleaseTexture(_presentSlots[i]);
            _presentSlots[i] = default;
            _presentSlotHandles[i] = 0;
        }
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        ClearExternalPresentTarget();
        ReleaseActiveSlots();
        ReclaimRetiredPresentSlots(long.MaxValue, forceAll: true);
        ReleaseTexture(_presentReadbackTarget);
        _presentReadbackTarget = default;
        _presentWidth = 0;
        _presentHeight = 0;
    }

    private const uint SharedPresentAcquireBriefRetryTimeoutMs = 1u;

    private bool TryAcquireSharedPresentSlot(out int slot, out GpuTextureHandle targetSlot)
    {
        slot = -1;
        targetSlot = default;

        int slotCount = _presentSlots.Length;
        int start = _nextPresentSlot % slotCount;

        // Fast non-blocking probe across all triple-buffered shared present slots.
        for (int i = 0; i < slotCount; i++)
        {
            int candidate = (start + i) % slotCount;
            if (_presentSlots[candidate].IsValid && _device.AcquireSharedTexture(_presentSlots[candidate], timeoutMs: 0u))
            {
                slot = candidate;
                targetSlot = _presentSlots[candidate];
                _nextPresentSlot = (candidate + 1) % slotCount;
                return true;
            }
        }

        // Single brief 1ms retry on the oldest slot to ride out transient compositor handoff
        // without ever stalling the render worker for a full VSync interval.
        if (_presentSlots[start].IsValid
            && _device.AcquireSharedTexture(_presentSlots[start], timeoutMs: SharedPresentAcquireBriefRetryTimeoutMs))
        {
            slot = start;
            targetSlot = _presentSlots[start];
            _nextPresentSlot = (start + 1) % slotCount;
            return true;
        }

        return false;
    }
}
