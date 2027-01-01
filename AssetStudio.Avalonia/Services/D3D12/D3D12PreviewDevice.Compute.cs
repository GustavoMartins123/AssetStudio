using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    [StructLayout(LayoutKind.Sequential)]
    private struct IndirectArgumentDesc
    {
        internal int Type, Param0, Param1, Param2;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SignatureDesc
    {
        internal int Stride, Count;
        internal IndirectArgumentDesc* Arguments;
        internal uint NodeMask;
    }

    private readonly record struct ConstantDrawSignatureKey(
        nint RootSignature, int RootParamIndex, int DestOffset, int Num32BitValues, int ByteStride);

    private nint _drawSignature, _dispatchSignature, _pointsSignature;
    private readonly Dictionary<ConstantDrawSignatureKey, nint> _constantDrawSignatures = [];
    private readonly List<ConstantDrawSignatureKey> _signatureEvictScratch = [];
    private nint _clearSource;
    private GpuIndirectBufferHandle _appendPointsArgs;
    internal bool UseGpuBufferClear { get; init; }
    internal long GpuClearBytes { get; private set; }
    internal long SingleIndirectDrawCalls { get; private set; }
    internal long MultiDrawIndirectCalls { get; private set; }
    internal long MultiDrawIndirectCountCalls { get; private set; }
    internal long IndirectCommandsExecuted { get; private set; }
    internal long ComputeDispatches { get; private set; }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ)
    {
        if (groupsX > 65535 || groupsY > 65535 || groupsZ > 65535)
            throw new ArgumentOutOfRangeException(nameof(groupsX));
        PrepareCompute();
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)V(list)[14])(list, groupsX, groupsY, groupsZ);
        ComputeDispatches++;
        MarkActiveComputeUavsDirty();
    }

    public void ClearComputeOutput(GpuComputeBufferHandle buffer)
    {
        var r = Get(buffer.Id);
        if (UseGpuBufferClear && r.IsBuffer && (r.Desc.Flags & 4) != 0 && (r.Size & 3) == 0)
        {
            WriteView raw = new() { Format = 39, Dimension = 1, Elements = checked((uint)(r.Size / 4)), Raw = 1 };
            ClearUav(r, &raw);
            GpuClearBytes += r.Size;
            return;
        }
        var zero = Upload(r.Size, 4);
        NativeMemory.Clear((void*)zero.Map, checked((nuint)r.Size));
        Transition(r, CopyDestination, allowImplicitPromotion: true);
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
        var frame = Current;
        nint list = frame.ActiveCommands;
        Transition(r, 8);
        if (_clearSource == 0) _clearSource = CreateHeap(0, 1, false);
        nuint cpu = CpuStart(_clearSource);
        ((delegate* unmanaged[Stdcall]<nint, nint, nint, WriteView*, nuint, void>)V(_device)[19])(_device, r.Ptr, 0, view, cpu);
        var pages = frame.Pages ??= new();
        ReserveTransientViews(frame, pages, 1);
        int slot = FrameTransientBase(frame) + pages.TransientUsed++;
        ulong offset = (ulong)slot * _viewIncrement;
        ((delegate* unmanaged[Stdcall]<nint, uint, nuint, nuint, int, void>)V(_device)[24])
            (_device, 1, _globalViewHeap.Cpu + (nuint)offset, cpu, 0);
        DescriptorWrites++;
        DescriptorsCopied++;
        EnsureDescriptorHeapsBound(list, pages, needViews: true, needSamplers: false);
        FlushBarriers(commitPromotions: false);
        // The CPU descriptor is consumed by the call. The visible copy belongs to the recording frame.
        uint* zero = stackalloc uint[] { 0, 0, 0, 0 };
        ((delegate* unmanaged[Stdcall]<nint, ulong, nuint, nint, void*, int, void*, void>)V(list)[r.IsBuffer ? 49 : 50])
            (list, _globalViewHeap.Gpu + offset, cpu, r.Ptr, zero, 0, null);
        MarkResourceUavDirty(r);
        _stateEpoch++;
    }

    public GpuIndirectBufferHandle CreateIndirectArgumentsBuffer(int drawCount)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(drawCount);
        return new(Register(Storage(checked(drawCount * 5), 4)));
    }

    internal GpuIndirectBufferHandle CreateIndirectArgumentsBufferWithStride(int drawCount, int byteStride)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(drawCount);
        if (byteStride <= 0 || (byteStride & 3) != 0)
            throw new ArgumentOutOfRangeException(nameof(byteStride), "Indirect command stride must be a positive multiple of 4 bytes.");
        return new(Register(Storage(checked(drawCount * (byteStride / 4)), 4)));
    }

    public void UpdateIndirectArgumentsBuffer(GpuIndirectBufferHandle argsBuffer, ReadOnlySpan<uint> data) =>
        UpdateIndirectArgumentsBufferRange(argsBuffer, 0, data, false);

    public void UpdateIndirectArgumentsBufferRange(GpuIndirectBufferHandle argsBuffer, int commandOffset,
        ReadOnlySpan<uint> data, bool noOverwrite) =>
        Write(Get(argsBuffer.Id), MemoryMarshal.AsBytes(data), (long)commandOffset * 20);

    internal void UpdateIndirectArgumentsBufferBytes(GpuIndirectBufferHandle argsBuffer, long byteOffset, ReadOnlySpan<uint> data) =>
        Write(Get(argsBuffer.Id), MemoryMarshal.AsBytes(data), byteOffset);

    private nint Signature(ref nint cache, int type, int stride)
    {
        if (cache != 0) return cache;
        IndirectArgumentDesc argument = new() { Type = type };
        SignatureDesc desc = new() { Stride = stride, Count = 1, Arguments = &argument };
        Guid iid = new("c36a797c-ec80-4f0a-8985-a7b2475082d1");
        nint sig = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, SignatureDesc*, nint, Guid*, nint*, int>)V(_device)[41])
            (_device, &desc, 0, &iid, &sig), "CreateCommandSignature");
        return cache = sig;
    }

    private nint ConstantDrawSignature(nint rootSignature, int rootParamIndex, int destOffset, int num32BitValues, int byteStride)
    {
        var key = new ConstantDrawSignatureKey(rootSignature, rootParamIndex, destOffset, num32BitValues, byteStride);
        if (_constantDrawSignatures.TryGetValue(key, out nint cached)) return cached;
        IndirectArgumentDesc* arguments = stackalloc IndirectArgumentDesc[2];
        arguments[0] = new IndirectArgumentDesc
        {
            Type = 5, // D3D12_INDIRECT_ARGUMENT_TYPE_CONSTANT
            Param0 = rootParamIndex,
            Param1 = destOffset,
            Param2 = num32BitValues
        };
        arguments[1] = new IndirectArgumentDesc { Type = 1 }; // D3D12_INDIRECT_ARGUMENT_TYPE_DRAW_INDEXED
        SignatureDesc desc = new() { Stride = byteStride, Count = 2, Arguments = arguments };
        Guid iid = new("c36a797c-ec80-4f0a-8985-a7b2475082d1");
        nint sig = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, SignatureDesc*, nint, Guid*, nint*, int>)V(_device)[41])
            (_device, &desc, rootSignature, &iid, &sig), "CreateCommandSignature(Constant+DrawIndexed)");
        try { _constantDrawSignatures.Add(key, sig); }
        catch { Release(sig); throw; }
        return sig;
    }

    private void RetireCommandSignaturesForRoot(nint rootSignature)
    {
        if (_constantDrawSignatures.Count == 0) return;
        _signatureEvictScratch.Clear();
        foreach (var pair in _constantDrawSignatures)
            if (pair.Key.RootSignature == rootSignature) _signatureEvictScratch.Add(pair.Key);
        for (int i = 0; i < _signatureEvictScratch.Count; i++)
        {
            var key = _signatureEvictScratch[i];
            if (_constantDrawSignatures.Remove(key, out nint sig)) Retire(sig);
        }
        _signatureEvictScratch.Clear();
    }

    private void ReleaseConstantDrawSignatures()
    {
        foreach (nint sig in _constantDrawSignatures.Values) Release(sig);
        _constantDrawSignatures.Clear();
        _signatureEvictScratch.Clear();
    }

    internal static void ValidateIndirect(long bytes, int offset, int stride, int count)
    {
        if (offset < 0 || (offset & 3) != 0 || count < 0 || stride <= 0 || (long)stride * count > bytes - offset)
            throw new ArgumentOutOfRangeException(nameof(offset), "Invalid D3D12 indirect range.");
    }

    private void Execute(nint signature, Resource args, int offset, int count, Resource? counter = null, int counterOffset = 0)
    {
        try
        {
            Transition(args, 512, allowImplicitPromotion: true);
            if (counter != null)
            {
                ValidateIndirect(counter.Size, counterOffset, 4, 1);
                Transition(counter, 512, allowImplicitPromotion: true);
            }
            FlushBarriers(commitPromotions: true);
        }
        catch
        {
            DiscardPendingPromotions();
            throw;
        }
        nint list = List;
        ((delegate* unmanaged[Stdcall]<nint, nint, int, nint, long, nint, long, void>)V(list)[59])
            (list, signature, count, args.Ptr, offset, counter?.Ptr ?? 0, counterOffset);
    }

    public void DispatchIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset = 0)
    {
        var args = Get(argsBuffer.Id);
        ValidateIndirect(args.Size, byteOffset, 12, 1);
        try { Transition(args, 512, allowImplicitPromotion: true); }
        catch { DiscardPendingPromotions(); throw; }
        PrepareCompute();
        Execute(Signature(ref _dispatchSignature, 2, 12), args, byteOffset, 1);
        ComputeDispatches++;
        MarkActiveComputeUavsDirty();
    }

    public void DrawIndexedInstancedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset) =>
        DrawIndirect(Get(argsBuffer.Id), byteOffset, 1, null, 0, isSingleDraw: true);

    public void MultiDrawIndexedIndirect(GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount) =>
        DrawIndirect(Get(argsBuffer.Id), byteOffset, drawCount, null, 0, isSingleDraw: false);

    public void MultiDrawIndexedIndirectCount(GpuIndirectBufferHandle argsBuffer, int byteOffset,
        GpuComputeBufferHandle counter, int counterOffset, int maxDrawCount) =>
        DrawIndirect(Get(argsBuffer.Id), byteOffset, maxDrawCount, Get(counter.Id), counterOffset, isSingleDraw: false);

    internal void MultiDrawIndexedIndirectWithRootConstants(
        GpuIndirectBufferHandle argsBuffer, int byteOffset, int drawCount,
        int num32BitConstants, int destOffsetIn32BitValues = 0, int byteStride = 0) =>
        DrawIndirectWithRootConstants(Get(argsBuffer.Id), byteOffset, drawCount, null, 0,
            num32BitConstants, destOffsetIn32BitValues, byteStride);

    internal void MultiDrawIndexedIndirectCountWithRootConstants(
        GpuIndirectBufferHandle argsBuffer, int byteOffset,
        GpuComputeBufferHandle counter, int counterOffset, int maxDrawCount,
        int num32BitConstants, int destOffsetIn32BitValues = 0, int byteStride = 0) =>
        DrawIndirectWithRootConstants(Get(argsBuffer.Id), byteOffset, maxDrawCount, Get(counter.Id), counterOffset,
            num32BitConstants, destOffsetIn32BitValues, byteStride);

    private void DrawIndirect(Resource args, int offset, int count, Resource? counter, int counterOffset, bool isSingleDraw)
    {
        ValidateIndirect(args.Size, offset, 20, count);
        if (counter != null) ValidateIndirect(counter.Size, counterOffset, 4, 1);
        if (count == 0) return;
        try
        {
            Transition(args, 512, allowImplicitPromotion: true);
            if (counter != null) Transition(counter, 512, allowImplicitPromotion: true);
        }
        catch { DiscardPendingPromotions(); throw; }
        PrepareDraw(true);
        Execute(Signature(ref _drawSignature, 1, 20), args, offset, count, counter, counterOffset);
        if (counter != null) MultiDrawIndirectCountCalls++;
        else if (isSingleDraw) SingleIndirectDrawCalls++;
        else MultiDrawIndirectCalls++;
        IndirectCommandsExecuted += count;
        if (_hasActiveGraphicsUavs) MarkActiveGraphicsUavsDirty();
    }

    private void DrawIndirectWithRootConstants(
        Resource args, int offset, int count, Resource? counter, int counterOffset,
        int num32BitConstants, int destOffsetIn32BitValues, int byteStride)
    {
        var layout = CurrentGraphics().Layout;
        if (layout.PushConstantRootIndex < 0)
            throw new InvalidOperationException("The bound graphics pipeline has no root constant parameter for indirect constant arguments.");
        if (num32BitConstants <= 0 || destOffsetIn32BitValues < 0 ||
            destOffsetIn32BitValues > layout.PushConstantDwords - num32BitConstants)
            throw new ArgumentOutOfRangeException(nameof(num32BitConstants), "Indirect root constant range exceeds the pipeline's root constant size.");
        int minStride = checked(num32BitConstants * 4 + 20);
        int stride = byteStride == 0 ? minStride : byteStride;
        if (stride < minStride || (stride & 3) != 0)
            throw new ArgumentOutOfRangeException(nameof(byteStride), $"Indirect stride {stride} must be 4-byte aligned and at least {minStride} bytes.");
        ValidateIndirect(args.Size, offset, stride, count);
        if (counter != null) ValidateIndirect(counter.Size, counterOffset, 4, 1);
        if (count == 0) return;
        try
        {
            Transition(args, 512, allowImplicitPromotion: true);
            if (counter != null) Transition(counter, 512, allowImplicitPromotion: true);
        }
        catch { DiscardPendingPromotions(); throw; }
        PrepareDraw(true);
        nint cmdSig = ConstantDrawSignature(layout.Signature, layout.PushConstantRootIndex, destOffsetIn32BitValues, num32BitConstants, stride);
        Execute(cmdSig, args, offset, count, counter, counterOffset);
        if (_recording?.Pages is { } pages) pages.HasBoundGraphicsPush = false;
        if (counter != null) MultiDrawIndirectCountCalls++;
        else MultiDrawIndirectCalls++;
        IndirectCommandsExecuted += count;
        if (_hasActiveGraphicsUavs) MarkActiveGraphicsUavsDirty();
    }

    public void CopyStructureCount(GpuAppendBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
        CopyCounter(Get(source.Id), Get(destination.Id), destinationByteOffset);
    public void CopyStructureCount(GpuComputeBufferHandle source, GpuIndirectBufferHandle destination, int destinationByteOffset = 0) =>
        CopyCounter(Get(source.Id), Get(destination.Id), destinationByteOffset);

    private void CopyCounter(Resource source, Resource destination, int offset)
    {
        ValidateIndirect(destination.Size, offset, 4, 1);
        if (source.Counter == 0) throw new InvalidOperationException("UAV has no structure counter.");
        try
        {
            IssueBarrier(source.Counter, source.CounterSubmission == _submitted ? 8 : 0, CopySource);
            Transition(destination, CopyDestination, allowImplicitPromotion: true);
            CopyBuffer(destination.Ptr, offset, source.Counter, 0, sizeof(uint));
            IssueBarrier(source.Counter, CopySource, 8);
            source.CounterSubmission = _submitted;
            source.CounterUavDirty = false;
        }
        catch
        {
            DiscardPendingPromotions();
            throw;
        }
    }

    public void DrawAppendPoints(GpuAppendBufferHandle appendBuffer)
    {
        if (!_appendPointsArgs.IsValid)
            _appendPointsArgs = CreateIndirectArgumentsBuffer(1);
        UpdateIndirectArgumentsBuffer(_appendPointsArgs, [0, 1, 0, 0]);
        CopyStructureCount(appendBuffer, _appendPointsArgs);
        SetTopology(PreviewPrimitiveTopology.PointList);
        PrepareDraw(false);
        Execute(Signature(ref _pointsSignature, 0, 16), Get(_appendPointsArgs.Id), 0, 1);
        if (_hasActiveGraphicsUavs) MarkActiveGraphicsUavsDirty();
    }
}
