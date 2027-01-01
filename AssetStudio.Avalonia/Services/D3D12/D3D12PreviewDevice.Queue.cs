using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private sealed class Frame
    {
        internal int SlotIndex;
        internal nint Allocator, Commands;
        internal ulong Fence;
        internal ulong ComputeFence;
        internal readonly List<nint> Retired = [];
        internal readonly List<CpuView> FreedRtvs = [];
        internal readonly List<CpuView> FreedDsvs = [];
        internal readonly List<Placement> Intervals = [];
        internal readonly List<UploadPage> Uploads = [];
        internal readonly List<Resource> ArenaResidents = [];
        internal readonly List<ParallelWorkerLane> ParallelLanes = [];
        internal ulong ArenaEpoch;
        internal Resource? CbPadBuffer;
        internal long CbPadOffset;
        internal Dictionary<PaddedCbvKey, ulong>? CbPadCache;
        internal DynamicPages? Dynamic;
        internal int Page;
        internal DescriptorPages? Pages;
        internal nint Readback, ReadbackMap;
        internal long ReadbackSize;
        internal long RetiredBytes;
    }

    private readonly Frame[] _frames = [];
    private Frame? _recording;
    private Frame? _protectedArenaFrame;
    private bool _trimmingMemory;
    private int _cursor;
    private ulong _submitted;
    private bool _unsignaled;
    private Exception? _generationError;
    private Frame Current => _recording ?? BeginRecording();
    private nint List => Current.Commands;
    internal GpuFrameProfiler? ActiveProfiler { get; set; }
    internal ulong LastSubmission => _submitted;
    internal Guid Generation { get; } = Guid.NewGuid();

    private void CreateTimeline()
    {
        int* desc = stackalloc int[] { 0, 0, 0, 0 };
        Guid queueId = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        Guid fenceId = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
        nint queue = 0, fence = 0;
        _beforeOperation?.Invoke(Operation.CreateQueue);
        Check(((delegate* unmanaged[Stdcall]<nint, int*, Guid*, nint*, int>)V(_device)[8])
            (_device, desc, &queueId, &queue), "CreateCommandQueue");
        _queue = queue;
        Check(((delegate* unmanaged[Stdcall]<nint, ulong, int, Guid*, nint*, int>)V(_device)[36])
            (_device, 0, 0, &fenceId, &fence), "CreateFence");
        _fence = fence;
        Name(queue, "AssetStudio DIRECT");
    }

    private static void Name(nint obj, string value)
    {
        fixed (char* chars = value)
            Check(((delegate* unmanaged[Stdcall]<nint, char*, int>)V(obj)[6])(obj, chars), "SetName");
    }

    private Frame BeginRecording()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        var frame = _frames[_cursor] ??= new Frame { SlotIndex = _cursor };
        frame.SlotIndex = _cursor;
        Wait(frame.Fence);
        if (frame.ComputeFence != 0)
        {
            WaitComputeFenceOnCpu(frame.ComputeFence);
            frame.ComputeFence = 0;
        }
        Reclaim(frame);
        if (_submitted != 0) RespondToPressure();
        try
        {
            if (frame.Commands == 0)
            {
                Guid allocatorId = new("6102dee4-af59-4b09-b999-b44d73f09b24");
                Guid listId = new("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
                nint allocator = 0, commands = 0;
                Check(((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)V(_device)[9])
                    (_device, 0, &allocatorId, &allocator), "CreateCommandAllocator");
                frame.Allocator = allocator;
                Check(((delegate* unmanaged[Stdcall]<nint, uint, int, nint, nint, Guid*, nint*, int>)V(_device)[12])
                    (_device, 0, 0, allocator, 0, &listId, &commands), "CreateCommandList");
                frame.Commands = commands;
                Name(commands, $"AssetStudio DIRECT {_cursor}");
            }
            else
            {
                Check(((delegate* unmanaged[Stdcall]<nint, int>)V(frame.Allocator)[8])(frame.Allocator), "Allocator.Reset");
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)V(frame.Commands)[10])
                    (frame.Commands, frame.Allocator, 0), "CommandList.Reset");
            }
            frame.Page = 0;
            frame.CbPadOffset = 0;
            frame.CbPadCache?.Clear();
            if (frame.Readback == 0) frame.ReadbackMap = 0;
            ClearPendingBarriers();
            InvalidateStateCache();
            PromoteArenaResidents(frame, allowPoolReuse: true);
            frame.ArenaEpoch++;
            foreach (var page in frame.Uploads) page.Offset = 0;
            return _recording = frame;
        }
        catch (Exception error) { InvalidateQueue(error); throw; }
    }

    private InvalidOperationException Invalidated() => new("The D3D12 queue was invalidated.", _generationError);

    internal void RejectIncompleteScene(Exception error)
    {
        lock (_gate)
        {
            if (_disposed || _lost || _recording == null) return;
            // Pending uploads and resource transitions are already reflected in
            // the CPU state. Keep them pinned until teardown without submitting.
            InvalidateQueue(error);
        }
    }

    private void InvalidateQueue(Exception error)
    {
        if (_generationError != null) return;
        _generationError = error;
        _lost = true;
        error.Data["D3D12.Submission"] = _submitted;
        error.Data["D3D12.Generation"] = Generation;
        int reason = ((delegate* unmanaged[Stdcall]<nint, int>)V(_device)[37])(_device);
        error.Data["D3D12.DeviceRemovedReason"] = reason;
        if (reason < 0) RecordRemoval(error, reason);
    }

    private ulong CompletedValue()
    {
        ulong value = ((delegate* unmanaged[Stdcall]<nint, ulong>)V(_fence)[8])(_fence);
        if (value == ulong.MaxValue)
        {
            var error = new COMException("D3D12 device removed during fence completion.",
                ((delegate* unmanaged[Stdcall]<nint, int>)V(_device)[37])(_device));
            InvalidateQueue(error);
            throw error;
        }
        return value;
    }

    private void Wait(ulong value)
    {
        try
        {
            if (value != 0) _beforeOperation?.Invoke(Operation.Wait);
            WaitForCompletion(value);
            if (_messages != 0 && value != 0 && !_lost) ValidateMessages();
        }
        catch (Exception error)
        {
            if (!_lost) InvalidateQueue(error);
            throw;
        }
    }

    private void WaitForCompletion(ulong value)
    {
        if (value == 0 || CompletedValue() >= value) return;
        long start = Stopwatch.GetTimestamp();
        Check(((delegate* unmanaged[Stdcall]<nint, ulong, nint, int>)V(_fence)[9])
            (_fence, value, _completed.SafeWaitHandle.DangerousGetHandle()), "SetEventOnCompletion");
        _completed.WaitOne();
        if (CompletedValue() < value) throw new InvalidOperationException("D3D12 fence completion was not observed.");
        if (ActiveProfiler != null) ActiveProfiler.WaitMilliseconds += Stopwatch.GetElapsedTime(start).TotalMilliseconds;
    }

    private int Signal(ulong value) =>
        ((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_queue)[14])(_queue, _fence, value);

    private ulong Submit()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        if (_recording == null) return _submitted;
        Frame frame = _recording;
        nint commands = frame.Commands;
        try
        {
            ulong next = checked(_submitted + 1);
            FlushBarriers(commitPromotions: false);
            OnSubmittedDescriptors();
            ValidateMessages();
            _beforeOperation?.Invoke(Operation.Close);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)V(commands)[9])(commands), "CommandList.Close");
            SyncCopyQueueToDirect();
            SyncAsyncComputeToDirectBeforeExecute();
            _beforeOperation?.Invoke(Operation.Execute);
            ((delegate* unmanaged[Stdcall]<nint, int, nint*, void>)V(_queue)[10])(_queue, 1, &commands);
            _unsignaled = true;
            _beforeOperation?.Invoke(Operation.Signal);
            Check(Signal(next), "DIRECT.Signal");
            _unsignaled = false;
            _submitted = frame.Fence = next;
            if (PoolDynamicBuffers || TrimUploadPages) CompleteUploadRecording(frame);
            if (TrimUploadPages) ReturnedUploadBytes += TrimCopyStagingPages().ReclaimedBytes;
            _recording = null;
            _cursor = (_cursor + 1) % _frames.Length;
            return next;
        }
        catch (Exception error) { InvalidateQueue(error); throw; }
    }

    private ulong SubmitWithParallelWorkerLanes(Frame frame, int workerCount)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        nint primary = frame.Commands;
        try
        {
            ulong next = checked(_submitted + 1);
            FlushBarriers(commitPromotions: false);
            OnSubmittedDescriptors();
            ValidateMessages();
            _beforeOperation?.Invoke(Operation.Close);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)V(primary)[9])(primary), "CommandList.Close");
            SyncCopyQueueToDirect();
            SyncAsyncComputeToDirectBeforeExecute();
            int totalLists = checked(1 + workerCount);
            nint[]? rented = totalLists > 64 ? System.Buffers.ArrayPool<nint>.Shared.Rent(totalLists) : null;
            try
            {
                nint* stackLists = stackalloc nint[totalLists <= 64 ? totalLists : 1];
                fixed (nint* rentedPtr = rented)
                {
                    nint* execLists = rented != null ? rentedPtr : stackLists;
                    execLists[0] = primary;
                    for (int i = 0; i < workerCount; i++)
                        execLists[i + 1] = frame.ParallelLanes[i].Commands;
                    _beforeOperation?.Invoke(Operation.Execute);
                    ((delegate* unmanaged[Stdcall]<nint, int, nint*, void>)V(_queue)[10])(_queue, totalLists, execLists);
                }
            }
            finally
            {
                if (rented != null) System.Buffers.ArrayPool<nint>.Shared.Return(rented);
            }
            _unsignaled = true;
            _beforeOperation?.Invoke(Operation.Signal);
            Check(Signal(next), "DIRECT.Signal(Parallel)");
            _unsignaled = false;
            _submitted = frame.Fence = next;
            if (PoolDynamicBuffers || TrimUploadPages) CompleteUploadRecording(frame);
            if (TrimUploadPages) ReturnedUploadBytes += TrimCopyStagingPages().ReclaimedBytes;
            _recording = null;
            _cursor = (_cursor + 1) % _frames.Length;
            return next;
        }
        catch (Exception error) { InvalidateQueue(error); throw; }
    }

    public void Flush() => Submit();
    public void SubmitOffscreenFrame() => Submit();

    private void Retire(nint obj)
    {
        if (obj == 0) return;
        bool computeInFlight = !_disposed && _computeQueue != 0 && _computeSubmitted > ComputeCompletedValue();
        if (_disposed || (!computeInFlight && _recording == null && _submitted == 0))
        {
            Release(obj);
            return;
        }
        Frame target;
        if (_recording != null)
        {
            target = _recording;
        }
        else if (_submitted != 0)
        {
            int prev = (_cursor + _frames.Length - 1) % _frames.Length;
            target = _frames[prev] ??= new Frame { SlotIndex = prev };
        }
        else
        {
            target = _frames[_cursor] ??= new Frame { SlotIndex = _cursor };
        }
        if (computeInFlight && _computeSubmitted > target.ComputeFence)
            target.ComputeFence = _computeSubmitted;
        target.Retired.Add(obj);
    }

    private void Reclaim(Frame frame)
    {
        foreach (nint item in frame.Retired) Release(item);
        frame.Retired.Clear();
        if (frame.FreedRtvs.Count > 0)
        {
            foreach (var view in frame.FreedRtvs) _rtvPool.Return(view);
            frame.FreedRtvs.Clear();
        }
        if (frame.FreedDsvs.Count > 0)
        {
            foreach (var view in frame.FreedDsvs) _dsvPool.Return(view);
            frame.FreedDsvs.Clear();
        }
        foreach (var placement in frame.Intervals) placement.Return();
        frame.Intervals.Clear();
        frame.RetiredBytes = 0;
    }

    public void PollDeferredDestructions()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        ulong completed = CompletedValue();
        ulong computeCompleted = _computeFence != 0 ? ComputeCompletedValue() : ulong.MaxValue;
        foreach (var frame in _frames)
        {
            if (frame != null && frame != _recording && frame.Fence <= completed && frame.ComputeFence <= computeCompleted)
            {
                frame.ComputeFence = 0;
                Reclaim(frame);
            }
        }
        if (_trimmingMemory)
        {
            // Ensure TrimUnusedMemory never releases CbPadBuffer or Upload pages still referenced by COMPUTE.
            ulong pendingTrimCompute = 0;
            foreach (var frame in _frames)
            {
                if (frame != null && frame != _recording && frame.Fence <= completed && frame.ComputeFence > computeCompleted)
                    pendingTrimCompute = Math.Max(pendingTrimCompute, frame.ComputeFence);
            }
            if (pendingTrimCompute > 0)
            {
                WaitComputeFenceOnCpu(pendingTrimCompute);
                computeCompleted = ComputeCompletedValue();
                foreach (var frame in _frames)
                {
                    if (frame != null && frame != _recording && frame.Fence <= completed && frame.ComputeFence <= computeCompleted)
                    {
                        frame.ComputeFence = 0;
                        Reclaim(frame);
                    }
                }
            }
            TrimCopyStagingPages();
        }
    }

    private void DrainDirectQueue()
    {
        try
        {
            if (_unsignaled)
            {
                // Cover both a failed frame signal and any later shared-fence signals.
                ulong next = checked(_submitted + 1);
                Check(Signal(next), "Drain unconfirmed DIRECT submission");
                _submitted = next;
                _unsignaled = false;
            }
            WaitForCompletion(_submitted);
        }
        catch (COMException) when (_device != 0 && ((delegate* unmanaged[Stdcall]<nint, int>)V(_device)[37])(_device) < 0)
        {
            _lost = true;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            Exception? diagnostic = null;
            try
            {
                DrainCopyQueue();
                DrainAsyncComputeQueue();
                DrainDirectQueue();
                DrainBridge();
                if (_messages != 0 && !_lost)
                {
                    try { ValidateMessages(); }
                    catch (Exception error) { diagnostic = error; }
                }
            }
            catch (Exception failure)
            {
                // PSOs already held by command lists are independent of the library file.
                // Keep their resources pinned until a later drain confirms completion.
                InvalidateQueue(failure);
                ClosePipelineLibrary(save: false);
                throw;
            }
            _disposed = true;
            _evict = null;
            _recording = null;
            ClearPendingBarriers();
            try { ClosePipelineLibrary(save: !_lost && diagnostic == null); }
            catch (Exception error) { diagnostic ??= error; }
            DisposePipelines();
            try { CloseBridge(); }
            catch (Exception error) { diagnostic ??= error; }
            ReleaseViewport();
            ReleaseEnhancedLists();
            if (_appendPointsArgs.IsValid)
            {
                DestroyIndirectArgumentsBuffer(_appendPointsArgs);
                _appendPointsArgs = default;
            }
            foreach (var frame in _frames)
            {
                if (frame == null) continue;
                frame.ArenaResidents.Clear();
                frame.CbPadCache?.Clear();
                if (frame.CbPadBuffer != null)
                {
                    Release(frame.CbPadBuffer.Ptr);
                    frame.CbPadBuffer = null;
                    frame.CbPadOffset = 0;
                }
                ReleaseParallelLanes(frame);
                Release(frame.Commands);
                Release(frame.Allocator);
                DestroyPages(frame.Pages);
                Reclaim(frame);
                foreach (var page in frame.Uploads) Release(page.Ptr);
                if (frame.Dynamic is { } pool)
                {
                    ReleaseMappedBuffers(pool.Available);
                    ReleaseMappedBuffers(pool.Pending);
                }
                if (frame.Readback != 0)
                {
                    UnmapRead(frame.Readback);
                    Release(frame.Readback);
                    frame.Readback = 0;
                }
                frame.ReadbackMap = 0;
            }
            foreach (var resource in _resources.Values) Destroy(resource);
            _resources.Clear();
            ClearResourceFastTable();
            DisposeCopyQueue();
            DisposeAsyncComputeQueue();
            DisposeBindlessHeaps();
            ReleaseNullConstantBuffer();
            ReleaseTargetPools();
            foreach (var page in _heaps) Release(page.Ptr);
            _heaps.Clear();
            ReleaseConstantDrawSignatures();
            Release(_drawSignature);
            Release(_dispatchSignature);
            Release(_pointsSignature);
            Release(_clearSource);
            Release(_nullTarget);
            Release(_queue);
            Release(_fence);
            if (CollectLiveObjectsOnClose)
            {
                try { ReportLiveChildren(); }
                catch (Exception error) { diagnostic ??= error; }
            }
            Release(_messages);
            StopBudgetNotifications();
            Release(_device);
            Release(_adapter);
            _completed.Dispose();
            if (diagnostic != null) System.Runtime.ExceptionServices.ExceptionDispatchInfo.Throw(diagnostic);
        }
    }

    private nint CreateHeap(int type, int count, bool visible)
    {
        int* desc = stackalloc int[] { type, count, visible ? 1 : 0, 0 };
        Guid iid = new("8efb471d-616c-4f49-90f7-127bb763fa51");
        nint heap = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, int*, Guid*, nint*, int>)V(_device)[14])
            (_device, desc, &iid, &heap), "CreateDescriptorHeap");
        return heap;
    }

    private uint Increment(int type) =>
        ((delegate* unmanaged[Stdcall]<nint, int, uint>)V(_device)[15])(_device, type);

    private static nuint CpuStart(nint heap)
    {
        nuint handle;
        ((delegate* unmanaged[Stdcall]<nint, nuint*, nuint*>)V(heap)[9])(heap, &handle);
        return handle;
    }

    private static ulong GpuStart(nint heap)
    {
        ulong handle;
        ((delegate* unmanaged[Stdcall]<nint, ulong*, ulong*>)V(heap)[10])(heap, &handle);
        return handle;
    }
}
