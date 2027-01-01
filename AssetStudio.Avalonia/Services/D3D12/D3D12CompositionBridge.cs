using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    internal nint CompositionDevice => _device;
    internal nint CompositionContext => _context;
    internal nint CompositionImage(GpuTextureHandle handle) => GetTexture(handle).Image;
    internal int ReleaseCompositionMutex(GpuTextureHandle handle)
    {
        nint mutex = GetTexture(handle).KeyedMutex;
        return ((delegate* unmanaged[Stdcall]<nint, ulong, int>)(*(void***)mutex)[9])(mutex, 0);
    }
}

internal sealed unsafe partial class D3D12PreviewDevice
{
    internal enum PresentTransportMode
    {
        Auto = 0,
        Readback = 1,
        Dxgi = 2
    }

    internal readonly record struct D3D12PresentationStats(
        PresentTransportMode Mode,
        bool UsesCompositionBridge,
        double LastComposeMilliseconds,
        double AverageComposeMilliseconds,
        long AcceleratedPresentCount,
        long ReadbackFallbackCount,
        long QueuedReadbackCopies,
        long RecycledTransferSlots,
        long DiscardedTransferSlots,
        string? FallbackReason);

    internal sealed class CompositionPacket
    {
        internal readonly ViewportTransferId Id;
        internal readonly int Slot;
        internal readonly nint SharedHandle;
        internal readonly long Adapter;
        internal readonly Guid Device;
        internal readonly ulong Ready;
        private nint _pin;
        private int _references = 1, _returned;
        internal bool Active => Volatile.Read(ref _pin) != 0;

        internal CompositionPacket(ViewportTransferId id, int slot, long adapter, Guid device, nint shared, nint image, ulong ready)
        {
            Id = id;
            Slot = slot;
            Adapter = adapter;
            Device = device;
            SharedHandle = shared;
            Ready = ready;
            ((delegate* unmanaged[Stdcall]<nint, uint>)V(image)[1])(image);
            _pin = image;
        }

        internal void HoldUntil(Task operation)
        {
            if (operation.IsCompleted) return;
            if (Volatile.Read(ref _returned) != 0) throw new InvalidOperationException("Expired composition loan.");
            Interlocked.Increment(ref _references);
            _ = operation.ContinueWith(static (_, state) => ((CompositionPacket)state!).Drop(), this,
                CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }

        private void Drop()
        {
            if (Interlocked.Decrement(ref _references) == 0) Release(Interlocked.Exchange(ref _pin, 0));
        }

        internal void Return()
        {
            if (Interlocked.Exchange(ref _returned, 1) == 0) Drop();
        }
    }

    private sealed class BridgeSlot
    {
        internal nint Texture, Opened, Fence, Receiver;
        internal GpuTextureHandle Output;
        internal int Width, Height;
        internal ulong Done, PendingDone;
        internal CompositionPacket? Loan;
        internal int LastGeneration;
        internal long LastSequence;
        internal long LastSubmittedTimestamp;
        internal ulong LastReady;
        internal ulong LastObservedCompleted;
        internal int ProducerHoldingMutex;
        internal int LastMutexBusy;
    }

    private D3D11PreviewDevice? _compositor;
    private nint _device5, _context4;
    private BridgeSlot?[]? _bridgeSlots;
    private int _nextBridge;
    private PresentTransportMode _presentMode = PresentTransportMode.Auto;
    private int _compositionBridgeFallback;
    private int _recordedFallbackForSession;
    private long _readbackFallbackCount;
    private string? _compositionFallbackReason;

    internal PresentTransportMode PresentMode => _presentMode;
    internal string? CompositionFallbackReason
    {
        get
        {
            string? recorded = Volatile.Read(ref _compositionFallbackReason);
            if (recorded != null) return recorded;
            return _presentMode == PresentTransportMode.Auto && IsSoftware
                ? "Software WARP adapter uses CPU readback transport."
                : null;
        }
    }
    internal double LastComposeMilliseconds { get; private set; }
    internal double TotalComposeMilliseconds { get; private set; }
    internal long AcceleratedPresentCount { get; private set; }
    internal long ReadbackFallbackCount => Interlocked.Read(ref _readbackFallbackCount);

