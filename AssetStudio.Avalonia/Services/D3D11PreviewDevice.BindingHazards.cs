using System;
using System.Numerics;
using System.Runtime.CompilerServices;
using static AssetStudio.Avalonia.Services.D3D11Native;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D11PreviewDevice
{
    // Shadowed OM / RS / IA / Shader / Resource binding state
    private readonly nint[] _boundRtvs = new nint[8];
    private readonly nint[] _boundRtvResources = new nint[8];
    private readonly int[] _boundRtvMips = new int[8];
    private int _boundRtvCount;
    private nint _boundDepth;
    private nint _boundDepthResource;
    private int _boundDepthMip = -1;
    private bool _hasBoundTargets, _hasBoundOmAppendUav, _hasBoundViewport;
    private nint _boundOmAppendResource;
    private int _boundVpX, _boundVpY, _boundVpW, _boundVpH;
    private int _boundGraphicsPipelineId;
    private nint _boundBlend, _boundDepthState, _boundRasterizer, _boundInputLayout;
    private bool _hasBoundBlend, _hasBoundDepthState;
    private byte _boundStencilRef;
    private nint _boundVs, _boundPs, _boundHull, _boundDomain, _boundGeometry, _boundCompute;
    private uint _boundTopology;
    private readonly int[] _boundVbIds = new int[MaxShadowVertexStreams];
    private readonly uint[] _boundVbStrides = new uint[MaxShadowVertexStreams];
    private readonly uint[] _boundVbOffsets = new uint[MaxShadowVertexStreams];
    private int _boundIbId;
    private uint _boundIbOffset;
    private uint _boundIbFormat;
    private readonly BoundCbSlot[] _boundCbs = new BoundCbSlot[StageCount * ConstantBufferSlots];
    private readonly BoundSrvSlot[] _boundSrvs = new BoundSrvSlot[StageCount * ShaderResourceSlots];
    private readonly uint[] _boundSrvStageMask = new uint[StageCount];
    private readonly nint[] _boundCsUavs = new nint[CsUavSlots];
    private readonly nint[] _boundCsUavResources = new nint[CsUavSlots];
    private readonly int[] _boundCsUavMips = new int[CsUavSlots];
    private ulong _boundCsUavMask;
    private readonly nint[] _boundSamplers = new nint[StageCount * SamplerSlots];
    private D3D11ShadowStats _shadowStats;

    internal D3D11ShadowStats ShadowStats => _shadowStats;
    internal void ResetShadowStats() => _shadowStats = default;

    public void ClearBindings()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        // Targeted hazard unbinding instead of ID3D11DeviceContext::ClearState():
        // unbind active OM render targets/depth/append-UAV and active CS UAVs ONLY,
        // preserving bound shaders, input layout, blend/depth/rasterizer states, samplers,
        // CBs, VBs/IB, and unrelated SRVs in both the runtime and our shadow cache.
        if (_hasBoundOmAppendUav)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                _context, 0, null, 0, 0, 0, null, null);
            _shadowStats.OmSetRenderTargetsCalls++;
            ClearBoundOmTargetShadow();
        }
        else if (!_hasBoundTargets || _boundRtvCount > 0 || _boundDepth != 0)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Slot(_context, 33))(
                _context, 0, null, 0);
            _shadowStats.OmSetRenderTargetsCalls++;
            ClearBoundOmTargetShadow();
        }

        if (_boundCsUavMask != 0)
        {
            int minSlot = BitOperations.TrailingZeroCount(_boundCsUavMask);
            int maxSlot = 63 - BitOperations.LeadingZeroCount(_boundCsUavMask);
            int count = maxSlot - minSlot + 1;
            nint* nulls = stackalloc nint[count];
            new Span<nint>(nulls, count).Clear();
            ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
                _context, (uint)minSlot, (uint)count, nulls, null);
            for (int i = minSlot; i <= maxSlot; i++)
            {
                _boundCsUavs[i] = 0;
                _boundCsUavResources[i] = 0;
                _boundCsUavMips[i] = -1;
            }
            _boundCsUavMask = 0;
        }
    }

    internal void ResetDeviceBindingsFull()
    {
        ((delegate* unmanaged[Stdcall]<nint, void>)Slot(_context, 110))(_context);
        ResetShadowState();
    }

    private void ClearBoundOmTargetShadow()
    {
        _hasBoundTargets = true;
        _hasBoundOmAppendUav = false;
        _boundOmAppendResource = 0;
        _boundRtvCount = 0;
        Array.Clear(_boundRtvs);
        Array.Clear(_boundRtvResources);
        Array.Fill(_boundRtvMips, -1);
        _boundDepth = 0;
        _boundDepthResource = 0;
        _boundDepthMip = -1;
    }

    private void ResetShadowState()
    {
        _hasBoundTargets = false;
        _hasBoundOmAppendUav = false;
        _boundOmAppendResource = 0;
        _boundRtvCount = 0;
        Array.Clear(_boundRtvs);
        Array.Clear(_boundRtvResources);
        Array.Fill(_boundRtvMips, -1);
        _boundDepth = 0;
        _boundDepthResource = 0;
        _boundDepthMip = -1;
        _hasBoundViewport = false;
        _boundGraphicsPipelineId = 0;
        _boundBlend = 0;
        _hasBoundBlend = false;
        _boundDepthState = 0;
        _hasBoundDepthState = false;
        _boundStencilRef = 0;
        _boundRasterizer = 0;
        _boundInputLayout = 0;
        _boundVs = 0;
        _boundPs = 0;
        _boundHull = 0;
        _boundDomain = 0;
        _boundGeometry = 0;
        _boundCompute = 0;
        _boundTopology = 0;
        Array.Clear(_boundVbIds);
        Array.Clear(_boundVbStrides);
        Array.Clear(_boundVbOffsets);
        _boundIbId = 0;
        _boundIbOffset = 0;
        _boundIbFormat = 0;
        Array.Clear(_boundCbs);
        Array.Clear(_boundSrvs);
        Array.Clear(_boundSrvStageMask);
        Array.Clear(_boundCsUavs);
        Array.Clear(_boundCsUavResources);
        Array.Fill(_boundCsUavMips, -1);
        _boundCsUavMask = 0;
        Array.Clear(_boundSamplers);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static bool SubresourcesConflict(int mipA, int mipB) =>
        mipA < 0 || mipB < 0 || mipA == mipB;

    private void ClearConflictingSrvs(nint resource, int targetMip, bool alsoUnbindRuntime)
    {
        if (resource == 0)
        {
            return;
        }
        for (int stage = 0; stage < StageCount; stage++)
        {
            uint mask = _boundSrvStageMask[stage];
            if (mask == 0)
            {
                continue;
            }
            int stageBase = stage * ShaderResourceSlots;
            while (mask != 0)
            {
                int slot = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                int idx = stageBase + slot;
                ref var bound = ref _boundSrvs[idx];
                if (bound.Resource == resource && SubresourcesConflict(bound.MipLevel, targetMip))
                {
                    bound = default;
                    _boundSrvStageMask[stage] &= ~(1u << slot);
                    if (alsoUnbindRuntime)
                    {
                        Bind(0, slot, GetShaderResourceMethodSlot((ShaderPreviewProgramKind)stage));
                    }
                }
            }
        }
    }

    private void UnbindConflictingWriteOutputsForSrv(nint resource, int srvMip)
    {
        if (resource == 0)
        {
            return;
        }
        if (_boundCsUavMask != 0)
        {
            ulong uavMask = _boundCsUavMask;
            while (uavMask != 0)
            {
                int slot = BitOperations.TrailingZeroCount(uavMask);
                uavMask &= uavMask - 1;
                if (_boundCsUavResources[slot] == resource && SubresourcesConflict(_boundCsUavMips[slot], srvMip))
                {
                    nint nullUav = 0;
                    ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
                        _context, (uint)slot, 1, &nullUav, null);
                    _boundCsUavs[slot] = 0;
                    _boundCsUavResources[slot] = 0;
                    _boundCsUavMips[slot] = -1;
                    _boundCsUavMask &= ~(1UL << slot);
                }
            }
        }
        if (_hasBoundOmAppendUav && _boundOmAppendResource == resource)
        {
            ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                _context, 0, null, 0, 0, 0, null, null);
            _shadowStats.OmSetRenderTargetsCalls++;
            ClearBoundOmTargetShadow();
            return;
        }
        if (_hasBoundTargets || _hasBoundOmAppendUav)
        {
            bool conflict = _boundDepthResource == resource && SubresourcesConflict(_boundDepthMip, srvMip);
            if (!conflict)
            {
                for (int i = 0; i < _boundRtvCount; i++)
                {
                    if (_boundRtvResources[i] == resource && SubresourcesConflict(_boundRtvMips[i], srvMip))
                    {
                        conflict = true;
                        break;
                    }
                }
            }
            if (conflict)
            {
                if (_hasBoundOmAppendUav)
                {
                    ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, uint, uint, nint*, uint*, void>)Slot(_context, 34))(
                        _context, 0, null, 0, 0, 0, null, null);
                }
                else
                {
                    ((delegate* unmanaged[Stdcall]<nint, uint, nint*, nint, void>)Slot(_context, 33))(
                        _context, 0, null, 0);
                }
                _shadowStats.OmSetRenderTargetsCalls++;
                ClearBoundOmTargetShadow();
            }
        }
    }

    private void ClearBoundSrvByView(nint view)
    {
        if (view == 0)
        {
            return;
        }
        for (int stage = 0; stage < StageCount; stage++)
        {
            uint mask = _boundSrvStageMask[stage];
            if (mask == 0)
            {
                continue;
            }
            int stageBase = stage * ShaderResourceSlots;
            while (mask != 0)
            {
                int slot = BitOperations.TrailingZeroCount(mask);
                mask &= mask - 1;
                int idx = stageBase + slot;
                if (_boundSrvs[idx].View == view)
                {
                    _boundSrvs[idx] = default;
                    _boundSrvStageMask[stage] &= ~(1u << slot);
                }
            }
        }
    }

    private void ClearBoundCsUavByView(nint view)
    {
        if (view == 0 || _boundCsUavMask == 0)
        {
            return;
        }
        ulong mask = _boundCsUavMask;
        while (mask != 0)
        {
            int slot = BitOperations.TrailingZeroCount(mask);
            mask &= mask - 1;
            if (_boundCsUavs[slot] == view)
            {
                _boundCsUavs[slot] = 0;
                _boundCsUavResources[slot] = 0;
                _boundCsUavMips[slot] = -1;
                _boundCsUavMask &= ~(1UL << slot);
            }
        }
    }

    internal struct D3D11ShadowStats
    {
        public int OmSetRenderTargetsCalls;
        public int OmSetBlendStateCalls;
        public int OmSetDepthStencilStateCalls;
        public int RsSetStateCalls;
        public int RsSetViewportsCalls;
        public int IaSetInputLayoutCalls;
        public int IaSetVertexBuffersCalls;
        public int IaSetIndexBufferCalls;
        public int IaSetTopologyCalls;
        public int SetShaderCalls;
        public int SetConstantBufferCalls;
        public int SetConstantBufferRangeCalls;
        public int SetShaderResourceCalls;
        public int SetSamplerCalls;
        public int DrawIndexedInstancedCalls;
        public int DrawIndexedInstancedIndirectCalls;
        public int IndirectStagingCopies;
    }

    private readonly record struct BoundCbSlot(nint Buffer, uint FirstConstant, uint NumConstants);
    private readonly record struct BoundSrvSlot(nint View, nint Resource, int MipLevel);
}
