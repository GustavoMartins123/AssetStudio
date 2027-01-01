using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private sealed class CopyFrame
    {
        internal nint Allocator, Commands;
        internal ulong Fence;
        internal readonly List<UploadPage> Uploads = [];
        internal int Page;
        internal bool HasCommands;
        internal long UploadedBytes;
    }

    private nint _copyQueue, _copyFence;
    private EventWaitHandle? _copyCompleted;
    private CopyFrame?[] _copyFrames = [];
    private CopyFrame? _copyRecording;
    private int _copyCursor;
    private ulong _copySubmitted;
    private ulong _directWaitedCopyFence;
    private ulong _computeWaitedCopyFence;
    private bool _copyUnsignaled;

    internal bool CopyQueueEnabled { get; private set; }
    internal long CopyQueueSubmissions { get; private set; }
    internal long CopyQueueBytesUploaded { get; private set; }
    internal long CopyQueueOperations { get; private set; }
    internal ulong LastCopySubmission => _copySubmitted;

    private void CreateCopyQueue()
    {
        if (!CopyQueueEnabled) return;
        int* desc = stackalloc int[] { 3, 0, 0, 0 }; // D3D12_COMMAND_LIST_TYPE_COPY = 3
        Guid queueId = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        Guid fenceId = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
        nint queue = 0, fence = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, int*, Guid*, nint*, int>)V(_device)[8])
            (_device, desc, &queueId, &queue), "CreateCommandQueue(COPY)");
        _copyQueue = queue;
        Check(((delegate* unmanaged[Stdcall]<nint, ulong, int, Guid*, nint*, int>)V(_device)[36])
            (_device, 0, 0, &fenceId, &fence), "CreateFence(COPY)");
        _copyFence = fence;
        _copyCompleted = new EventWaitHandle(false, EventResetMode.AutoReset);
        _copyFrames = new CopyFrame?[_frames.Length];
        Name(queue, "AssetStudio COPY");
    }

    private ulong CopyCompletedValue()
    {
        if (_copyFence == 0) return 0;
        ulong value = ((delegate* unmanaged[Stdcall]<nint, ulong>)V(_copyFence)[8])(_copyFence);
        if (value == ulong.MaxValue)
        {
            var error = new COMException("D3D12 device removed during COPY fence completion.",
                ((delegate* unmanaged[Stdcall]<nint, int>)V(_device)[37])(_device));
            InvalidateQueue(error);
            throw error;
        }
        return value;
    }

    private void WaitCopyFenceOnCpu(ulong value, D3D12CpuWaitReason reason = D3D12CpuWaitReason.Unspecified)
    {
        if (value == 0 || _copyFence == 0) return;
        ulong completedBefore = CopyCompletedValue();
        if (completedBefore >= value) return;
        long start = Stopwatch.GetTimestamp();
        Check(((delegate* unmanaged[Stdcall]<nint, ulong, nint, int>)V(_copyFence)[9])
            (_copyFence, value, _copyCompleted!.SafeWaitHandle.DangerousGetHandle()), "COPY.SetEventOnCompletion");
        _copyCompleted.WaitOne();
        ulong completedAfter;
        try
        {
            completedAfter = CopyCompletedValue();
        }
        catch
        {
            double failedElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            RecordCpuWaitEvent(D3D12CpuWaitQueue.Copy, reason, value, completedBefore, completedBefore, failedElapsedMs, start, deviceRemoved: true);
            if (ActiveProfiler != null) ActiveProfiler.WaitMilliseconds += failedElapsedMs;
            throw;
        }
        double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        RecordCpuWaitEvent(D3D12CpuWaitQueue.Copy, reason, value, completedBefore, completedAfter, elapsedMs, start, deviceRemoved: false);
        if (ActiveProfiler != null) ActiveProfiler.WaitMilliseconds += elapsedMs;
        if (completedAfter < value)
            throw new InvalidOperationException("D3D12 COPY fence completion was not observed.");
    }

    private CopyFrame BeginCopyRecording()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        if (_copyRecording != null) return _copyRecording;
        var frame = _copyFrames[_copyCursor] ??= new CopyFrame();
        WaitCopyFenceOnCpu(frame.Fence, D3D12CpuWaitReason.CopySlotReuse);
        try
        {
            if (frame.Commands == 0)
            {
                Guid allocatorId = new("6102dee4-af59-4b09-b999-b44d73f09b24");
                Guid listId = new("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
                nint allocator = 0, commands = 0;
                Check(((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)V(_device)[9])
                    (_device, 3, &allocatorId, &allocator), "CreateCommandAllocator(COPY)");
                frame.Allocator = allocator;
                Check(((delegate* unmanaged[Stdcall]<nint, uint, int, nint, nint, Guid*, nint*, int>)V(_device)[12])
                    (_device, 0, 3, allocator, 0, &listId, &commands), "CreateCommandList(COPY)");
                frame.Commands = commands;
                Name(commands, $"AssetStudio COPY {_copyCursor}");
            }
            else
            {
                Check(((delegate* unmanaged[Stdcall]<nint, int>)V(frame.Allocator)[8])(frame.Allocator), "CopyAllocator.Reset");
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)V(frame.Commands)[10])
                    (frame.Commands, frame.Allocator, 0), "CopyCommandList.Reset");
            }
            frame.Page = 0;
            frame.HasCommands = false;
            frame.UploadedBytes = 0;
            for (int i = 0; i < frame.Uploads.Count; i++) frame.Uploads[i].Offset = 0;
            return _copyRecording = frame;
        }
        catch (Exception error)
        {
            InvalidateQueue(error);
            throw;
        }
    }

    private (nint Ptr, nint Map, long Offset) AllocateCopyStaging(CopyFrame frame, long bytes, int alignment)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(bytes);
        _beforeOperation?.Invoke(Operation.Upload);
        while (true)
        {
            if (frame.Page == frame.Uploads.Count)
            {
                long required = Align(bytes, 65536);
                long grown = frame.Uploads.Count == 0
                    ? required
                    : Align(checked(frame.Uploads[^1].Capacity * 2), 65536);
                long capacity = Math.Max(required, grown);
                nint ptr = Committed(BufferDesc(capacity), 2, GenericRead);
                try { frame.Uploads.Add(new(ptr, Map(ptr, 0), capacity, AddressOf(ptr))); }
                catch { Release(ptr); throw; }
                _stagingBytes += capacity;
                _mappedBytes += capacity;
                ArenaGrowthCount++;
            }
            var page = frame.Uploads[frame.Page];
            long offset = Align(page.Offset, alignment);
            if (bytes <= page.Capacity - offset)
            {
                page.Offset = offset + bytes;
                ArenaAllocations++;
                ArenaBytesUsed += bytes;
                return (page.Ptr, page.Map + checked((nint)offset), offset);
            }
            frame.Page++;
        }
    }

    internal ulong FlushCopyQueue()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        if (_copyQueue == 0 || _copyRecording == null) return _copySubmitted;
        var frame = _copyRecording;
        if (!frame.HasCommands)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, int>)V(frame.Commands)[9])(frame.Commands), "CopyCommandList.Close");
            _copyRecording = null;
            return _copySubmitted;
        }
        nint commands = frame.Commands;
        try
        {
            ulong next = checked(_copySubmitted + 1);
            Check(((delegate* unmanaged[Stdcall]<nint, int>)V(commands)[9])(commands), "CopyCommandList.Close");
            ((delegate* unmanaged[Stdcall]<nint, int, nint*, void>)V(_copyQueue)[10])(_copyQueue, 1, &commands);
            _copyUnsignaled = true;
            Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_copyQueue)[14])
                (_copyQueue, _copyFence, next), "COPY.Signal");
            _copyUnsignaled = false;
            _copySubmitted = frame.Fence = next;
            CopyQueueSubmissions++;
            CopyQueueBytesUploaded += frame.UploadedBytes;
            _copyRecording = null;
            _copyCursor = (_copyCursor + 1) % _copyFrames.Length;
            return next;
        }
        catch (Exception error)
        {
            InvalidateQueue(error);
            throw;
        }
    }

    private void SyncCopyQueueToDirect()
    {
        if (_copyQueue == 0) return;
        if (_copyRecording != null && _copyRecording.HasCommands)
            FlushCopyQueue();
        if (_copySubmitted > _directWaitedCopyFence)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_queue)[15])
                (_queue, _copyFence, _copySubmitted), "DIRECT.Wait(COPY)");
            _directWaitedCopyFence = _copySubmitted;
            CrossQueueFenceWaits++;
        }
    }

    private void SyncCopyQueueToCompute()
    {
        if (_copyQueue == 0 || _computeQueue == 0) return;
        if (_copyRecording != null && _copyRecording.HasCommands)
            FlushCopyQueue();
        if (_copySubmitted > _computeWaitedCopyFence)
        {
            Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_computeQueue)[15])
                (_computeQueue, _copyFence, _copySubmitted), "COMPUTE.Wait(COPY)");
            _computeWaitedCopyFence = _copySubmitted;
            CrossQueueFenceWaits++;
        }
    }

    private bool CanRouteInitialBufferToCopyQueue(Resource resource, long dataBytes, bool aliasingQueuedOnDirect)
    {
        if (!CopyQueueEnabled || _copyQueue == 0 || _lost) return false;
        if (resource.Map != 0 || aliasingQueuedOnDirect || dataBytes <= 0) return false;
        // Brand-new DEFAULT heap buffers start in COMMON and decay back to COMMON after COPY execution.
        return !resource.Mutable || resource.Kind == PreviewBufferKind.StructuredShaderResource;
    }

    private bool CanRouteInitialTextureToCopyQueue(Resource resource, bool willGenerateMips, bool aliasingQueuedOnDirect)
    {
        if (!CopyQueueEnabled || _copyQueue == 0 || _lost) return false;
        if (aliasingQueuedOnDirect || resource.Desc.Samples != 1 || willGenerateMips) return false;
        // Render-target and depth-stencil textures queue DIRECT placement DISCARD or start non-COMMON,
        // so routing initial data to COPY would race with or be wiped by the pending DIRECT discard.
        if ((resource.Desc.Flags & 3) != 0 || resource.State != 0) return false;
        // Brand-new textures start in COMMON (compatible with COPY queue in both Legacy and Enhanced Barriers)
        // and remain/decay in COMMON after COPY.ExecuteCommandLists for DIRECT consumption.
        return true;
    }

    private void WaitResourceCopyCompleteIfPending(Resource resource)
    {
        if (_disposed || _lost || _copyQueue == 0 || resource.CopyFence == 0) return;
        if (resource.CopyFence <= CopyCompletedValue())
        {
            resource.CopyFence = 0;
            return;
        }
        if (_copyRecording != null && _copyRecording.HasCommands && resource.CopyFence > _copySubmitted)
            FlushCopyQueue();
        if (resource.CopyFence > CopyCompletedValue())
            WaitCopyFenceOnCpu(resource.CopyFence, D3D12CpuWaitReason.ResourceDestroyCopyDrain);
        resource.CopyFence = 0;
    }

    private void UploadNewBufferOnCopyQueue(Resource resource, ReadOnlySpan<byte> data)
    {
        long copySize = data.Length;
        if (resource.Kind == PreviewBufferKind.Constant)
        {
            long alignedEnd = resource.Size <= 65536 ? Align(resource.Size, 256) : Align(data.Length, 256);
            if (alignedEnd <= checked((long)resource.Desc.Width))
                copySize = Math.Max(copySize, alignedEnd);
        }
        var frame = BeginCopyRecording();
        var stage = AllocateCopyStaging(frame, copySize, 16);
        data.CopyTo(new Span<byte>((void*)stage.Map, data.Length));
        if (data.Length < copySize)
            NativeMemory.Clear((byte*)stage.Map + data.Length, checked((nuint)(copySize - data.Length)));
        ((delegate* unmanaged[Stdcall]<nint, nint, long, nint, long, long, void>)V(frame.Commands)[15])
            (frame.Commands, resource.Ptr, 0, stage.Ptr, stage.Offset, copySize);
        frame.HasCommands = true;
        frame.UploadedBytes += copySize;
        CopyQueueOperations++;
        resource.CopyFence = checked(_copySubmitted + 1);
        resource.State = 0;
        resource.StateSubmission = ulong.MaxValue;
        ActiveProfiler?.RecordUpload(data.Length);
    }

    private int UploadTextureSubresourceOnCopyQueue(Resource resource, int index, ReadOnlySpan<byte> source, int rowPitch, int slicePitch)
    {
        if (resource.Desc.Samples != 1)
            throw new ArgumentException("D3D12 cannot upload a linear buffer into a multisampled texture.");
        var layout = Layout(resource, index, out int rows, out int bytes, out long size);
        int pitch = rowPitch == 0 ? bytes : rowPitch;
        int slice = slicePitch == 0 ? checked(rows * pitch) : slicePitch;
        int required = checked((rows - 1) * pitch + bytes);
        if (pitch < bytes || slice < required || source.Length < checked((layout.Depth - 1) * slice + required))
            throw new ArgumentException($"Invalid source for D3D12 subresource {index}, expected {rows} rows of {bytes} bytes.");
        var frame = BeginCopyRecording();
        var stage = AllocateCopyStaging(frame, size, 512);
        layout.Offset = stage.Offset;
        for (int z = 0; z < layout.Depth; ++z)
            for (int y = 0; y < rows; ++y)
                source.Slice(z * slice + y * pitch, bytes).CopyTo(
                    new Span<byte>((byte*)stage.Map + ((long)z * rows + y) * layout.Pitch, bytes));
        var dst = new CopyLocation { Ptr = resource.Ptr, Subresource = index };
        var src = new CopyLocation { Ptr = stage.Ptr, Type = 1, Layout = layout };
        ((delegate* unmanaged[Stdcall]<nint, CopyLocation*, uint, uint, uint, CopyLocation*, void*, void>)V(frame.Commands)[16])
            (frame.Commands, &dst, 0, 0, 0, &src, null);
        frame.HasCommands = true;
        frame.UploadedBytes += size;
        CopyQueueOperations++;
        resource.CopyFence = checked(_copySubmitted + 1);
        int copied = checked(layout.Depth * rows * bytes);
        ActiveProfiler?.RecordUpload(copied);
        return copied;
    }

    private void DrainCopyQueue()
    {
        if (_copyQueue == 0) return;
        if (_copyRecording != null)
        {
            // Close any unsubmitted COPY list without submitting new work during teardown.
            ((delegate* unmanaged[Stdcall]<nint, int>)V(_copyRecording.Commands)[9])(_copyRecording.Commands);
            _copyRecording = null;
        }
        if (_lost) return;
        try
        {
            if (_copyUnsignaled)
            {
                ulong next = checked(_copySubmitted + 1);
                Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_copyQueue)[14])
                    (_copyQueue, _copyFence, next), "Drain unconfirmed COPY submission");
                _copySubmitted = next;
                _copyUnsignaled = false;
            }
            WaitCopyFenceOnCpu(_copySubmitted, D3D12CpuWaitReason.CopyQueueDrain);
        }
        catch (COMException ex) when (_device != 0 && ((delegate* unmanaged[Stdcall]<nint, int>)V(_device)[37])(_device) is int removedReason && removedReason < 0)
        {
            RecordRemoval(ex, removedReason);
            _lost = true;
        }
    }

    private (long ReclaimedBytes, int ReclaimedCount) TrimCopyStagingPages()
    {
        if (_copyQueue == 0 || _copyFrames.Length == 0 || _lost) return default;
        ulong completed = CopyCompletedValue();
        long bytes = 0;
        int count = 0;
        for (int i = 0; i < _copyFrames.Length; i++)
        {
            var frame = _copyFrames[i];
            if (frame == null || frame == _copyRecording || frame.Fence > completed) continue;
            for (int u = 0; u < frame.Uploads.Count; u++)
            {
                var page = frame.Uploads[u];
                Release(page.Ptr);
                _stagingBytes -= page.Capacity;
                _mappedBytes -= page.Capacity;
                bytes += page.Capacity;
                count++;
            }
            frame.Uploads.Clear();
        }
        return (bytes, count);
    }

    private void DisposeCopyQueue()
    {
        _copyRecording = null;
        for (int i = 0; i < _copyFrames.Length; i++)
        {
            var frame = _copyFrames[i];
            if (frame == null) continue;
            Release(frame.Commands);
            Release(frame.Allocator);
            for (int u = 0; u < frame.Uploads.Count; u++)
            {
                var page = frame.Uploads[u];
                Release(page.Ptr);
                _stagingBytes -= page.Capacity;
                _mappedBytes -= page.Capacity;
            }
            frame.Uploads.Clear();
        }
        _copyFrames = [];
        Release(_copyQueue);
        Release(_copyFence);
        _copyQueue = 0;
        _copyFence = 0;
        _copyCompleted?.Dispose();
        _copyCompleted = null;
    }
}
