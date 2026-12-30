using System;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        if (!TranslateSlot(stage, 'b', ref slot)) return;
        nint ptr = GetBuffer(buffer).Buffer;
        int stageIndex = (int)stage;
        if ((uint)stageIndex < StageCount && (uint)slot < ConstantBufferSlots)
        {
            int cacheIndex = stageIndex * ConstantBufferSlots + slot;
            ref var cached = ref _boundCbs[cacheIndex];
            if (cached.Buffer == ptr && cached.FirstConstant == 0u && cached.NumConstants == 0u)
            {
                return;
            }
            cached = new BoundCbSlot(ptr, 0u, 0u);
        }
        Bind(ptr, slot, stage switch
        {
            ShaderPreviewProgramKind.Vertex => 7,
            ShaderPreviewProgramKind.Geometry => 22,
            ShaderPreviewProgramKind.Pixel => 16,
            ShaderPreviewProgramKind.Compute => 71,
            ShaderPreviewProgramKind.Hull => 62,
            ShaderPreviewProgramKind.Domain => 66,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        });
        _shadowStats.SetConstantBufferCalls++;
    }

    public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        if (byteOffset < 0 || byteSize < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Constant buffer range offset and size must be non-negative.");
        }
        if (!Capabilities.SupportsConstantBufferRange || _context1 == 0)
        {
            if (byteOffset == 0)
            {
                SetConstantBuffer(stage, slot, buffer);
                return;
            }
            throw new NotSupportedException("This Direct3D 11 device does not support constant buffer offsetting.");
        }
        if ((byteOffset & 255) != 0)
        {
            throw new ArgumentException($"Direct3D 11.1 constant buffer offset ({byteOffset}) must be 256-byte aligned.", nameof(byteOffset));
        }
        if (!TranslateSlot(stage, 'b', ref slot)) return;

        var resource = GetBuffer(buffer);
        if (byteOffset >= resource.ByteWidth)
        {
            throw new ArgumentOutOfRangeException(nameof(byteOffset),
                $"Constant buffer offset ({byteOffset}) exceeds buffer size ({resource.ByteWidth}).");
        }
        int effectiveBytes = byteSize > 0 ? Math.Min(byteSize, resource.ByteWidth - byteOffset) : resource.ByteWidth - byteOffset;
        uint firstConstant = checked((uint)(byteOffset >> 4));
        uint numConstants = Math.Clamp(checked((uint)(((effectiveBytes + 255) & ~255) >> 4)), 16u, 4096u);

        int stageIndex = (int)stage;
        if ((uint)stageIndex < StageCount && (uint)slot < ConstantBufferSlots)
        {
            int cacheIndex = stageIndex * ConstantBufferSlots + slot;
            ref var cached = ref _boundCbs[cacheIndex];
            if (cached.Buffer == resource.Buffer && cached.FirstConstant == firstConstant && cached.NumConstants == numConstants)
            {
                return;
            }
            cached = new BoundCbSlot(resource.Buffer, firstConstant, numConstants);
        }

        int method = stage switch
        {
            ShaderPreviewProgramKind.Vertex => 119,
            ShaderPreviewProgramKind.Hull => 120,
            ShaderPreviewProgramKind.Domain => 121,
            ShaderPreviewProgramKind.Geometry => 122,
            ShaderPreviewProgramKind.Pixel => 123,
            ShaderPreviewProgramKind.Compute => 124,
            _ => throw new ArgumentOutOfRangeException(nameof(stage))
        };
        nint ptr = resource.Buffer;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, uint*, void>)Slot(_context1, method))(
            _context1, checked((uint)slot), 1, &ptr, &firstConstant, &numConstants);
        _shadowStats.SetConstantBufferRangeCalls++;
    }

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture)
    {
        if (!texture.IsValid)
        {
            SetShaderResourceRaw(stage, slot, view: 0, resource: 0, mipLevel: -1, D3D11SrvKind.None, supportsSampleCmp: false);
            return;
        }
        var tex = GetTexture(texture);
        SetShaderResourceRaw(stage, slot, tex.ShaderView, tex.Image, tex.Desc.MipLevels <= 1 ? 0 : -1, tex.SrvKind, tex.SupportsSampleCmp);
    }

    public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel)
    {
        if (!texture.IsValid)
        {
            SetShaderResourceRaw(stage, slot, view: 0, resource: 0, mipLevel: -1, D3D11SrvKind.None, supportsSampleCmp: false);
            return;
        }
        var tex = GetTexture(texture);
        D3D11SrvKind kind = tex.Desc.MipLevels == 1 && mipLevel == 0 ? tex.SrvKind : D3D11SrvKind.Texture2D;
        SetShaderResourceRaw(stage, slot, GetPerMipShaderView(tex, mipLevel), tex.Image, mipLevel, kind, tex.SupportsSampleCmp);
    }

    public void SetTextures(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuTextureHandle> textures)
    {
        if (textures.IsEmpty)
        {
            return;
        }
        if (textures.Length == 1)
        {
            SetTexture(stage, startSlot, textures[0]);
            return;
        }
        if (Registers(stage) != null || startSlot < 0 || textures.Length > ShaderResourceSlots)
        {
            for (int i = 0; i < textures.Length; i++)
            {
                SetTexture(stage, startSlot + i, textures[i]);
            }
            return;
        }

        int stageIndex = (int)stage;
        bool canCache = (uint)stageIndex < StageCount && startSlot + textures.Length <= ShaderResourceSlots;
        nint* views = stackalloc nint[textures.Length];
        nint* resources = stackalloc nint[textures.Length];
        int* mips = stackalloc int[textures.Length];
        D3D11SrvKind* kinds = stackalloc D3D11SrvKind[textures.Length];
        bool* sampleCmps = stackalloc bool[textures.Length];
        bool changed = !canCache;
        bool boundAny = false;
        int baseCacheIdx = stageIndex * ShaderResourceSlots + startSlot;
        for (int i = 0; i < textures.Length; i++)
        {
            nint view = 0;
            nint res = 0;
            int mip = -1;
            D3D11SrvKind kind = D3D11SrvKind.None;
            bool supportsSampleCmp = false;
            if (textures[i].IsValid)
            {
                var tex = GetTexture(textures[i]);
                view = tex.ShaderView;
                res = tex.Image;
                mip = tex.Desc.MipLevels <= 1 ? 0 : -1;
                kind = tex.SrvKind;
                supportsSampleCmp = tex.SupportsSampleCmp;
                if (view != 0)
                {
                    boundAny = true;
                }
            }
            views[i] = view;
            resources[i] = res;
            mips[i] = mip;
            kinds[i] = kind;
            sampleCmps[i] = supportsSampleCmp;
            if (canCache && _boundSrvs[baseCacheIdx + i].View != view)
            {
                changed = true;
            }
        }
        if (!changed)
        {
            if (_boundCsUavMask != 0 || _hasBoundTargets || _hasBoundOmAppendUav)
            {
                for (int i = 0; i < textures.Length; i++)
                {
                    if (_boundCsUavMask == 0 && !_hasBoundTargets && !_hasBoundOmAppendUav)
                    {
                        break;
                    }
                    if (views[i] != 0)
                    {
                        UnbindConflictingWriteOutputsForSrv(resources[i], mips[i]);
                    }
                }
            }
            return;
        }
        if (canCache)
        {
            UInt128 stageMask = _boundSrvStageMask[stageIndex];
            for (int i = 0; i < textures.Length; i++)
            {
                nint view = views[i];
                int idx = baseCacheIdx + i;
                bool slotChanged = _boundSrvs[idx].View != view;
                if (view != 0 && (slotChanged || _boundCsUavMask != 0 || _hasBoundTargets || _hasBoundOmAppendUav))
                {
                    UnbindConflictingWriteOutputsForSrv(resources[i], mips[i]);
                }
                _boundSrvs[idx] = view != 0 ? new BoundSrvSlot(view, resources[i], mips[i], kinds[i], sampleCmps[i]) : default;
                UInt128 bit = UInt128.One << (startSlot + i);
                if (view != 0)
                {
                    stageMask |= bit;
                }
                else
                {
                    stageMask &= ~bit;
                }
            }
            _boundSrvStageMask[stageIndex] = stageMask;
            if (boundAny)
            {
                MarkSrvValidationDirty(stage);
            }
        }
        else
        {
            for (int i = 0; i < textures.Length; i++)
            {
                if (views[i] != 0)
                {
                    UnbindConflictingWriteOutputsForSrv(resources[i], mips[i]);
                }
            }
        }
        int method = GetShaderResourceMethodSlot(stage);
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(_context, method))(
            _context, checked((uint)startSlot), checked((uint)textures.Length), views);
        _shadowStats.SetShaderResourceCalls++;
    }

    private static int GetSamplerMethodSlot(ShaderPreviewProgramKind stage) => stage switch
    {
        ShaderPreviewProgramKind.Vertex => 26,
        ShaderPreviewProgramKind.Geometry => 32,
        ShaderPreviewProgramKind.Pixel => 10,
        ShaderPreviewProgramKind.Compute => 70,
        ShaderPreviewProgramKind.Hull => 61,
        ShaderPreviewProgramKind.Domain => 65,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler)
    {
        if (Registers(stage) is { } registers)
        {
            if (registers.Samplers.TryGetValue((stage, slot), out var mapped))
                foreach (int target in mapped)
                    SetSamplerRegister(stage, target, sampler);
            return;
        }
        SetSamplerRegister(stage, slot, sampler);
    }

    private void SetSamplerRegister(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler)
    {
        nint handle = 0;
        if (sampler.IsValid && !_samplers.TryGet(sampler.Id, out handle))
        {
            throw new InvalidOperationException("Invalid sampler handle.");
        }
        int stageIndex = (int)stage;
        if ((uint)stageIndex < StageCount && (uint)slot < SamplerSlots)
        {
            int cacheIndex = stageIndex * SamplerSlots + slot;
            if (_boundSamplers[cacheIndex] == handle)
            {
                return;
            }
            _boundSamplers[cacheIndex] = handle;
        }
        Bind(handle, slot, GetSamplerMethodSlot(stage));
        _shadowStats.SetSamplerCalls++;
    }

    public void SetSamplers(ShaderPreviewProgramKind stage, int startSlot, ReadOnlySpan<GpuSamplerHandle> samplers)
    {
        if (samplers.IsEmpty)
        {
            return;
        }
        if (samplers.Length == 1)
        {
            SetSampler(stage, startSlot, samplers[0]);
            return;
        }
        if (Registers(stage) != null || startSlot < 0 || samplers.Length > SamplerSlots)
        {
            for (int i = 0; i < samplers.Length; i++)
            {
                SetSampler(stage, startSlot + i, samplers[i]);
            }
            return;
        }

        int stageIndex = (int)stage;
        bool canCache = (uint)stageIndex < StageCount && startSlot + samplers.Length <= SamplerSlots;
        nint* handles = stackalloc nint[samplers.Length];
        int firstChanged = samplers.Length;
        int lastChanged = -1;
        int baseCacheIdx = stageIndex * SamplerSlots + startSlot;
        for (int i = 0; i < samplers.Length; i++)
        {
            nint handle = 0;
            if (samplers[i].IsValid)
            {
                if (!_samplers.TryGet(samplers[i].Id, out handle))
                {
                    throw new InvalidOperationException("Invalid sampler handle.");
                }
            }
            handles[i] = handle;
            if (!canCache || _boundSamplers[baseCacheIdx + i] != handle)
            {
                if (firstChanged == samplers.Length)
                {
                    firstChanged = i;
                }
                lastChanged = i;
            }
        }
        if (lastChanged < 0)
        {
            return;
        }
        if (canCache)
        {
            for (int i = firstChanged; i <= lastChanged; i++)
            {
                _boundSamplers[baseCacheIdx + i] = handles[i];
            }
        }
        int bindStart = startSlot + firstChanged;
        int bindCount = lastChanged - firstChanged + 1;
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(_context, GetSamplerMethodSlot(stage)))(
            _context, checked((uint)bindStart), checked((uint)bindCount), handles + firstChanged);
        _shadowStats.SetSamplerCalls++;
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            SetShaderResourceRaw(stage, slot, 0, 0, -1, D3D11SrvKind.None, supportsSampleCmp: false);
            return;
        }
        var res = GetBuffer(buffer);
        SetShaderResourceRaw(stage, slot, res.ShaderView, res.Buffer, -1, D3D11SrvKind.Buffer, supportsSampleCmp: false);
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            SetShaderResourceRaw(stage, slot, 0, 0, -1, D3D11SrvKind.None, supportsSampleCmp: false);
            return;
        }
        var res = GetComputeBuffer(buffer);
        SetShaderResourceRaw(stage, slot, res.ShaderView, res.Buffer, -1, D3D11SrvKind.Buffer, supportsSampleCmp: false);
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer)
    {
        if (!buffer.IsValid)
        {
            SetShaderResourceRaw(stage, slot, 0, 0, -1, D3D11SrvKind.None, supportsSampleCmp: false);
            return;
        }
        var res = GetAppendBuffer(buffer);
        SetShaderResourceRaw(stage, slot, res.ShaderView, res.Buffer, -1, D3D11SrvKind.Buffer, supportsSampleCmp: false);
    }

    public void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer)
    {
        if (!argsBuffer.IsValid)
        {
            SetShaderResourceRaw(stage, slot, 0, 0, -1, D3D11SrvKind.None, supportsSampleCmp: false);
            return;
        }
        var res = GetIndirectBuffer(argsBuffer);
        SetShaderResourceRaw(stage, slot, res.ShaderView, res.Buffer, -1, D3D11SrvKind.Buffer, supportsSampleCmp: false);
    }

    private static int GetShaderResourceMethodSlot(ShaderPreviewProgramKind stage) => stage switch
    {
        ShaderPreviewProgramKind.Vertex => 25,
        ShaderPreviewProgramKind.Geometry => 31,
        ShaderPreviewProgramKind.Pixel => 8,
        ShaderPreviewProgramKind.Compute => 67,
        ShaderPreviewProgramKind.Hull => 59,
        ShaderPreviewProgramKind.Domain => 63,
        _ => throw new ArgumentOutOfRangeException(nameof(stage))
    };

    private void SetShaderResourceRaw(ShaderPreviewProgramKind stage, int slot, nint view, nint resource, int mipLevel,
        D3D11SrvKind kind, bool supportsSampleCmp)
    {
        if (!TranslateSlot(stage, 't', ref slot)) return;
        int stageIndex = (int)stage;
        if ((uint)stageIndex < StageCount && (uint)slot < ShaderResourceSlots)
        {
            int cacheIndex = stageIndex * ShaderResourceSlots + slot;
            if (_boundSrvs[cacheIndex].View == view)
            {
                if (view != 0 && (_boundCsUavMask != 0 || _hasBoundTargets || _hasBoundOmAppendUav))
                {
                    UnbindConflictingWriteOutputsForSrv(resource, mipLevel);
                }
                return;
            }
            if (view != 0)
            {
                UnbindConflictingWriteOutputsForSrv(resource, mipLevel);
            }
            _boundSrvs[cacheIndex] = view != 0 ? new BoundSrvSlot(view, resource, mipLevel, kind, supportsSampleCmp) : default;
            UInt128 bit = UInt128.One << slot;
            if (view != 0)
            {
                _boundSrvStageMask[stageIndex] |= bit;
                MarkSrvValidationDirty(stage);
            }
            else
            {
                _boundSrvStageMask[stageIndex] &= ~bit;
            }
        }
        else if (view != 0)
        {
            UnbindConflictingWriteOutputsForSrv(resource, mipLevel);
        }
        Bind(view, slot, GetShaderResourceMethodSlot(stage));
        _shadowStats.SetShaderResourceCalls++;
    }

    private void Bind(nint resource, int slot, int method) =>
        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, void>)Slot(_context, method))(_context, (uint)slot, 1, &resource);
}
