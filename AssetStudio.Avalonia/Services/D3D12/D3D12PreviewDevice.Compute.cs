using System;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private nint _drawSignature, _dispatchSignature, _pointsSignature;
    private nint _clearSource;
    internal bool UseGpuBufferClear { get; init; }
    internal long GpuClearBytes { get; private set; }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ)
    {
        if (groupsX > 65535 || groupsY > 65535 || groupsZ > 65535)
            throw new ArgumentOutOfRangeException(nameof(groupsX));
        PrepareCompute();
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)V(List)[14])(List, groupsX, groupsY, groupsZ);
    }

    public void ClearComputeOutput(GpuComputeBufferHandle buffer)
    {
        var r = Get(buffer.Id);
        if (UseGpuBufferClear)
        {
            if (!r.IsBuffer || (r.Desc.Flags & 4) == 0 || (r.Size & 3) != 0)
                throw new ArgumentException("A D3D12 raw UAV clear requires a whole number of DWORDs.");
            WriteView raw = new() { Format = 39, Dimension = 1, Elements = checked((uint)(r.Size / 4)), Raw = 1 };
            ClearUav(r, &raw);
            GpuClearBytes += r.Size;
            return;
        }
        var zero = Upload(r.Size, 4);
        NativeMemory.Clear((void*)zero.Map, checked((nuint)r.Size));
        Transition(r, CopyDestination);
        CopyBuffer(r.Ptr, 0, zero.Ptr, zero.Offset, r.Size);
    }

    public void ClearComputeOutput(GpuTextureHandle texture)
    {
        var r = Get(texture.Id);
        if ((r.Desc.Flags & 4) == 0) throw new ArgumentException("Texture does not support unordered access.");
        ClearUav(r, null);
    }

    private void ClearUav(Resource r, WriteView* view)
    {
        nint list = List;
        Transition(r, 8);
        if (_clearSource == 0) _clearSource = CreateHeap(0, 1, false);
        nuint cpu = CpuStart(_clearSource);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, WriteView*, nuint, void>)V(_device)[19])(_device, r.Ptr, 0, view, cpu);
        var pages = Current.Pages ??= new();
        var heap = pages.Views;
        ReserveTable(heap, 0, 1);
        ulong offset = (ulong)heap.Used++ * heap.Increment;
        ((delegate* unmanaged[Stdcall]<nint, uint, nuint, nuint, int, void>)V(_device)[24])
            (_device, 1, heap.Cpu + (nuint)offset, cpu, 0);
        DescriptorWrites++;
        if (pages.BoundViews != heap.Pointer)
        {
            nint gpu = heap.Pointer;
            ((delegate* unmanaged[Stdcall]<nint, int, nint*, void>)V(list)[28])(list, 1, &gpu);
            pages.BoundViews = gpu;
            pages.BoundSamplers = 0;
            DescriptorHeapSwitches++;
        }
        // The CPU descriptor is consumed by the call. The visible copy belongs to the recording frame.
        uint* zero = stackalloc uint[] { 0, 0, 0, 0 };
        ((delegate* unmanaged[Stdcall]<nint, ulong, nuint, nint, void*, int, void*, void>)V(list)[r.IsBuffer ? 49 : 50])
            (list, heap.Gpu + offset, cpu, r.Ptr, zero, 0, null);
    }

    public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(drawCount);
        return new(Register(Storage(checked(drawCount * 5), 4)));
    }

    public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data) =>
        UpdateIndirectArgumentsBufferRange(argsBuffer, 0, data, false);

    public void UpdateIndirectArgumentsBufferRange(GpuIndirectBufferHandle argsBuffer, int commandOffset,
        ReadOnlySpan<uint> data, bool noOverwrite) =>
        Write(Get(argsBuffer.Id), MemoryMarshal.AsBytes(data), (long)commandOffset * 20);

    [StructLayout(LayoutKind.Sequential)]
    private struct SignatureDesc
    {
        internal int Stride, Count;
        internal int* Arguments;
        internal uint NodeMask;
    }

    private nint Signature(ref nint cache, int type, int stride)
    {
        if (cache != 0) return cache;
        int* argument = stackalloc int[] { type, 0, 0, 0 };
        SignatureDesc desc = new() { Stride = stride, Count = 1, Arguments = argument };
        Guid iid = new("c36a797c-ec80-4f0a-8985-a7b2475082d1");
        nint sig = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, SignatureDesc*, nint, Guid*, nint*, int>)V(_device)[41])
            (_device, &desc, 0, &iid, &sig), "CreateCommandSignature");
        return cache = sig;
    }

    internal static void ValidateIndirect(long bytes, int offset, int stride, int count)
    {
        if (offset < 0 || (offset & 3) != 0 || count < 0 || stride <= 0 || (long)stride * count > bytes - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "Invalid D3D12 indirect range.");
    }

    private void Execute(nint signature, Resource args, int offset, int count, Resource? counter = null, int counterOffset = 0)
    {
        Transition(args, 512);
        if (counter != null)
        {
            ValidateIndirect(counter.Size, counterOffset, 4, 1);
            Transition(counter, 512);
        }
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, nint, int, nint, long, nint, long, void>)V(list)[59])
            (list, signature, count, args.Ptr, offset, counter?.Ptr ?? 0, counterOffset);
    }

    public void DispatchIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset = 0)
    {
        var args = Get(argsBuffer.Id);
        ValidateIndirect(args.Size, byteOffset, 12, 1);
        PrepareCompute();
        Execute(Signature(ref _dispatchSignature, 2, 12), args, byteOffset, 1);
    }

    public void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset) =>
        MultiDrawIndexedIndirect(argsBuffer, byteOffset, 1);

    public void MultiDrawIndexedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount) =>
        DrawIndirect(Get(argsBuffer.Id), byteOffset, drawCount, null, 0);

    public void MultiDrawIndexedIndirectCount(GpuIndirectBufferHandle argsBuffer, int byteOffset,
        GpuComputeBufferHandle counter, int counterOffset, int maxDrawCount) =>
        DrawIndirect(Get(argsBuffer.Id), byteOffset, maxDrawCount, Get(counter.Id), counterOffset);

    private void DrawIndirect(Resource args, int offset, int count, Resource? counter, int counterOffset)
    {
        ValidateIndirect(args.Size, offset, 20, count);
        if (count == 0) return;
        PrepareDraw(true);
        Execute(Signature(ref _drawSignature, 1, 20), args, offset, count, counter, counterOffset);
    }

    public void CopyStructureCount(GpuAppendBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
        CopyCounter(Get(source.Id), Get(destination.Id), destinationByteOffset);
    public void CopyStructureCount(GpuComputeBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
        CopyCounter(Get(source.Id), Get(destination.Id), destinationByteOffset);

    private void CopyCounter(Resource source, Resource destination, int offset)
    {
        ValidateIndirect(destination.Size, offset, 4, 1);
        if (source.Counter == 0) throw new InvalidOperationException("UAV has no structure counter.");
        IssueBarrier(source.Counter, source.CounterSubmission == _submitted ? 8 : 0, CopySource);
        Transition(destination, CopyDestination);
        CopyBuffer(destination.Ptr, offset, source.Counter, 0, sizeof(uint));
        IssueBarrier(source.Counter, CopySource, 8);
        source.CounterSubmission = _submitted;
    }

    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer)
    {
        var args = CreateIndirectArgumentsBuffer(1);
        try
        {
            UpdateIndirectArgumentsBuffer(args, [0, 1, 0, 0]);
            CopyStructureCount(appendBuffer, args);
            SetTopology(PreviewPrimitiveTopology.PointList);
            PrepareDraw(false);
            Execute(Signature(ref _pointsSignature, 0, 16), Get(args.Id), 0, 1);
        }
        finally { DestroyIndirectArgumentsBuffer(args); }
    }
}
