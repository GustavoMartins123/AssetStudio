using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice : IAsyncComputePlanDevice
{
    private const EnhancedSync ComputeOnlyEnhancedSync = (EnhancedSync)0x80; // D3D12_BARRIER_SYNC_COMPUTE_SHADING

    private sealed class ComputeFrame
    {
        internal nint Allocator, Commands, Commands7;
        internal ulong Fence;
        internal int TransientUsed;
    }

    private nint _computeQueue, _computeFence;
    private EventWaitHandle? _computeCompleted;
    private ComputeFrame?[] _computeFrames = [];
    private int _computeCursor;
    private ulong _computeSubmitted;
    private ulong _directWaitedComputeFence;
    private ulong _computeWaitedDirectFence;
    private ulong _computeLastUavWriteFence;
    private ulong _lastBindlessComputeFence;
    private bool _computeUnsignaled;

    private readonly List<(Resource Resource, int Mip, bool IsUav, bool HasCounter)> _asyncComputeBindingsScratch = [];
    private readonly List<Resource> _asyncComputeReferencedScratch = [];
    private readonly DescriptorPages _computeSamplerPages = new();

    internal bool AsyncComputeEnabled { get; private set; }
    internal long AsyncComputeSubmissions { get; private set; }
    internal long AsyncComputeDispatches { get; private set; }
    internal long CrossQueueFenceWaits { get; private set; }
    internal ulong LastComputeSubmission => _computeSubmitted;

    public PreviewComputeQueueTopology QueryComputeQueueTopology() => new(
        GraphicsQueueFamilyIndex: 0u,
        DedicatedComputeQueueFamilyIndex: AsyncComputeEnabled ? 2u : null,
        HasAsyncComputeQueueOnDevice: AsyncComputeEnabled,
        TotalQueueFamilies: 3u,
        ComputeCapableQueueCount: AsyncComputeEnabled ? 2u : 1u);

    public void SubmitComputePlan(PreviewAsyncComputeSubmissionPlan plan)
    {
        ArgumentNullException.ThrowIfNull(plan);
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        if (plan.UsesAsyncComputeQueue && !AsyncComputeEnabled)
            throw new NotSupportedException("Dedicated D3D12 async compute queue is disabled.");
        SyncCopyQueueToDirect();
        if (_recording != null) Submit();
        if (plan.UsesAsyncComputeQueue && _computeSubmitted > _directWaitedComputeFence)
            QueueDirectWaitForCompute();
    }

    private void CreateAsyncComputeQueue()
    {
        if (!AsyncComputeEnabled) return;
        int* desc = stackalloc int[] { 2, 0, 0, 0 }; // D3D12_COMMAND_LIST_TYPE_COMPUTE = 2
        Guid queueId = new("0ec870a6-5d7e-4c22-8cfc-5baae07616ed");
        Guid fenceId = new("0a753dcf-c4d8-4b91-adf6-be5a60d95a76");
        nint queue = 0, fence = 0;
        Check(((delegate* unmanaged[Stdcall]<nint, int*, Guid*, nint*, int>)V(_device)[8])
            (_device, desc, &queueId, &queue), "CreateCommandQueue(COMPUTE)");
        _computeQueue = queue;
        Check(((delegate* unmanaged[Stdcall]<nint, ulong, int, Guid*, nint*, int>)V(_device)[36])
            (_device, 0, 0, &fenceId, &fence), "CreateFence(COMPUTE)");
        _computeFence = fence;
        _computeCompleted = new EventWaitHandle(false, EventResetMode.AutoReset);
        _computeFrames = new ComputeFrame?[_frames.Length];
        Name(queue, "AssetStudio ASYNC COMPUTE");
    }

    private ulong ComputeCompletedValue()
    {
        if (_computeFence == 0) return 0;
        ulong value = ((delegate* unmanaged[Stdcall]<nint, ulong>)V(_computeFence)[8])(_computeFence);
        if (value == ulong.MaxValue)
        {
            var error = new COMException("D3D12 device removed during COMPUTE fence completion.",
                ((delegate* unmanaged[Stdcall]<nint, int>)V(_device)[37])(_device));
            InvalidateQueue(error);
            throw error;
        }
        return value;
    }

    private void WaitComputeFenceOnCpu(ulong value, D3D12CpuWaitReason reason = D3D12CpuWaitReason.Unspecified)
    {
        if (value == 0 || _computeFence == 0) return;
        ulong completedBefore = ComputeCompletedValue();
        if (completedBefore >= value) return;
        long start = Stopwatch.GetTimestamp();
        Check(((delegate* unmanaged[Stdcall]<nint, ulong, nint, int>)V(_computeFence)[9])
            (_computeFence, value, _computeCompleted!.SafeWaitHandle.DangerousGetHandle()), "COMPUTE.SetEventOnCompletion");
        _computeCompleted.WaitOne();
        ulong completedAfter;
        try
        {
            completedAfter = ComputeCompletedValue();
        }
        catch
        {
            double failedElapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            RecordCpuWaitEvent(D3D12CpuWaitQueue.Compute, reason, value, completedBefore, completedBefore, failedElapsedMs, start, deviceRemoved: true);
            if (ActiveProfiler != null) ActiveProfiler.WaitMilliseconds += failedElapsedMs;
            throw;
        }
        double elapsedMs = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        RecordCpuWaitEvent(D3D12CpuWaitQueue.Compute, reason, value, completedBefore, completedAfter, elapsedMs, start, deviceRemoved: false);
        if (ActiveProfiler != null) ActiveProfiler.WaitMilliseconds += elapsedMs;
        if (completedAfter < value)
            throw new InvalidOperationException("D3D12 COMPUTE fence completion was not observed.");
    }

    private void QueueDirectWaitForCompute()
    {
        if (_computeQueue == 0 || _computeSubmitted <= _directWaitedComputeFence) return;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_queue)[15])
            (_queue, _computeFence, _computeSubmitted), "DIRECT.Wait(COMPUTE)");
        _directWaitedComputeFence = _computeSubmitted;
        CrossQueueFenceWaits++;
    }

    private void QueueComputeWaitForDirect()
    {
        if (_computeQueue == 0 || _submitted <= _computeWaitedDirectFence) return;
        Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_computeQueue)[15])
            (_computeQueue, _fence, _submitted), "COMPUTE.Wait(DIRECT)");
        _computeWaitedDirectFence = _submitted;
        CrossQueueFenceWaits++;
    }

    private ComputeFrame BeginComputeRecording()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        var frame = _computeFrames[_computeCursor] ??= new ComputeFrame();
        WaitComputeFenceOnCpu(frame.Fence, D3D12CpuWaitReason.ComputeSlotReuse);
        try
        {
            if (frame.Commands == 0)
            {
                Guid allocatorId = new("6102dee4-af59-4b09-b999-b44d73f09b24");
                Guid listId = new("5b160d0f-ac1b-4185-8ba8-b3ae42a5a455");
                nint allocator = 0, commands = 0;
                Check(((delegate* unmanaged[Stdcall]<nint, int, Guid*, nint*, int>)V(_device)[9])
                    (_device, 2, &allocatorId, &allocator), "CreateCommandAllocator(COMPUTE)");
                frame.Allocator = allocator;
                Check(((delegate* unmanaged[Stdcall]<nint, uint, int, nint, nint, Guid*, nint*, int>)V(_device)[12])
                    (_device, 0, 2, allocator, 0, &listId, &commands), "CreateCommandList(COMPUTE)");
                frame.Commands = commands;
                Name(commands, $"AssetStudio COMPUTE {_computeCursor}");
                if (EnhancedBarriersEnabled)
                {
                    Guid list7Id = new("dd171223-8b61-4769-90e3-160ccde4e2c1");
                    nint commands7 = 0;
                    Check(((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(commands)[0])
                        (commands, &list7Id, &commands7), "QueryInterface(COMPUTE ID3D12GraphicsCommandList7)");
                    frame.Commands7 = commands7;
                }
            }
            else
            {
                Check(((delegate* unmanaged[Stdcall]<nint, int>)V(frame.Allocator)[8])(frame.Allocator), "ComputeAllocator.Reset");
                Check(((delegate* unmanaged[Stdcall]<nint, nint, nint, int>)V(frame.Commands)[10])
                    (frame.Commands, frame.Allocator, 0), "ComputeCommandList.Reset");
            }
            frame.TransientUsed = 0;
            return frame;
        }
        catch (Exception error)
        {
            InvalidateQueue(error);
            throw;
        }
    }

    private void EmitComputeQueueLegacyBarrier(nint cmdList, nint resourcePtr, int before, int after, int subresource = -1)
    {
        if (before == after && before != 8) return;
        Barrier barrier = before == after
            ? new Barrier { Type = 2, Resource = resourcePtr }
            : new Barrier { Type = 0, Resource = resourcePtr, Subresource = subresource, Before = before, After = after };
        ((delegate* unmanaged[Stdcall]<nint, uint, Barrier*, void>)V(cmdList)[26])(cmdList, 1u, &barrier);
        LegacyBarrierCount++;
        LegacyBarrierGroups++;
    }

    private void EmitComputeQueueEnhancedTextureBarrier(
        nint cmdList7,
        nint resourcePtr,
        EnhancedSync syncBefore,
        EnhancedSync syncAfter,
        EnhancedAccess accessBefore,
        EnhancedAccess accessAfter,
        EnhancedLayout layoutBefore,
        EnhancedLayout layoutAfter,
        int subresource = -1)
    {
        var tex = new EnhancedTexture
        {
            Scope = new EnhancedScope
            {
                SyncBefore = syncBefore,
                SyncAfter = syncAfter,
                AccessBefore = accessBefore,
                AccessAfter = accessAfter
            },
            LayoutBefore = layoutBefore,
            LayoutAfter = layoutAfter,
            Resource = resourcePtr,
            IndexOrFirstMip = subresource < 0 ? uint.MaxValue : checked((uint)subresource)
        };
        var group = new EnhancedGroup { Type = 1u, Count = 1u, Barriers = &tex };
        ((delegate* unmanaged[Stdcall]<nint, uint, EnhancedGroup*, void>)V(cmdList7)[80])(cmdList7, 1u, &group);
        EnhancedBarrierCount++;
        EnhancedBarrierGroups++;
    }

    private static bool HasNonCommonTextureState(Resource resource)
    {
        if (resource.State != 0) return true;
        if (resource.Substates is { } subs)
        {
            for (int i = 0; i < subs.Length; i++)
                if (subs[i] != 0) return true;
        }
        return false;
    }

    private void WaitResourceComputeCompleteIfPending(Resource resource)
    {
        if (_disposed || _lost || _computeQueue == 0 || resource.ComputeFence == 0) return;
        if (resource.ComputeFence > ComputeCompletedValue())
            WaitComputeFenceOnCpu(resource.ComputeFence, D3D12CpuWaitReason.ResourceDestroyComputeDrain);
        resource.ComputeFence = 0;
    }

    private void EmitComputeQueueEnhancedGlobalUavBarrier(nint cmdList7)
    {
        var global = new EnhancedScope
        {
            SyncBefore = ComputeOnlyEnhancedSync,
            SyncAfter = ComputeOnlyEnhancedSync,
            AccessBefore = EnhancedAccess.UnorderedAccess,
            AccessAfter = EnhancedAccess.ShaderResource | EnhancedAccess.UnorderedAccess
        };
        var group = new EnhancedGroup { Type = 0u, Count = 1u, Barriers = &global };
        ((delegate* unmanaged[Stdcall]<nint, uint, EnhancedGroup*, void>)V(cmdList7)[80])(cmdList7, 1u, &group);
        EnhancedBarrierCount++;
        EnhancedBarrierGroups++;
    }

    private void EmitComputeQueueLegacyGlobalUavBarrier(nint cmdList)
    {
        Barrier barrier = new() { Type = 2, Resource = 0 };
        ((delegate* unmanaged[Stdcall]<nint, uint, Barrier*, void>)V(cmdList)[26])(cmdList, 1u, &barrier);
        LegacyBarrierCount++;
        LegacyBarrierGroups++;
    }

    private void TrackAsyncComputeResource(Resource resource)
    {
        if (!_asyncComputeReferencedScratch.Contains(resource))
            _asyncComputeReferencedScratch.Add(resource);
    }

    private void AddUniqueAsyncComputeBinding(Resource resource, int mip, bool isUav, bool hasCounter)
    {
        if (resource.IsBuffer)
        {
            for (int i = 0; i < _asyncComputeBindingsScratch.Count; i++)
            {
                var existing = _asyncComputeBindingsScratch[i];
                if (!ReferenceEquals(existing.Resource, resource)) continue;
                if (isUav != existing.IsUav || hasCounter != existing.HasCounter)
                    _asyncComputeBindingsScratch[i] = (resource, -1, existing.IsUav || isUav, existing.HasCounter || hasCounter);
                return;
            }
            _asyncComputeBindingsScratch.Add((resource, -1, isUav, hasCounter));
            return;
        }

        if (mip < 0)
        {
            bool mergedUav = isUav;
            bool mergedCounter = hasCounter;
            for (int i = _asyncComputeBindingsScratch.Count - 1; i >= 0; i--)
            {
                var existing = _asyncComputeBindingsScratch[i];
                if (!ReferenceEquals(existing.Resource, resource)) continue;
                mergedUav |= existing.IsUav;
                mergedCounter |= existing.HasCounter;
                _asyncComputeBindingsScratch.RemoveAt(i);
            }
            _asyncComputeBindingsScratch.Add((resource, -1, mergedUav, mergedCounter));
            return;
        }

        for (int i = 0; i < _asyncComputeBindingsScratch.Count; i++)
        {
            var existing = _asyncComputeBindingsScratch[i];
            if (!ReferenceEquals(existing.Resource, resource)) continue;
            if (existing.Mip < 0)
            {
                if (isUav != existing.IsUav || hasCounter != existing.HasCounter)
                    _asyncComputeBindingsScratch[i] = (resource, -1, existing.IsUav || isUav, existing.HasCounter || hasCounter);
                return;
            }
            if (existing.Mip == mip)
            {
                if (isUav != existing.IsUav || hasCounter != existing.HasCounter)
                    _asyncComputeBindingsScratch[i] = (resource, mip, existing.IsUav || isUav, existing.HasCounter || hasCounter);
                return;
            }
        }
        _asyncComputeBindingsScratch.Add((resource, mip, isUav, hasCounter));
    }

    private void ValidateAsyncComputeDescriptor(in BindingRange range, in Binding binding, Resource? resource)
    {
        if (range.Kind == RangeKind.Cbv)
        {
            if (resource != null)
            {
                if (!resource.IsBuffer || resource.Kind != PreviewBufferKind.Constant)
                    throw new InvalidDataException("A non-constant buffer was assigned to a CBV.");
                _ = ValidateConstantRange(resource.Size, binding.Offset,
                    binding.Size == 0 ? checked((int)resource.Size) : binding.Size);
            }
            return;
        }
        var read = new ReadView { Components = 5768 };
        WriteView write = default;
        if (range.Dimension is Dxbc.DxbcResourceDimension.RawBuffer or Dxbc.DxbcResourceDimension.StructuredBuffer or Dxbc.DxbcResourceDimension.Buffer)
        {
            PopulateBufferView(range, resource, ref read, ref write);
            if ((range.Counter || binding.Counter) && resource != null && write.Stride == 0)
                throw new InvalidDataException("A UAV counter needs a structured buffer.");
        }
        else
        {
            PopulateTextureViewNoTransition(range, resource, binding.Mip, ref read, ref write);
        }
    }

    public void DispatchAsync(uint groupsX, uint groupsY, uint groupsZ)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        if (!AsyncComputeEnabled || _computeQueue == 0)
            throw new NotSupportedException("Direct3D 12 dedicated async compute queue is unavailable or disabled.");
        if (groupsX > 65535 || groupsY > 65535 || groupsZ > 65535)
            throw new ArgumentOutOfRangeException(nameof(groupsX));
        if (groupsX == 0 || groupsY == 0 || groupsZ == 0) return;

        var program = CurrentCompute();
        var layout = program.Layout;

        _asyncComputeBindingsScratch.Clear();
        _asyncComputeReferencedScratch.Clear();

        // Validate all descriptors and prepare any DIRECT-owned resources BEFORE opening the COMPUTE command list.
        bool needDirectSubmit = _recording != null;
        Frame? cbPadSourceFrame = null;
        int rootCbvCount = layout.RootCbvs.Length;
        int rootSrvCount = layout.RootSrvs.Length;
        int tableCount = layout.Tables.Length;

        ulong* rootCbvAddresses = stackalloc ulong[Math.Max(1, rootCbvCount)];
        for (int c = 0; c < rootCbvCount; c++)
        {
            var rootCbv = layout.RootCbvs[c];
            var binding = GetBinding(rootCbv.Stage, RangeKind.Cbv, rootCbv.Slot);
            if (binding.Id == 0)
            {
                rootCbvAddresses[c] = EnsureNullConstantBuffer();
                continue;
            }
            var resource = Get(binding.Id);
            if (!resource.IsBuffer || resource.Kind != PreviewBufferKind.Constant)
                throw new InvalidDataException("A non-constant buffer was assigned to a CBV.");
            if (resource.ArenaFrame != null)
            {
                EnsureArenaResourceValidForCurrentFrame(resource);
                needDirectSubmit = true;
            }
            uint alignedSize = ValidateConstantRange(resource.Size, binding.Offset,
                binding.Size == 0 ? checked((int)resource.Size) : binding.Size);
            TrackAsyncComputeResource(resource);
            if (rootCbv.ConstantByteSize > alignedSize)
            {
                cbPadSourceFrame = Current;
                rootCbvAddresses[c] = CopyPaddedRootCbv(cbPadSourceFrame, resource, in binding, Align(rootCbv.ConstantByteSize, 256));
                needDirectSubmit = true;
            }
            else
            {
                rootCbvAddresses[c] = resource.Address + (ulong)binding.Offset;
            }
        }

        ulong* rootSrvAddresses = stackalloc ulong[Math.Max(1, rootSrvCount)];
        for (int s = 0; s < rootSrvCount; s++)
        {
            var rootSrv = layout.RootSrvs[s];
            var binding = GetBinding(rootSrv.Stage, RangeKind.Srv, rootSrv.Slot);
            if (binding.Id == 0)
            {
                rootSrvAddresses[s] = EnsureNullConstantBuffer();
                continue;
            }
            ValidateReadAccess(layout, binding);
            var resource = Get(binding.Id);
            if (!resource.IsBuffer)
                throw new InvalidDataException("Expected a buffer view for root shader resource binding.");
            if (resource.ArenaFrame != null)
            {
                EnsureArenaResourceValidForCurrentFrame(resource);
                needDirectSubmit = true;
            }
            if (rootSrv.Stride > 0 && resource.Size % rootSrv.Stride != 0)
                throw new InvalidDataException($"Buffer size {resource.Size} is not a multiple of stride {rootSrv.Stride}.");
            TrackAsyncComputeResource(resource);
            rootSrvAddresses[s] = resource.Address;
        }

        bool writesAnyUav = false;
        for (int t = 0; t < tableCount; t++)
        {
            var table = layout.Tables[t];
            if (table.Samplers) continue;
            for (int r = 0; r < table.Ranges.Length; r++)
            {
                var range = table.Ranges[r];
                for (int e = 0; e < range.Count; e++)
                {
                    var binding = ResolveEffectiveBinding(range, range.Slot + e);
                    if (range.Kind == RangeKind.Srv && binding.Id != 0)
                        ValidateReadAccess(layout, binding);
                    Resource? resource = binding.Id == 0 ? null : Get(binding.Id);
                    ValidateAsyncComputeDescriptor(in range, in binding, resource);
                    if (resource == null)
                    {
                        if (range.Kind == RangeKind.Cbv) _ = EnsureNullConstantBuffer();
                        continue;
                    }
                    TrackAsyncComputeResource(resource);
                    if (range.Kind == RangeKind.Cbv)
                    {
                        if (resource.ArenaFrame != null)
                        {
                            EnsureArenaResourceValidForCurrentFrame(resource);
                            needDirectSubmit = true;
                        }
                        continue;
                    }
                    bool hasCounter = range.Counter || binding.Counter;
                    if (hasCounter && resource.Counter == 0)
                    {
                        EnsureCounter(resource);
                        needDirectSubmit = true;
                    }
                    if (!resource.IsBuffer && HasNonCommonTextureState(resource))
                    {
                        _ = Current;
                        Transition(resource, 0);
                        needDirectSubmit = true;
                    }
                    bool isUav = range.Kind == RangeKind.Uav;
                    if (isUav) writesAnyUav = true;
                    AddUniqueAsyncComputeBinding(resource, binding.Mip, isUav, hasCounter);
                }
            }
        }

        if (layout.UsesResourceDescriptorHeap && TransitionBindlessResourcesToCommonForAsyncCompute())
            needDirectSubmit = true;

        bool needViews = layout.Views > 0 || layout.UsesResourceDescriptorHeap;
        bool needSamplers = layout.Samplers > 0 || layout.UsesSamplerDescriptorHeap;
        if (needViews) EnsureGlobalViewHeap(Math.Max(4096, layout.Views));
        if (needSamplers)
        {
            EnsureGlobalSamplerHeap(Math.Max(64, layout.Samplers));
            if (layout.Samplers > 0)
                PrepareSamplerTables(_computeSamplerPages, layout);
        }

        if (needDirectSubmit)
        {
            _ = Current;
            Submit();
        }

        SyncCopyQueueToCompute();
        if (_submitted > _computeWaitedDirectFence)
            QueueComputeWaitForDirect();

        var computeFrame = BeginComputeRecording();
        nint cmdList = computeFrame.Commands;
        nint cmdList7 = computeFrame.Commands7;

        try
        {
            if (layout.Views > 0)
                ReserveComputeTransientViews(computeFrame, layout.Views);

            if (needViews || needSamplers)
            {
                nint* heaps = stackalloc nint[2];
                int heapCount = 0;
                if (_globalViewHeap.Pointer != 0) heaps[heapCount++] = _globalViewHeap.Pointer;
                if (_globalSamplerHeap.Pointer != 0) heaps[heapCount++] = _globalSamplerHeap.Pointer;
                if (heapCount > 0)
                {
                    ((delegate* unmanaged[Stdcall]<nint, int, nint*, void>)V(cmdList)[28])(cmdList, heapCount, heaps);
                    DescriptorHeapSwitches++;
                }
            }

            // Synchronize any prior in-flight COMPUTE UAV write before subsequent COMPUTE UAV/SRV access.
            if (_computeLastUavWriteFence != 0 && _computeLastUavWriteFence > ComputeCompletedValue())
            {
                if (EnhancedBarriersEnabled)
                    EmitComputeQueueEnhancedGlobalUavBarrier(cmdList7);
                else
                    EmitComputeQueueLegacyGlobalUavBarrier(cmdList);
            }

            // Emit strictly legal COMPUTE-queue transitions before Dispatch.
            for (int i = 0; i < _asyncComputeBindingsScratch.Count; i++)
            {
                var (resource, mip, isUav, hasCounter) = _asyncComputeBindingsScratch[i];
                if (resource.IsBuffer)
                {
                    if (resource.Map != 0) continue;
                    if (!EnhancedBarriersEnabled)
                    {
                        EmitComputeQueueLegacyBarrier(cmdList, resource.Ptr, 0, isUav ? 8 : 0x40);
                        if (isUav && hasCounter && resource.Counter != 0)
                            EmitComputeQueueLegacyBarrier(cmdList, resource.Counter, 0, 8);
                    }
                    continue;
                }

                int slices = resource.Desc.Dimension == 4 ? 1 : resource.Texture.ArraySize;
                if (EnhancedBarriersEnabled)
                {
                    var dstAccess = isUav ? EnhancedAccess.UnorderedAccess : EnhancedAccess.ShaderResource;
                    var dstLayout = isUav ? EnhancedLayout.UnorderedAccess : EnhancedLayout.ShaderResource;
                    if (mip < 0)
                    {
                        EmitComputeQueueEnhancedTextureBarrier(cmdList7, resource.Ptr,
                            EnhancedSync.None, ComputeOnlyEnhancedSync,
                            EnhancedAccess.NoAccess, dstAccess,
                            EnhancedLayout.Common, dstLayout, subresource: -1);
                    }
                    else
                    {
                        for (int slice = 0; slice < slices; slice++)
                        {
                            EmitComputeQueueEnhancedTextureBarrier(cmdList7, resource.Ptr,
                                EnhancedSync.None, ComputeOnlyEnhancedSync,
                                EnhancedAccess.NoAccess, dstAccess,
                                EnhancedLayout.Common, dstLayout, checked(slice * resource.Texture.MipLevels + mip));
                        }
                    }
                }
                else
                {
                    int targetState = isUav ? 8 : 0x40;
                    if (mip < 0)
                    {
                        EmitComputeQueueLegacyBarrier(cmdList, resource.Ptr, 0, targetState);
                    }
                    else
                    {
                        for (int slice = 0; slice < slices; slice++)
                        {
                            EmitComputeQueueLegacyBarrier(cmdList, resource.Ptr, 0, targetState,
                                checked(slice * resource.Texture.MipLevels + mip));
                        }
                    }
                }
            }

            ulong* tableHandles = stackalloc ulong[Math.Max(1, tableCount)];
            for (int t = 0; t < tableCount; t++)
            {
                var table = layout.Tables[t];
                if (table.Samplers)
                {
                    tableHandles[t] = _samplerTables[t];
                    continue;
                }
                int baseSlot = ComputeFrameTransientBase(_computeCursor) + computeFrame.TransientUsed;
                ulong offset = (ulong)baseSlot * _viewIncrement;
                tableHandles[t] = _globalViewHeap.Gpu + offset;
                nuint cpu = _globalViewHeap.Cpu + (nuint)offset;
                for (int r = 0; r < table.Ranges.Length; r++)
                {
                    var range = table.Ranges[r];
                    for (int e = 0; e < range.Count; e++)
                    {
                        var binding = ResolveEffectiveBinding(range, range.Slot + e);
                        Resource? resource = binding.Id == 0 ? null : Get(binding.Id);
                        WriteAsyncComputeDescriptor(range, binding, resource, cpu);
                        cpu += _viewIncrement;
                    }
                }
                computeFrame.TransientUsed += table.TotalSlots;
                DescriptorWrites += table.TotalSlots;
                DescriptorsCreated += table.TotalSlots;
            }

            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(cmdList)[29])(cmdList, layout.Signature);
            RootChanges++;
            ((delegate* unmanaged[Stdcall]<nint, nint, void>)V(cmdList)[25])(cmdList, program.State.Pointer);
            PsoCalls++;

            if (layout.PushConstantRootIndex >= 0)
            {
                fixed (uint* data = _pushConstantData)
                {
                    ((delegate* unmanaged[Stdcall]<nint, int, int, void*, int, void>)V(cmdList)[35])
                        (cmdList, layout.PushConstantRootIndex, layout.PushConstantDwords, data, 0);
                }
                RootConstantCalls++;
            }

            for (int c = 0; c < rootCbvCount; c++)
            {
                ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(cmdList)[37])
                    (cmdList, layout.RootCbvs[c].RootIndex, rootCbvAddresses[c]);
                RootCbvCalls++;
            }

            for (int s = 0; s < rootSrvCount; s++)
            {
                ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(cmdList)[39])
                    (cmdList, layout.RootSrvs[s].RootIndex, rootSrvAddresses[s]);
            }

            for (int t = 0; t < tableCount; t++)
            {
                ((delegate* unmanaged[Stdcall]<nint, int, ulong, void>)V(cmdList)[31])
                    (cmdList, layout.Tables[t].RootIndex, tableHandles[t]);
                TablesBound++;
            }

            ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)V(cmdList)[14])
                (cmdList, groupsX, groupsY, groupsZ);
            ComputeDispatches++;
            AsyncComputeDispatches++;

            // Release textures back to COMMON so DIRECT can legally acquire them after GPU fence wait.
            for (int i = 0; i < _asyncComputeBindingsScratch.Count; i++)
            {
                var (resource, mip, isUav, hasCounter) = _asyncComputeBindingsScratch[i];
                if (resource.IsBuffer)
                {
                    resource.State = 0;
                    resource.StateSubmission = ulong.MaxValue;
                    resource.UavDirty = false;
                    if (hasCounter && resource.Counter != 0)
                    {
                        resource.CounterSubmission = ulong.MaxValue;
                        resource.CounterUavDirty = false;
                    }
                    continue;
                }
                int slices = resource.Desc.Dimension == 4 ? 1 : resource.Texture.ArraySize;
                if (EnhancedBarriersEnabled)
                {
                    var srcAccess = isUav ? EnhancedAccess.UnorderedAccess : EnhancedAccess.ShaderResource;
                    var srcLayout = isUav ? EnhancedLayout.UnorderedAccess : EnhancedLayout.ShaderResource;
                    if (mip < 0)
                    {
                        EmitComputeQueueEnhancedTextureBarrier(cmdList7, resource.Ptr,
                            ComputeOnlyEnhancedSync, EnhancedSync.None,
                            srcAccess, EnhancedAccess.NoAccess,
                            srcLayout, EnhancedLayout.Common, subresource: -1);
                    }
                    else
                    {
                        for (int slice = 0; slice < slices; slice++)
                        {
                            EmitComputeQueueEnhancedTextureBarrier(cmdList7, resource.Ptr,
                                ComputeOnlyEnhancedSync, EnhancedSync.None,
                                srcAccess, EnhancedAccess.NoAccess,
                                srcLayout, EnhancedLayout.Common, checked(slice * resource.Texture.MipLevels + mip));
                        }
                    }
                }
                else
                {
                    int srcState = isUav ? 8 : 0x40;
                    if (mip < 0)
                        EmitComputeQueueLegacyBarrier(cmdList, resource.Ptr, srcState, 0);
                    else
                        for (int slice = 0; slice < slices; slice++)
                            EmitComputeQueueLegacyBarrier(cmdList, resource.Ptr, srcState, 0,
                                checked(slice * resource.Texture.MipLevels + mip));
                }
                resource.State = 0;
                if (resource.Substates != null) Array.Fill(resource.Substates, 0);
                resource.UavDirty = false;
                if (resource.SubUavDirty != null) Array.Fill(resource.SubUavDirty, false);
            }
            if (_asyncComputeBindingsScratch.Count > 0)
                _stateEpoch++;

            Check(((delegate* unmanaged[Stdcall]<nint, int>)V(cmdList)[9])(cmdList), "ComputeCommandList.Close");
            ((delegate* unmanaged[Stdcall]<nint, int, nint*, void>)V(_computeQueue)[10])(_computeQueue, 1, &cmdList);
            _computeUnsignaled = true;
            ulong next = checked(_computeSubmitted + 1);
            Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_computeQueue)[14])
                (_computeQueue, _computeFence, next), "COMPUTE.Signal");
            _computeUnsignaled = false;
            _computeSubmitted = computeFrame.Fence = next;
            if (writesAnyUav) _computeLastUavWriteFence = next;
            if (layout.UsesResourceDescriptorHeap) _lastBindlessComputeFence = next;
            for (int i = 0; i < _asyncComputeReferencedScratch.Count; i++)
            {
                var referenced = _asyncComputeReferencedScratch[i];
                referenced.ComputeFence = next;
                if (referenced.ArenaFrame is { } arenaFrame && next > arenaFrame.ComputeFence)
                    arenaFrame.ComputeFence = next;
            }
            if (cbPadSourceFrame != null && next > cbPadSourceFrame.ComputeFence)
                cbPadSourceFrame.ComputeFence = next;
            AsyncComputeSubmissions++;
            _computeCursor = (_computeCursor + 1) % _computeFrames.Length;
        }
        catch (Exception error)
        {
            InvalidateQueue(error);
            throw;
        }
        finally
        {
            _asyncComputeBindingsScratch.Clear();
            _asyncComputeReferencedScratch.Clear();
        }
    }

    private void WriteAsyncComputeDescriptor(in BindingRange range, in Binding binding, Resource? resource, nuint cpu)
    {
        if (range.Kind == RangeKind.Cbv)
        {
            ConstantView cbv;
            if (resource != null)
            {
                if (!resource.IsBuffer || resource.Kind != PreviewBufferKind.Constant)
                    throw new InvalidDataException("A non-constant buffer was assigned to a CBV.");
                cbv.Size = ValidateConstantRange(resource.Size, binding.Offset,
                    binding.Size == 0 ? checked((int)resource.Size) : binding.Size);
                cbv.Address = resource.Address + (uint)binding.Offset;
            }
            else
            {
                cbv = new ConstantView { Address = EnsureNullConstantBuffer(), Size = 65536u };
            }
            ((delegate* unmanaged[Stdcall]<nint, ConstantView*, nuint, void>)V(_device)[17])(_device, &cbv, cpu);
            return;
        }
        bool uav = range.Kind == RangeKind.Uav;
        var read = new ReadView { Components = 5768 };
        WriteView write = default;
        bool counter = range.Counter || binding.Counter;
        if (range.Dimension is Dxbc.DxbcResourceDimension.RawBuffer or Dxbc.DxbcResourceDimension.StructuredBuffer or Dxbc.DxbcResourceDimension.Buffer)
        {
            PopulateBufferView(range, resource, ref read, ref write);
        }
        else
        {
            PopulateTextureViewNoTransition(range, resource, binding.Mip, ref read, ref write);
        }
        if (uav)
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, WriteView*, nuint, void>)V(_device)[19])
                (_device, resource?.Ptr ?? 0, counter ? resource?.Counter ?? 0 : 0, &write, cpu);
        else
            ((delegate* unmanaged[Stdcall]<nint, nint, ReadView*, nuint, void>)V(_device)[18])
                (_device, resource?.Ptr ?? 0, &read, cpu);
    }

    private static void PopulateTextureViewNoTransition(in BindingRange range, Resource? resource, int mip, ref ReadView read, ref WriteView write)
    {
        if (resource is { IsBuffer: true }) throw new InvalidDataException("Expected a texture view.");
        bool uav = range.Kind == RangeKind.Uav;
        int dim = range.Dimension switch
        {
            Dxbc.DxbcResourceDimension.Texture2D => 4,
            Dxbc.DxbcResourceDimension.Texture2DArray => 5,
            Dxbc.DxbcResourceDimension.Texture2DMultisample => 6,
            Dxbc.DxbcResourceDimension.Texture2DMultisampleArray => 7,
            Dxbc.DxbcResourceDimension.Texture3D => 8,
            Dxbc.DxbcResourceDimension.TextureCube when !uav => 9,
            Dxbc.DxbcResourceDimension.TextureCubeArray when !uav => 10,
            _ => throw new NotSupportedException($"Unsupported {range.Kind} dimension {range.Dimension}.")
        };
        var texture = resource?.Texture ?? default;
        if (resource != null)
        {
            if (mip >= texture.MipLevels || (texture.SampleCount > 1) != (dim is 6 or 7) ||
                (texture.Dimension == ShaderPreviewTextureDimension.Texture3D) != (dim == 8) ||
                dim is 9 or 10 && (texture.ArraySize < 6 || texture.ArraySize % 6 != 0))
                throw new InvalidDataException($"Incompatible {range.Dimension} at {range.Stage} register {range.Register}, mip {mip}.");
            if (uav && (texture.Usage & PreviewTextureUsage.UnorderedAccess) == 0)
                throw new InvalidDataException("Texture was not created for UAV access.");
        }
        read.Format = write.Format = resource?.Format ?? (range.Return is Dxbc.DxbcReturnType.UInt or Dxbc.DxbcReturnType.SInt
            ? ElementFormat(range.Return) : 28);
        read.Dimension = write.Dimension = dim;
        int level = Math.Max(0, mip);
        write.Mip = level;
        if (dim is not (6 or 7))
        {
            read.Mip = level;
            read.Levels = mip < 0 && resource != null ? texture.MipLevels : 1;
        }
        if (dim == 5) write.SliceCount = read.SliceCount = Math.Max(1, texture.ArraySize);
        if (dim == 7) read.MultisampleSliceCount = Math.Max(1, texture.ArraySize);
        if (dim == 8) write.SliceCount = Math.Max(1, texture.Depth >> level);
        if (dim == 10) read.SliceCount = Math.Max(1, texture.ArraySize / 6);
    }

    public void WaitForCompute()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_lost) throw Invalidated();
        if (!AsyncComputeEnabled || _computeQueue == 0)
            throw new NotSupportedException("Direct3D 12 dedicated async compute queue is unavailable or disabled.");
        // GPU-to-GPU queue synchronization without stalling the CPU.
        QueueDirectWaitForCompute();
    }

    private void SyncAsyncComputeToDirectBeforeExecute()
    {
        if (_computeQueue != 0 && _computeSubmitted > _directWaitedComputeFence)
            QueueDirectWaitForCompute();
    }

    private void DrainAsyncComputeQueue()
    {
        if (_computeQueue == 0) return;
        try
        {
            if (_computeUnsignaled)
            {
                ulong next = checked(_computeSubmitted + 1);
                Check(((delegate* unmanaged[Stdcall]<nint, nint, ulong, int>)V(_computeQueue)[14])
                    (_computeQueue, _computeFence, next), "Drain unconfirmed COMPUTE submission");
                _computeSubmitted = next;
                _computeUnsignaled = false;
            }
            WaitComputeFenceOnCpu(_computeSubmitted, D3D12CpuWaitReason.ComputeQueueDrain);
        }
        catch (COMException ex) when (_device != 0 && ((delegate* unmanaged[Stdcall]<nint, int>)V(_device)[37])(_device) is int removedReason && removedReason < 0)
        {
            RecordRemoval(ex, removedReason);
            _lost = true;
        }
    }

    private void DisposeAsyncComputeQueue()
    {
        DestroyPages(_computeSamplerPages);
        for (int i = 0; i < _computeFrames.Length; i++)
        {
            var frame = _computeFrames[i];
            if (frame == null) continue;
            Release(frame.Commands7);
            Release(frame.Commands);
            Release(frame.Allocator);
        }
        _computeFrames = [];
        Release(_computeQueue);
        Release(_computeFence);
        _computeQueue = 0;
        _computeFence = 0;
        _computeCompleted?.Dispose();
        _computeCompleted = null;
    }
}
