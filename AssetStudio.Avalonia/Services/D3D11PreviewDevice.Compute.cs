using System;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    public void BindComputePipeline(GpuComputePipelineHandle pipeline)
    {
        if (!_computePipelines.TryGet(pipeline.Id, out var resource))
        {
            throw new InvalidOperationException("Invalid compute pipeline handle.");
        }
        _computeRegisters = resource.Bindings;
        nint shader = resource.Shader;
        if (shader != _boundCompute)
        {
            SetShaderRaw(shader, ShaderPreviewProgramKind.Compute);
            _boundCompute = shader;
        }
    }

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            SetComputeOutputRaw(0, 0, -1, slot);
            return;
        }
        var res = GetComputeBuffer(buffer);
        SetComputeOutputRaw(res.UnorderedView, res.Buffer, -1, slot);
    }

    public void SetComputeOutput(int slot, GpuTextureHandle texture)
    {
        if (!texture.IsValid)
        {
            SetComputeOutputRaw(0, 0, -1, slot);
            return;
        }
        var tex = GetTexture(texture);
        SetComputeOutputRaw(tex.UnorderedView, tex.Image, tex.Desc.MipLevels <= 1 ? 0 : -1, slot);
    }

    public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel)
    {
        if (!texture.IsValid)
        {
            SetComputeOutputRaw(0, 0, -1, slot);
            return;
        }
        var tex = GetTexture(texture);
        SetComputeOutputRaw(GetPerMipUnorderedView(tex, mipLevel), tex.Image, mipLevel, slot);
    }

    public void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer)
    {
        if (!argsBuffer.IsValid)
        {
            SetComputeOutputRaw(0, 0, -1, slot);
            return;
        }
        var res = GetIndirectBuffer(argsBuffer);
        SetComputeOutputRaw(res.UnorderedView, res.Buffer, -1, slot);
    }

    public void Dispatch(uint groupsX, uint groupsY, uint groupsZ)
    {
        EnsureComputeSrvsCompatible();
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, uint, void>)Slot(_context, 41))(_context, groupsX, groupsY, groupsZ);
        _hasUnflushedCommands = true;
    }

    private void SetComputeOutputRaw(nint view, nint resource, int mipLevel, int slot)
    {
        if (!TranslateSlot(ShaderPreviewProgramKind.Compute, 'u', ref slot)) return;
        int maxSlots = _context1 != 0 ? CsUavSlots : 8;
        if ((uint)slot >= (uint)maxSlots)
        {
            throw new ArgumentOutOfRangeException(
                nameof(slot),
                slot,
                $"Direct3D 11 compute UAV slot {slot} is outside the supported range [0, {maxSlots - 1}].");
        }
        if (_boundCsUavs[slot] == view)
        {
            return;
        }
        _boundCsUavs[slot] = view;
        _boundCsUavResources[slot] = view != 0 ? resource : 0;
        _boundCsUavMips[slot] = view != 0 ? mipLevel : -1;
        if (view != 0)
        {
            _boundCsUavMask |= 1UL << slot;
        }
        else
        {
            _boundCsUavMask &= ~(1UL << slot);
        }
        if (view != 0)
        {
            // Binding a UAV causes D3D11 to unbind only SRVs overlapping the same resource/subresource.
            ClearConflictingSrvs(resource, mipLevel, alsoUnbindRuntime: false);
        }
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
            _context, (uint)slot, 1, &view, null);
    }
}
