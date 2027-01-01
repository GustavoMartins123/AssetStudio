using System;
using System.Runtime.InteropServices;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    // The API model belongs to the device generation, never to an individual pass.
    private bool _enhancedBarriersEnabled;
    internal bool EnhancedBarriersEnabled => _enhancedBarriersEnabled;
    internal long EnhancedBarrierCount { get; private set; }
    internal long EnhancedBarrierGroups { get; private set; }

    internal static bool SelectEnhancedBarriers(string? setting, bool? supported, bool isSoftware = false) =>
        D3D12OptimizationPolicy.SelectEnhancedBarriers(setting, supported, isSoftware);

    private void ApplyEnhancedBarriersPolicy(bool enabled)
    {
        ReleaseEnhancedLists();
        _enhancedBarriersEnabled = enabled;
    }

    internal void ConfigureEnhancedBarriers(bool? enabled = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_recording != null || _submitted != 0 || _resources.Count != 0 || _lost)
            throw new InvalidOperationException("Cannot change the barrier model of an active D3D12 generation.");
        bool use;
        if (enabled.HasValue)
        {
            use = SelectEnhancedBarriers(enabled.Value ? "1" : "0", Hardware.EnhancedBarriers, IsSoftware);
            OptimizationPolicy = D3D12OptimizationPolicy.WithUpdatedDecision(
                OptimizationPolicy,
                new D3D12OptimizationDecision(
                    "EnhancedBarriers",
                    D3D12OptimizationPolicy.EnvEnhancedBarriers,
                    use ? D3D12OptimizationStatus.ForcedOn : D3D12OptimizationStatus.ForcedOff,
                    use,
                    use ? "Configured programmatically for Enhanced Barriers." : "Configured programmatically for legacy resource barriers."));
        }
        else
        {
            use = OptimizationPolicy.GetDecision("EnhancedBarriers").Active;
        }
        ApplyEnhancedBarriersPolicy(use);
    }

    private nint EnhancedList()
    {
        if (!_enhancedBarriersEnabled) throw new InvalidOperationException("Enhanced Barriers were not enabled.");
        var frame = Current;
        if (frame.ActiveEnhancedCommands != 0) return frame.ActiveEnhancedCommands;
        nint commands = frame.ActiveCommands;
        Guid iid = new("dd171223-8b61-4769-90e3-160ccde4e2c1");
        nint result = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, Guid*, nint*, int>)V(commands)[0])(commands, &iid, &result);
        Check(hr, "QueryInterface(ID3D12GraphicsCommandList7)");
        if (result == 0) throw new InvalidOperationException("Missing ID3D12GraphicsCommandList7 interface.");
        frame.ActiveEnhancedCommands = result;
        if (frame.ContinuationCursor == 0)
        {
            frame.Commands7 = result;
        }
        else
        {
            int idx = frame.ContinuationCursor - 1;
            frame.ContinuationLists[idx] = (frame.ContinuationLists[idx].Commands, result);
        }
        return result;
    }

    private void ReleaseEnhancedLists()
    {
        for (int f = 0; f < _frames.Length; f++)
        {
            var frame = _frames[f];
            if (frame == null) continue;
            Release(frame.Commands7);
            frame.Commands7 = 0;
            for (int i = 0; i < frame.ContinuationLists.Count; i++)
            {
                if (frame.ContinuationLists[i].Commands7 != 0)
                {
                    Release(frame.ContinuationLists[i].Commands7);
                    frame.ContinuationLists[i] = (frame.ContinuationLists[i].Commands, 0);
                }
            }
            frame.ActiveEnhancedCommands = 0;
        }
        _enhancedBarriersEnabled = false;
    }

    [Flags]
    internal enum EnhancedSync : uint
    {
        None = 0, All = 1, IndexInput = 4, VertexShading = 8, PixelShading = 0x10,
        DepthStencil = 0x20, RenderTarget = 0x40, Copy = 0x200, Resolve = 0x400,
        ExecuteIndirect = 0x800, AllShading = 0x1000, NonPixelShading = 0x2000, ClearUav = 0x8000
    }

    internal enum EnhancedAccess : uint
    {
        Common = 0, VertexBuffer = 1, ConstantBuffer = 2, IndexBuffer = 4, RenderTarget = 8, UnorderedAccess = 0x10,
        DepthWrite = 0x20, DepthRead = 0x40, ShaderResource = 0x80, IndirectArgument = 0x200,
        CopyDestination = 0x400, CopySource = 0x800, ResolveDestination = 0x1000, ResolveSource = 0x2000,
        NoAccess = 0x80000000
    }

    internal enum EnhancedLayout
    {
        Undefined = -1, Common = 0, RenderTarget = 2, UnorderedAccess = 3, DepthWrite = 4, DepthRead = 5,
        ShaderResource = 6, CopySource = 7, CopyDestination = 8, ResolveSource = 9, ResolveDestination = 10
    }

    internal readonly record struct EnhancedUsage(EnhancedSync Sync, EnhancedAccess Access, EnhancedLayout Layout);

    // Resolve existing graph/device intents to the public D3D12 sync, access and layout domains.
    // Buffers have no layout. Their access scope starts afresh at ExecuteCommandLists boundaries.
    internal static EnhancedUsage EnhancedState(int state, bool isBuffer, PreviewBufferKind kind = default)
    {
        EnhancedUsage usage = state switch
        {
            0 when isBuffer => new EnhancedUsage(EnhancedSync.None, EnhancedAccess.NoAccess, EnhancedLayout.Undefined),
            0 => new(EnhancedSync.All, EnhancedAccess.Common, EnhancedLayout.Common),
            1 when isBuffer && kind == PreviewBufferKind.Vertex =>
                new(EnhancedSync.VertexShading, EnhancedAccess.VertexBuffer, EnhancedLayout.Undefined),
            1 when isBuffer && kind == PreviewBufferKind.Constant =>
                new(EnhancedSync.AllShading, EnhancedAccess.ConstantBuffer, EnhancedLayout.Undefined),
            2 when isBuffer && kind is PreviewBufferKind.Index or PreviewBufferKind.Index16 =>
                new(EnhancedSync.IndexInput, EnhancedAccess.IndexBuffer, EnhancedLayout.Undefined),
            4 when !isBuffer => new(EnhancedSync.RenderTarget, EnhancedAccess.RenderTarget, EnhancedLayout.RenderTarget),
            8 => new(EnhancedSync.AllShading | EnhancedSync.ClearUav, EnhancedAccess.UnorderedAccess, EnhancedLayout.UnorderedAccess),
            16 when !isBuffer => new(EnhancedSync.DepthStencil, EnhancedAccess.DepthWrite, EnhancedLayout.DepthWrite),
            32 when !isBuffer => new(EnhancedSync.DepthStencil, EnhancedAccess.DepthRead, EnhancedLayout.DepthRead),
            0x40 => new(EnhancedSync.NonPixelShading, EnhancedAccess.ShaderResource, EnhancedLayout.ShaderResource),
            0x80 => new(EnhancedSync.PixelShading, EnhancedAccess.ShaderResource, EnhancedLayout.ShaderResource),
            0xc0 => new(EnhancedSync.AllShading, EnhancedAccess.ShaderResource, EnhancedLayout.ShaderResource),
            0x200 when isBuffer => new(EnhancedSync.ExecuteIndirect, EnhancedAccess.IndirectArgument, EnhancedLayout.Undefined),
            CopyDestination => new(EnhancedSync.Copy, EnhancedAccess.CopyDestination, EnhancedLayout.CopyDestination),
            CopySource => new(EnhancedSync.Copy, EnhancedAccess.CopySource, EnhancedLayout.CopySource),
            0x1000 when !isBuffer => new(EnhancedSync.Resolve, EnhancedAccess.ResolveDestination, EnhancedLayout.ResolveDestination),
            0x2000 when !isBuffer => new(EnhancedSync.Resolve, EnhancedAccess.ResolveSource, EnhancedLayout.ResolveSource),
            _ => throw new NotSupportedException($"Unsupported D3D12 DIRECT state 0x{state:X} for {(isBuffer ? kind.ToString() : "texture")}.")
        };
        return isBuffer ? usage with { Layout = EnhancedLayout.Undefined } : usage;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnhancedScope
    {
        internal EnhancedSync SyncBefore, SyncAfter;
        internal EnhancedAccess AccessBefore, AccessAfter;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnhancedBuffer
    {
        internal EnhancedScope Scope;
        internal nint Resource;
        internal ulong Offset, Size;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnhancedTexture
    {
        internal EnhancedScope Scope;
        internal EnhancedLayout LayoutBefore, LayoutAfter;
        internal nint Resource;
        internal uint IndexOrFirstMip, MipCount, ArraySlice, SliceCount, Plane, PlaneCount;
        internal uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EnhancedGroup
    {
        internal uint Type, Count;
        internal void* Barriers;
    }

    internal static (int Scope, int Buffer, int Texture, int Group) EnhancedAbi() =>
        (sizeof(EnhancedScope), sizeof(EnhancedBuffer), sizeof(EnhancedTexture), sizeof(EnhancedGroup));

    private static EnhancedScope Scope(EnhancedUsage before, EnhancedUsage after) => new()
    {
        SyncBefore = before.Sync, SyncAfter = after.Sync, AccessBefore = before.Access, AccessAfter = after.Access
    };

    private static EnhancedTexture TextureTransition(nint ptr, EnhancedUsage before, EnhancedUsage after, int index) => new()
    {
        Scope = Scope(before, after), LayoutBefore = before.Layout, LayoutAfter = after.Layout, Resource = ptr,
        // A zero mip count selects the flat subresource index, including array slice and plane.
        IndexOrFirstMip = index < 0 ? uint.MaxValue : (uint)index
    };

    private void EmitEnhanced(uint type, void* barriers, int count)
    {
        if (type == 2)
        {
            var span = new ReadOnlySpan<EnhancedBuffer>(barriers, count);
            for (int i = 0; i < span.Length; i++) QueueEnhancedBuffer(span[i]);
            return;
        }
        if (type == 1)
        {
            var span = new ReadOnlySpan<EnhancedTexture>(barriers, count);
            for (int i = 0; i < span.Length; i++) QueueEnhancedTexture(span[i]);
            return;
        }
        var group = new EnhancedGroup { Type = type, Count = checked((uint)count), Barriers = barriers };
        nint commands = EnhancedList();
        ((delegate* unmanaged[Stdcall]<nint, uint, EnhancedGroup*, void>)V(commands)[80])(commands, 1, &group);
        EnhancedBarrierCount += count;
        EnhancedBarrierGroups++;
    }

    private void IssueEnhancedBarrier(nint ptr, int before, int after, int subresource, bool isBuffer,
        PreviewBufferKind kind = default)
    {
        if (ptr == 0 || subresource < -1 || isBuffer && subresource != -1)
            throw new ArgumentException("Invalid D3D12 barrier resource or subresource.");
        var source = EnhancedState(before, isBuffer, kind);
        var target = EnhancedState(after, isBuffer, kind);
        if (isBuffer)
        {
            QueueEnhancedBuffer(new EnhancedBuffer { Scope = Scope(source, target), Resource = ptr, Size = ulong.MaxValue });
        }
        else
        {
            QueueEnhancedTexture(TextureTransition(ptr, source, target, subresource));
        }
    }

    private void TransitionEnhancedSubresources(Resource resource, int state)
    {
        int[] states = resource.Substates ?? throw new InvalidOperationException("No tracked D3D12 subresources.");
        bool[] subDirty = resource.SubUavDirty ?? throw new InvalidOperationException("No tracked D3D12 subresource UAV states.");
        var target = EnhancedState(state, false);
        bool changed = false;
        for (int i = 0; i < states.Length; i++)
        {
            int current = states[i];
            int effective = MergeReadSrvState(current, state);
            if (current == effective && (effective != 8 || !subDirty[i]))
            {
                if (effective == 8) UavBarriersSkipped++;
                continue;
            }
            var effectiveTarget = effective == state ? target : EnhancedState(effective, false);
            QueueEnhancedTexture(TextureTransition(resource.Ptr, EnhancedState(current, false), effectiveTarget, i));
            states[i] = effective;
            subDirty[i] = false;
            changed = true;
        }
        if (changed) _stateEpoch++;
    }

    private void ActivateEnhancedPlacement(nint ptr, bool isBuffer, int targetState = 0)
    {
        // Placement ranges only return to FreeRanges after the previous submission's fence.
        // No access from an overlapping owner can remain in flight. Buffers have no layout
        // or compression metadata. A texture must discard the previous occupant's metadata.
        if (isBuffer) return;
        var inactive = new EnhancedUsage(EnhancedSync.None, EnhancedAccess.NoAccess, EnhancedLayout.Undefined);
        var barrier = TextureTransition(ptr, inactive, EnhancedState(targetState, false), -1);
        barrier.Flags = 1; // D3D12_TEXTURE_BARRIER_FLAG_DISCARD
        QueueEnhancedTexture(barrier);
    }
}