    internal bool UsesCompositionBridge => ResolveUsesCompositionBridge();

    internal enum BridgeOperation { SignalCopy, ObserveCompletion }
    internal Action<BridgeOperation>? BeforeBridgeOperation { get; set; }

    private void ApplyCompositionPolicy(PresentTransportMode mode, string? fallbackReason)
    {
        _presentMode = mode;
        if (mode == PresentTransportMode.Readback && fallbackReason != null)
            Volatile.Write(ref _compositionFallbackReason, fallbackReason);
    }

    private bool ResolveUsesCompositionBridge()
    {
        if (_presentMode == PresentTransportMode.Readback) return false;
        if (Volatile.Read(ref _compositionBridgeFallback) != 0) return false;
        if (_presentMode == PresentTransportMode.Auto && IsSoftware) return false;
        return true;
    }

    private void RecordReadbackFallback(string reason)
    {
        Volatile.Write(ref _compositionFallbackReason, reason);
        if (Interlocked.Exchange(ref _recordedFallbackForSession, 1) == 0)
            Interlocked.Increment(ref _readbackFallbackCount);
    }

    internal bool TryEnsureCompositionBridgeAvailable(out string? fallbackReason)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        if (_presentMode == PresentTransportMode.Readback)
        {
            fallbackReason = CompositionFallbackReason;
            return false;
        }
        if (IsSoftware)
        {
            if (_presentMode == PresentTransportMode.Auto)
            {
                Volatile.Write(ref _compositionBridgeFallback, 1);
                RecordReadbackFallback("Software WARP adapter uses CPU readback transport.");
                fallbackReason = CompositionFallbackReason;
                return false;
            }
            throw new NotSupportedException("Composition requires a hardware adapter.");
        }
        if (_compositor != null)
        {
            fallbackReason = null;
            return true;
        }
        if (Volatile.Read(ref _compositionBridgeFallback) != 0)
        {
            fallbackReason = CompositionFallbackReason;
            return false;
        }
        try
        {
            OpenBridge();
            fallbackReason = null;
            return true;
        }
        catch (Exception ex) when (_presentMode == PresentTransportMode.Auto &&
            ex is NotSupportedException or InvalidOperationException or ExternalException)
        {
            Volatile.Write(ref _compositionBridgeFallback, 1);
            string reason = $"DXGI composition unavailable on this adapter; falling back to CPU readback: {ex.Message}";
            RecordReadbackFallback(reason);
            OptimizationPolicy = D3D12OptimizationPolicy.WithUpdatedDecision(
                OptimizationPolicy,
                new D3D12OptimizationDecision(
                    "AcceleratedPresentation",
                    D3D12OptimizationPolicy.EnvPresent,
                    D3D12OptimizationStatus.Unavailable,
                    false,
                    reason));
            Logger.Warning(CompositionFallbackReason!);
            fallbackReason = CompositionFallbackReason;
            return false;
        }
    }

    internal D3D12PresentationStats CapturePresentationStats() => new(
        Mode: _presentMode,
        UsesCompositionBridge: UsesCompositionBridge,
        LastComposeMilliseconds: LastComposeMilliseconds,
        AverageComposeMilliseconds: AcceleratedPresentCount > 0 ? TotalComposeMilliseconds / AcceleratedPresentCount : 0.0,
        AcceleratedPresentCount: AcceleratedPresentCount,
        ReadbackFallbackCount: ReadbackFallbackCount,
        QueuedReadbackCopies: QueuedCopies,
        RecycledTransferSlots: RecycledTransferSlots,
        DiscardedTransferSlots: DiscardedTransferSlots,
        FallbackReason: CompositionFallbackReason);

