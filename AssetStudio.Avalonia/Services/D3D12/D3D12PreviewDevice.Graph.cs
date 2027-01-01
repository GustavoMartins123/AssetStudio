using System;
using Access = AssetStudio.Avalonia.Services.Scene3DRenderGraphAccess;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    internal static int StateForAccess(Access intent, bool buffer, PreviewBufferKind kind, int flags)
    {
        const Access exclusive = Access.CopySource | Access.CopyDestination | Access.IndirectArgs |
            Access.ColorAttachment | Access.DepthAttachment | Access.VertexInput;
        return (intent & exclusive) switch
        {
            Access.CopySource => CopySource,
            Access.CopyDestination => CopyDestination,
            Access.IndirectArgs when buffer => 0x200,
            Access.VertexInput when buffer => kind is PreviewBufferKind.Index or PreviewBufferKind.Index16 ? 2 : 1,
            Access.ColorAttachment when !buffer && (flags & 1) != 0 => 4,
            Access.DepthAttachment when !buffer && (flags & 2) != 0 => 16,
            Access.None when intent.IsWrite() && (flags & 4) != 0 => 8,
            Access.None when intent.IsWrite() && !buffer && (flags & 2) != 0 => 16,
            Access.None when intent.IsWrite() && !buffer && (flags & 1) != 0 => 4,
            Access.None when intent == Access.Read => buffer && kind == PreviewBufferKind.Constant ? 1 : 0xc0,
            _ => throw new InvalidOperationException($"Unsupported D3D12 graph access {intent} for resource flags {flags}.")
        };
    }

    public void SubmitPipelineBarriers(ReadOnlySpan<GpuBarrierTransition> transitions)
    {
        foreach (ref readonly var transition in transitions)
        {
            var r = Get(transition.PhysicalResourceId);
            if (r.IsBuffer != transition.IsBuffer) throw new InvalidOperationException("D3D12 graph resource kind mismatch.");
            int state = StateForAccess(transition.Intent, r.IsBuffer, r.Kind, r.Desc.Flags);
            if (r.IsBuffer || transition.MipLevel < 0)
            {
                Transition(r, state);
                continue;
            }
            int count = r.Desc.Dimension == 4 ? 1 : r.Desc.DepthOrArray;
            for (int slice = 0; slice < count; slice++)
            {
                int index = Subresource(r, slice, transition.MipLevel);
                Transition(r, state, index);
                if (state == 16 && r.Desc.Format is 19 or 44) Transition(r, state, index + count * r.Desc.Mips);
            }
        }
        FlushBarriers(commitPromotions: false);
    }

    public void MarkIndirectArgumentsWritten(GpuIndirectBufferHandle argsBuffer, int commandCount)
    {
        var r = Get(argsBuffer.Id);
        ValidateIndirect(r.Size, 0, 20, commandCount);
        if (commandCount > 0) Transition(r, 0x200);
    }

    internal void MarkIndirectArgumentsWrittenBytes(GpuIndirectBufferHandle argsBuffer, int byteSize)
    {
        var r = Get(argsBuffer.Id);
        if (byteSize < 0 || (byteSize & 3) != 0 || byteSize > r.Size)
            throw new ArgumentOutOfRangeException(nameof(byteSize), "Invalid D3D12 indirect argument byte range.");
        if (byteSize > 0) Transition(r, 0x200);
    }

    public bool AcquireSharedTexture(GpuTextureHandle handle, uint timeoutMs = 100) =>
        throw new NotSupportedException("D3D12 readback has no external keyed mutex.");
    public void ReleaseSharedTexture(GpuTextureHandle handle) =>
        throw new NotSupportedException("D3D12 readback has no external keyed mutex.");
    public void PrepareSharedTextureForPresent(GpuTextureHandle handle) =>
        throw new NotSupportedException("D3D12 readback cannot publish a shared texture.");
    public void CompleteSharedTexturePresent(GpuTextureHandle handle) =>
        throw new NotSupportedException("D3D12 readback has no external semaphore.");
    public void FlushSharedTextureForFenceConsumer(GpuTextureHandle handle) =>
        throw new NotSupportedException("D3D12 readback has no external fence consumer.");
}
