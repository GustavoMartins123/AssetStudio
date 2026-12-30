using System;
using System.Collections.Generic;
using System.IO;
using System.Numerics;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Shaders.Caching;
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
    private const uint FormatSupportShaderSampleComparison = 0x400u; // D3D11_FORMAT_SUPPORT_SHADER_SAMPLE_COMPARISON

    private readonly BoundCbSlot[] _boundCbs = new BoundCbSlot[StageCount * ConstantBufferSlots];
    private readonly BoundSrvSlot[] _boundSrvs = new BoundSrvSlot[StageCount * ShaderResourceSlots];
    private readonly UInt128[] _boundSrvStageMask = new UInt128[StageCount];
    private readonly Dictionary<int, bool> _formatSampleCmpSupport = new();
    private readonly Dictionary<nint, D3D11ShaderSrvSignature?> _shaderSrvSignatures = new();
    private readonly D3D11ShaderSrvSignature?[] _activeShaderSrvSigs = new D3D11ShaderSrvSignature?[StageCount];
    private bool _graphicsSrvValidationDirty;
    private bool _computeSrvValidationDirty;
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
        _graphicsRegisters = null;
        _computeRegisters = null;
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
        Array.Clear(_activeShaderSrvSigs);
        _graphicsSrvValidationDirty = false;
        _computeSrvValidationDirty = false;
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
            UInt128 mask = _boundSrvStageMask[stage];
            if (mask == 0)
            {
                continue;
            }
            int stageBase = stage * ShaderResourceSlots;
            while (mask != 0)
            {
                int slot = (int)UInt128.TrailingZeroCount(mask);
                UInt128 bit = UInt128.One << slot;
                mask &= ~bit;
                int idx = stageBase + slot;
                ref var bound = ref _boundSrvs[idx];
                if (bound.Resource == resource && SubresourcesConflict(bound.MipLevel, targetMip))
                {
                    bound = default;
                    _boundSrvStageMask[stage] &= ~bit;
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
            nint* nulls = stackalloc nint[CsUavSlots];
            int clearedNulls = 0;
            int runStart = -1;
            int runEnd = -1;
            ulong uavMask = _boundCsUavMask;
            while (uavMask != 0)
            {
                int slot = BitOperations.TrailingZeroCount(uavMask);
                uavMask &= uavMask - 1;
                if (_boundCsUavResources[slot] == resource && SubresourcesConflict(_boundCsUavMips[slot], srvMip))
                {
                    _boundCsUavs[slot] = 0;
                    _boundCsUavResources[slot] = 0;
                    _boundCsUavMips[slot] = -1;
                    _boundCsUavMask &= ~(1UL << slot);
                    if (runStart < 0)
                    {
                        runStart = slot;
                        runEnd = slot;
                    }
                    else if (slot == runEnd + 1)
                    {
                        runEnd = slot;
                    }
                    else
                    {
                        int count = runEnd - runStart + 1;
                        if (count > clearedNulls)
                        {
                            new Span<nint>(nulls + clearedNulls, count - clearedNulls).Clear();
                            clearedNulls = count;
                        }
                        ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
                            _context, (uint)runStart, (uint)count, nulls, null);
                        runStart = slot;
                        runEnd = slot;
                    }
                }
            }
            if (runStart >= 0)
            {
                int count = runEnd - runStart + 1;
                if (count > clearedNulls)
                {
                    new Span<nint>(nulls + clearedNulls, count - clearedNulls).Clear();
                }
                ((delegate* unmanaged[Stdcall]<nint, uint, uint, nint*, uint*, void>)Slot(_context, 68))(
                    _context, (uint)runStart, (uint)count, nulls, null);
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
            UInt128 mask = _boundSrvStageMask[stage];
            if (mask == 0)
            {
                continue;
            }
            int stageBase = stage * ShaderResourceSlots;
            while (mask != 0)
            {
                int slot = (int)UInt128.TrailingZeroCount(mask);
                UInt128 bit = UInt128.One << slot;
                mask &= ~bit;
                int idx = stageBase + slot;
                if (_boundSrvs[idx].View == view)
                {
                    _boundSrvs[idx] = default;
                    _boundSrvStageMask[stage] &= ~bit;
                }
            }
        }
    }

    private bool SupportsFormatSampleCmp(int dxgiFormat)
    {
        if (_formatSampleCmpSupport.TryGetValue(dxgiFormat, out bool cached))
        {
            return cached;
        }
        uint support = 0;
        int hr = ((delegate* unmanaged[Stdcall]<nint, int, uint*, int>)Slot(_device, 29))(
            _device, dxgiFormat, &support);
        bool supported = hr >= 0 && (support & FormatSupportShaderSampleComparison) != 0;
        _formatSampleCmpSupport[dxgiFormat] = supported;
        return supported;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void MarkSrvValidationDirty(ShaderPreviewProgramKind stage)
    {
        if (stage == ShaderPreviewProgramKind.Compute)
        {
            _computeSrvValidationDirty = true;
        }
        else
        {
            _graphicsSrvValidationDirty = true;
        }
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureGraphicsSrvsCompatible()
    {
        if (!_graphicsSrvValidationDirty)
        {
            _graphicsRegisters?.Validate(this);
            return;
        }
        _graphicsSrvValidationDirty = false;
        EnsureStageSrvsCompatible((int)ShaderPreviewProgramKind.Vertex);
        EnsureStageSrvsCompatible((int)ShaderPreviewProgramKind.Pixel);
        EnsureStageSrvsCompatible((int)ShaderPreviewProgramKind.Geometry);
        EnsureStageSrvsCompatible((int)ShaderPreviewProgramKind.Hull);
        EnsureStageSrvsCompatible((int)ShaderPreviewProgramKind.Domain);
        _graphicsRegisters?.Validate(this);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private void EnsureComputeSrvsCompatible()
    {
        if (!_computeSrvValidationDirty)
        {
            _computeRegisters?.Validate(this);
            return;
        }
        _computeSrvValidationDirty = false;
        EnsureStageSrvsCompatible((int)ShaderPreviewProgramKind.Compute);
        _computeRegisters?.Validate(this);
    }

    private void EnsureStageSrvsCompatible(int stage)
    {
        var sig = _activeShaderSrvSigs[stage];
        if (sig == null)
        {
            return;
        }
        UInt128 overlap = _boundSrvStageMask[stage] & sig.DeclaredSrvMask;
        if (overlap == 0)
        {
            return;
        }
        int stageBase = stage * ShaderResourceSlots;
        int method = 0;
        var expectedKinds = sig.ExpectedKinds;
        UInt128 sampleCmpMask = sig.SampleCmpMask;
        while (overlap != 0)
        {
            int slot = (int)UInt128.TrailingZeroCount(overlap);
            UInt128 bit = UInt128.One << slot;
            overlap &= ~bit;
            int idx = stageBase + slot;
            ref var bound = ref _boundSrvs[idx];
            if (bound.Kind != expectedKinds[slot] || ((sampleCmpMask & bit) != 0 && !bound.SupportsSampleCmp))
            {
                bound = default;
                _boundSrvStageMask[stage] &= ~bit;
                if (method == 0)
                {
                    method = GetShaderResourceMethodSlot((ShaderPreviewProgramKind)stage);
                }
                Bind(0, slot, method);
            }
        }
    }

    private static D3D11ShaderSrvSignature? BuildShaderSrvSignature(byte[] bytecode, ShaderContentDigest bytecodeDigest)
    {
        DxbcProgram program;
        try
        {
            program = DxbcProgramCache.GetOrParse(ShaderArtifactShareHub.Default, bytecode, bytecodeDigest);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or ArgumentException or IndexOutOfRangeException or OverflowException)
        {
            return null;
        }

        int maxSlot = -1;
        var resources = program.Resources;
        for (int i = 0; i < resources.Count; i++)
        {
            var res = resources[i];
            if ((uint)res.Slot < ShaderResourceSlots && MapDxbcDimension(res.Dimension) != D3D11SrvKind.None && res.Slot > maxSlot)
            {
                maxSlot = res.Slot;
            }
        }
        if (maxSlot < 0)
        {
            return null;
        }

        var expectedKinds = new D3D11SrvKind[maxSlot + 1];
        UInt128 declaredSrvMask = UInt128.Zero;
        for (int i = 0; i < resources.Count; i++)
        {
            var res = resources[i];
            if ((uint)res.Slot >= ShaderResourceSlots)
            {
                continue;
            }
            var kind = MapDxbcDimension(res.Dimension);
            if (kind == D3D11SrvKind.None)
            {
                continue;
            }
            declaredSrvMask |= UInt128.One << res.Slot;
            expectedKinds[res.Slot] = kind;
        }

        UInt128 sampleCmpMask = UInt128.Zero;
        var instructions = program.Instructions;
        for (int i = 0; i < instructions.Count; i++)
        {
            var inst = instructions[i];
            if (inst.Opcode is not (DxbcOpcode.SampleC or DxbcOpcode.SampleCLz or DxbcOpcode.Gather4C or DxbcOpcode.Gather4PoC))
            {
                continue;
            }
            int tIdx = inst.Opcode == DxbcOpcode.Gather4PoC ? 3 : 2;
            if (tIdx >= inst.Operands.Length)
            {
                continue;
            }
            var op = inst.Operands[tIdx];
            if (op.Type == DxbcOperandType.Resource && op.Indices.Length > 0 && !op.Indices[0].IsRelative)
            {
                uint slot = op.Indices[0].Immediate;
                if (slot < ShaderResourceSlots)
                {
                    sampleCmpMask |= UInt128.One << (int)slot;
                }
            }
        }

        return new D3D11ShaderSrvSignature(declaredSrvMask, expectedKinds, sampleCmpMask);
    }

    private static D3D11SrvKind MapDxbcDimension(DxbcResourceDimension dimension) => dimension switch
    {
        DxbcResourceDimension.Buffer or DxbcResourceDimension.RawBuffer or DxbcResourceDimension.StructuredBuffer => D3D11SrvKind.Buffer,
        DxbcResourceDimension.Texture1D => D3D11SrvKind.Texture1D,
        DxbcResourceDimension.Texture2D => D3D11SrvKind.Texture2D,
        DxbcResourceDimension.Texture2DMultisample => D3D11SrvKind.Texture2DMS,
        DxbcResourceDimension.Texture3D => D3D11SrvKind.Texture3D,
        DxbcResourceDimension.TextureCube => D3D11SrvKind.TextureCube,
        DxbcResourceDimension.Texture1DArray => D3D11SrvKind.Texture1DArray,
        DxbcResourceDimension.Texture2DArray => D3D11SrvKind.Texture2DArray,
        DxbcResourceDimension.Texture2DMultisampleArray => D3D11SrvKind.Texture2DMSArray,
        DxbcResourceDimension.TextureCubeArray => D3D11SrvKind.TextureCubeArray,
        _ => D3D11SrvKind.None
    };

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

    private enum D3D11SrvKind : byte
    {
        None = 0,
        Buffer = 1,
        Texture1D = 2,
        Texture2D = 3,
        Texture2DMS = 4,
        Texture3D = 5,
        TextureCube = 6,
        Texture1DArray = 7,
        Texture2DArray = 8,
        Texture2DMSArray = 9,
        TextureCubeArray = 10
    }

    private sealed class D3D11ShaderSrvSignature(UInt128 declaredSrvMask, D3D11SrvKind[] expectedKinds, UInt128 sampleCmpMask)
    {
        public UInt128 DeclaredSrvMask { get; } = declaredSrvMask;
        public D3D11SrvKind[] ExpectedKinds { get; } = expectedKinds;
        public UInt128 SampleCmpMask { get; } = sampleCmpMask;
    }

    private readonly record struct BoundCbSlot(nint Buffer, uint FirstConstant, uint NumConstants);
    private readonly record struct BoundSrvSlot(nint View, nint Resource, int MipLevel, D3D11SrvKind Kind, bool SupportsSampleCmp);
}