    private static nint Interface(nint instance, Guid iid)
    {
        nint found = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(instance)[0])(instance, &iid, &found),
            $"QueryInterface({iid})");
        return found;
    }

    private void OpenBridge()
    {
        if (IsSoftware) throw new NotSupportedException("Composition requires a hardware adapter.");
        if (_compositor != null) return;
        var device = new D3D11PreviewDevice(AdapterLuid);
        try
        {
            if (device.AdapterLuid != AdapterLuid || device.Capabilities.IsSoftwareRenderer)
                throw new InvalidOperationException("The D3D11 compositor bridge requires the rendering adapter.");
            _device5 = Interface(device.CompositionDevice, new("8ffde202-a0e7-45df-9e01-e837801b5ea0"));
            _context4 = Interface(device.CompositionContext, new("917600da-f58c-4c33-98d8-3e15b390fa24"));
            _bridgeSlots = new BridgeSlot?[_frames.Length];
            _compositor = device;
        }
        catch
        {
            Release(_device5);
            Release(_context4);
            _device5 = _context4 = 0;
            device.Dispose();
            throw;
        }
    }

    private nint ImportForComposition(nint source, bool fence)
    {
        nint handle = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, void*, uint, char*, nint*, int>)V(_device)[31])
            (_device, source, null, 0x10000000, null, &handle), "CreateSharedHandle");
        using var owner = new SafeFileHandle(handle, ownsHandle: true);
        Guid id = fence ? new("affde9d1-1df7-4bb7-8a34-0f46251dab80") : new("6f15aaf2-d208-4e89-9ab4-489535d34f9c");
        nint imported = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, Guid*, nint*, int>)V(_device5)[fence ? 67 : 48])
            (_device5, handle, &id, &imported), fence ? "OpenSharedFence" : "OpenSharedResource1");
        return imported;
    }

    private BridgeSlot CreateBridgeSlot(int width, int height)
    {
        var slot = new BridgeSlot { Width = width, Height = height };
        try
        {
            ResourceDesc desc = new()
            {
                Dimension = 3, Format = 28, Width = (uint)width, Height = (uint)height,
                DepthOrArray = 1, Mips = 1, Samples = 1, Flags = 1
            };
            int* properties = stackalloc int[] { 1, 0, 0, 1, 1 };
            Guid texture = new("696442be-a72e-4059-bc79-5b5c98040fad");
            nint ptr = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, int*, uint, ResourceDesc*, int, void*, Guid*, nint*, int>)V(_device)[27])
                (_device, properties, 1, &desc, 0, null, &texture, &ptr), "Create shared DXGI composition texture");
            slot.Texture = ptr;
            slot.Opened = ImportForComposition(ptr, false);
            Guid fence = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
            nint signal = 0;
            Check(((delegate* unmanaged[Stdcall]<nint, ulong, int, Guid*, nint*, int>)V(_device)[36])
                (_device, 0, 1, &fence, &signal), "Create shared composition fence");
            slot.Fence = signal;
            slot.Receiver = ImportForComposition(signal, true);
            slot.Output = _compositor!.CreateTexture(new(width, height, PreviewTextureFormat.Rgba8Unorm,
                PreviewTextureUsage.RenderTarget | PreviewTextureUsage.ShaderResource | PreviewTextureUsage.CopySource,
                SharedKeyedMutex: true));
            if (!_compositor.HasKeyedMutex(slot.Output) || _compositor.GetTextureSharedHandle(slot.Output) == 0)
                throw new NotSupportedException("Avalonia requires a keyed D3D11 composition output.");
            return slot;
        }
        catch { ReleaseBridgeSlot(slot); throw; }
    }

    private void ReleaseBridgeSlot(BridgeSlot slot)
    {
        // Only unsubmitted, completed or drained slots reach this point.
        Release(slot.Opened);
        Release(slot.Texture);
        Release(slot.Receiver);
        Release(slot.Fence);
        if (slot.Output.IsValid) _compositor!.DestroyTexture(slot.Output);
    }

    internal D3D12BridgeSlotTelemetry[] CaptureBridgeSlotTelemetry()
    {
        var slots = Volatile.Read(ref _bridgeSlots);
        if (slots == null || slots.Length == 0)
        {
            return Array.Empty<D3D12BridgeSlotTelemetry>();
        }

        long now = Stopwatch.GetTimestamp();
        var result = new D3D12BridgeSlotTelemetry[slots.Length];
        for (int i = 0; i < slots.Length; i++)
        {
            var slot = Volatile.Read(ref slots[i]);
            if (slot == null)
            {
                result[i] = new D3D12BridgeSlotTelemetry(
                    SlotIndex: i,
                    Allocated: false,
                    Width: 0,
                    Height: 0,
                    Generation: 0,
                    Sequence: 0,
                    ProducerAdapterLuid: AdapterLuid,
                    ConsumerLoanActive: false,
                    KeyedMutexHeldByProducer: false,
                    LastMutexBusy: false,
                    ReadyFence: 0,
                    DoneFence: 0,
                    CompletedFence: 0,
                    PendingDoneFence: 0,
                    AgeMilliseconds: 0.0,
                    BusyReason: null);
                continue;
            }

            var loan = Volatile.Read(ref slot.Loan);
            bool loanActive = loan is { Active: true };
            bool producerHolding = Volatile.Read(ref slot.ProducerHoldingMutex) != 0;
            bool lastMutexBusy = Volatile.Read(ref slot.LastMutexBusy) != 0;
            ulong ready = Volatile.Read(ref slot.LastReady);
            ulong done = Volatile.Read(ref slot.Done);
            ulong completed = Volatile.Read(ref slot.LastObservedCompleted);
            ulong pendingDone = Volatile.Read(ref slot.PendingDone);
            long submittedTs = Volatile.Read(ref slot.LastSubmittedTimestamp);
            double ageMs = submittedTs > 0 && now > submittedTs
                ? (now - submittedTs) * 1000.0 / Stopwatch.Frequency
                : 0.0;

            string? busyReason = producerHolding
                ? "keyed-mutex-held-by-producer"
                : loanActive
                    ? "consumer-loan-active"
                    : pendingDone != 0
                        ? "copy-signal-pending"
                        : done > completed
                            ? "copy-fence-pending"
                            : lastMutexBusy
                                ? "keyed-mutex-busy"
                                : null;

            result[i] = new D3D12BridgeSlotTelemetry(
                SlotIndex: i,
                Allocated: true,
                Width: Volatile.Read(ref slot.Width),
                Height: Volatile.Read(ref slot.Height),
                Generation: Volatile.Read(ref slot.LastGeneration),
                Sequence: Volatile.Read(ref slot.LastSequence),
                ProducerAdapterLuid: AdapterLuid,
                ConsumerLoanActive: loanActive,
                KeyedMutexHeldByProducer: producerHolding,
                LastMutexBusy: lastMutexBusy,
                ReadyFence: ready,
                DoneFence: done,
                CompletedFence: completed,
                PendingDoneFence: pendingDone,
                AgeMilliseconds: ageMs,
                BusyReason: busyReason);
        }

        return result;
    }

    private void SignalBridgeCopy(BridgeSlot slot)
    {
        BeforeBridgeOperation?.Invoke(BridgeOperation.SignalCopy);
        ulong pending = Volatile.Read(ref slot.PendingDone);
        Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_context4)[147])
            (_context4, slot.Receiver, pending), "Signal D3D11 composition copy");
        ((delegate* unmanaged[Stdcall]<nint, void>)V(_context4)[111])(_context4);
        Volatile.Write(ref slot.Done, pending);
        Volatile.Write(ref slot.PendingDone, 0UL);
    }

    private int CompositionStatus() => ((delegate* unmanaged[Stdcall]<nint, int>)V(_device5)[39])(_device5);

    private static ulong CompletedBridgeCopy(BridgeSlot slot)
    {
        // The consumer is the last writer. Device removal on the producer alone
        // cannot confirm that D3D11 has finished reading the shared texture.
        ulong completed = ((delegate* unmanaged[Stdcall]<nint, ulong>)V(slot.Receiver)[8])(slot.Receiver);
        if (completed == ulong.MaxValue) throw new COMException("Composition fence is unavailable.");
        Volatile.Write(ref slot.LastObservedCompleted, completed);
        return completed;
    }

    private void DrainBridge()
    {
        if (_bridgeSlots == null) return;
        foreach (var slot in _bridgeSlots)
        {
            if (slot == null) continue;
            if (CompositionStatus() < 0) return;
            try
            {
                // Wait and CopyResource may already be in the immediate context even
                // when its Signal failed. Never wait for a value that was not issued.
                if (slot.PendingDone != 0) SignalBridgeCopy(slot);
                if (slot.Done == 0) continue;
                BeforeBridgeOperation?.Invoke(BridgeOperation.ObserveCompletion);
                if (CompletedBridgeCopy(slot) < slot.Done) FinishBridgeCopy(slot);
            }
            catch (COMException) when (CompositionStatus() < 0) { return; }
        }
    }

    private void FinishBridgeCopy(BridgeSlot slot)
    {
        using var removed = new EventWaitHandle(false, EventResetMode.ManualReset);
        using var complete = new EventWaitHandle(false, EventResetMode.AutoReset);
        uint cookie = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, uint*, int>)V(_device5)[65])
            (_device5, removed.SafeWaitHandle.DangerousGetHandle(), &cookie), "RegisterDeviceRemovedEvent");
        ulong target = Volatile.Read(ref slot.Done);
        ulong completedBefore = Volatile.Read(ref slot.LastObservedCompleted);
        long waitStart = Stopwatch.GetTimestamp();
        try
        {
            Check(CompositionStatus(), "Composition device status");
            Check(((delegate* unmanaged[Stdcall]<nint, ulong, nint, int>)V(slot.Receiver)[9])
                (slot.Receiver, target, complete.SafeWaitHandle.DangerousGetHandle()), "Wait for composition release");
            int signaled = WaitHandle.WaitAny([complete, removed]);
            int status = CompositionStatus();
            double elapsedMs = Stopwatch.GetElapsedTime(waitStart).TotalMilliseconds;
            if (status < 0 || signaled == 1)
            {
                RecordCpuWaitEvent(D3D12CpuWaitQueue.Bridge, D3D12CpuWaitReason.CompositionBridgeDrain,
                    target, completedBefore, completedBefore, elapsedMs, waitStart, deviceRemoved: true);
                Check(status, "Composition device status");
            }
            ulong completedAfter = CompletedBridgeCopy(slot);
            RecordCpuWaitEvent(D3D12CpuWaitQueue.Bridge, D3D12CpuWaitReason.CompositionBridgeDrain,
                target, completedBefore, completedAfter, elapsedMs, waitStart, deviceRemoved: false);
            if (completedAfter < target)
                throw new InvalidOperationException("D3D11 composition completion was not observed.");
        }
        finally { ((delegate* unmanaged[Stdcall]<nint, uint, void>)V(_device5)[66])(_device5, cookie); }
    }

    private void CloseBridge()
    {
        Exception? failure = null;
        if (_bridgeSlots != null)
        {
            foreach (var slot in _bridgeSlots)
            {
                if (slot == null) continue;
                try { ReleaseBridgeSlot(slot); }
                catch (Exception error) { failure ??= error; }
            }
            _bridgeSlots = null;
        }
        Release(_context4);
        Release(_device5);
        _context4 = _device5 = 0;
        _compositor?.Dispose();
        _compositor = null;
        if (failure != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(failure);
    }

    internal CompositionPacket ComposeViewport(GpuTextureHandle source, ViewportTransferId id)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        long startTimestamp = Stopwatch.GetTimestamp();
        var r = Get(source.Id);
        if (r.Texture.Width != id.Width || r.Texture.Height != id.Height || r.TargetFormat != 28 ||
            r.Desc.Samples != 1 || r.Desc.DepthOrArray != 1 || r.Desc.Mips != 1)
            throw new InvalidOperationException("Composition expects a resolved RGBA8 texture.");
        OpenBridge();
        Check(CompositionStatus(), "Composition device status");
        var slots = _bridgeSlots!;
        for (int i = 0; i < slots.Length; i++)
        {
            int index = (_nextBridge + i) % slots.Length;
            var slot = slots[index];
            if (slot != null)
            {
                if (slot.Loan is { Active: true }) continue;
                if (CompletedBridgeCopy(slot) < slot.Done) continue;
                if (slot.Width != id.Width || slot.Height != id.Height)
                {
                    slots[index] = null;
                    ReleaseBridgeSlot(slot);
                    slot = null;
                }
            }
            slot ??= slots[index] = CreateBridgeSlot(id.Width, id.Height);
            if (!_compositor!.TryAcquireKeyedMutex(slot.Output, 0, out bool busy))
            {
                if (busy)
                {
                    Volatile.Write(ref slot.LastMutexBusy, 1);
                    continue;
                }
                throw new InvalidOperationException("Composition output acquisition failed.");
            }
            Volatile.Write(ref slot.LastMutexBusy, 0);
            Volatile.Write(ref slot.ProducerHoldingMutex, 1);
            int releaseStatus;
            try
            {
                Transition(r, CopySource);
                IssueBarrier(slot.Texture, 0, CopyDestination, isBuffer: false);
                CopyTexture(new() { Ptr = slot.Texture }, new() { Ptr = r.Ptr });
                IssueBarrier(slot.Texture, CopyDestination, 0, isBuffer: false);
                Submit();
                ulong ready = checked(slot.Done + 1);
                ulong done = checked(ready + 1);
                Volatile.Write(ref slot.LastGeneration, id.Generation);
                Volatile.Write(ref slot.LastSequence, id.Sequence);
                Volatile.Write(ref slot.LastReady, ready);
                Volatile.Write(ref slot.LastSubmittedTimestamp, startTimestamp);
                Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_queue)[14])
                    (_queue, slot.Fence, ready), "Signal composition producer");
                // The producer signal on slot.Fence is queued after Submit()'s internal fence signal;
                // keep _unsignaled true so DrainDirectQueue guarantees completion even if D3D11 is lost.
                // Subsequent Submit() calls clear _unsignaled normally with zero steady-state drift.
                _unsignaled = true;
                Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_context4)[148])
                    (_context4, slot.Receiver, ready), "Wait for D3D12 producer");
                Volatile.Write(ref slot.PendingDone, done);
                var output = _compositor.CompositionImage(slot.Output);
                ((delegate* unmanaged[Stdcall]<nint, nint, nint, void>)V(_context4)[47])(_context4, output, slot.Opened);
                SignalBridgeCopy(slot);
                _nextBridge = (index + 1) % slots.Length;
                Volatile.Write(ref slot.Loan, new(id, index, AdapterLuid, Generation, _compositor.GetTextureSharedHandle(slot.Output), output, done));
            }
            catch (Exception error)
            {
                InvalidateQueue(error);
                throw;
            }
            finally
            {
                releaseStatus = _compositor.ReleaseCompositionMutex(slot.Output);
                Volatile.Write(ref slot.ProducerHoldingMutex, 0);
            }
            if (releaseStatus < 0)
            {
                slot.Loan?.Return();
                var failure = new COMException("D3D11 composition release failed.", releaseStatus);
                InvalidateQueue(failure);
                throw failure;
            }
            double elapsedMs = Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;
            LastComposeMilliseconds = elapsedMs;
            TotalComposeMilliseconds += elapsedMs;
            AcceleratedPresentCount++;
            return slot.Loan;
        }
        throw new D3D11SharedPresentBusyException("D3D12 composition outputs are in use.");
    }

    internal byte[] InspectComposition(CompositionPacket packet)
    {
        if (packet.Device != Generation || !packet.Active || _bridgeSlots?[packet.Slot] is not { } slot ||
            slot.Loan != packet || slot.Done != packet.Ready)
            throw new InvalidOperationException("Expired D3D12 composition packet.");
        if (CompletedBridgeCopy(slot) < packet.Ready)
            FinishBridgeCopy(slot);
        if (!_compositor!.TryAcquireKeyedMutex(slot.Output, 0, out _))
            throw new InvalidOperationException("Could not inspect the D3D11 copy.");
        try { return _compositor.ReadPixels(slot.Output, slot.Width, slot.Height, PreviewTextureFormat.Rgba8Unorm); }
        finally { Check(_compositor.ReleaseCompositionMutex(slot.Output), "Release composition inspection"); }
    }
}
