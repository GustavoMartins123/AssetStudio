using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.CompilerServices;
using AssetStudio.Avalonia.Services.Dxbc;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    private const int StageCount = 6;
    private const int KindCount = 4;
    private const int BucketCount = StageCount * KindCount;

    private readonly record struct RegisterKey(ShaderPreviewProgramKind Stage, RangeKind Kind, int Slot);
    private readonly record struct Binding(int Id, int Mip = -1, int Offset = 0, int Size = 0, bool Counter = false, uint ValidatedAlignedSize = 0);

    private readonly Binding[][] _slotBindings = CreateBindingBuckets();
    private readonly int[] _slotMaxUsed = CreateMaxUsedArray();
    private readonly ulong[] _bindingVersions = new ulong[BucketCount];
    private Dictionary<RegisterKey, Binding>? _spacedBindings;
    private int _spacedBindingCount;
    private readonly Dictionary<int, SamplerRecord> _samplerHandles = [];
    private readonly Dictionary<PreviewSamplerDesc, SamplerRecord> _samplerStates = [];
    private readonly uint[] _pushConstantData = new uint[64];
    private ulong _pushConstantVersion;

    private static Binding[][] CreateBindingBuckets()
    {
        var buckets = new Binding[BucketCount][];
        for (int i = 0; i < buckets.Length; i++) buckets[i] = [];
        return buckets;
    }

    private static int[] CreateMaxUsedArray()
    {
        var maxUsed = new int[BucketCount];
        Array.Fill(maxUsed, -1);
        return maxUsed;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int BucketIndex(ShaderPreviewProgramKind stage, RangeKind kind) =>
        (int)stage * KindCount + (int)kind;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private Binding GetBinding(ShaderPreviewProgramKind stage, RangeKind kind, int slot)
    {
        if ((uint)slot < 65536u)
        {
            var bucket = _slotBindings[BucketIndex(stage, kind)];
            return (uint)slot < (uint)bucket.Length ? bucket[slot] : default;
        }
        return _spacedBindings != null && _spacedBindings.TryGetValue(new(stage, kind, slot), out var binding)
            ? binding
            : default;
    }

    private sealed class SamplerRecord(PreviewSamplerDesc desc, SamplerState state)
    {
        public readonly PreviewSamplerDesc Description = desc;
        public readonly SamplerState State = state;
        public int References;
    }

    public GpuSamplerHandle CreateSampler(PreviewSamplerDesc desc)
    {
        int id = NextId();
        if (!_samplerStates.TryGetValue(desc, out var record))
        {
            record = new(desc, MakeSampler(desc));
            _samplerStates.Add(desc, record);
        }
        _samplerHandles.Add(id, record);
        record.References++;
        return new(id);
    }

    public void DestroySampler(GpuSamplerHandle sampler)
    {
        if (_samplerHandles.Remove(sampler.Id, out var record))
        {
            ReleaseSamplerBindlessSlot(sampler.Id);
            if (--record.References == 0) _samplerStates.Remove(record.Description);
            for (int s = 0; s < StageCount; s++)
                _bindingVersions[s * KindCount + (int)RangeKind.Sampler]++;
        }
    }

    public void SetPushConstants(ReadOnlySpan<byte> data, int byteOffset = 0)
    {
        if (byteOffset < 0 || (byteOffset & 3) != 0)
            throw new ArgumentOutOfRangeException(nameof(byteOffset), "Push constant byte offset must be non-negative and 4-byte aligned.");
        if ((data.Length & 3) != 0)
            throw new ArgumentException("Push constant payload length must be a multiple of 4 bytes.", nameof(data));
        const int maxPushConstantBytes = 64 * sizeof(uint);
        if (byteOffset > maxPushConstantBytes - data.Length)
            throw new ArgumentOutOfRangeException(nameof(data), $"Push constant range [{byteOffset}..{byteOffset + data.Length}) exceeds the 64-DWORD D3D12 root signature limit.");
        if (data.IsEmpty) return;
        var dst = System.Runtime.InteropServices.MemoryMarshal.AsBytes(_pushConstantData.AsSpan()).Slice(byteOffset, data.Length);
        if (!dst.SequenceEqual(data))
        {
            data.CopyTo(dst);
            _pushConstantVersion++;
        }
    }

    private static SamplerState MakeSampler(PreviewSamplerDesc desc)
    {
        if (desc.Anisotropy is < 0 or > 16 || !float.IsFinite(desc.MipBias) || desc.MipBias is < -16f or > 15.99f)
            throw new ArgumentOutOfRangeException(nameof(desc), "Sampler settings exceed the Direct3D range.");
        int filter = desc.FilterMode switch
        {
            0 => 0,
            1 => 0x14,
            2 => 0x15,
            _ => throw new NotSupportedException($"Invalid sampler filter {desc.FilterMode}.")
        };
        if (desc.Anisotropy > 1 && filter != 0) filter = 0x55;
        return new()
        {
            Filter = filter | (desc.Comparison ? 0x80 : 0),
            U = AddressMode(desc.EffectiveWrapU, desc.BorderZero),
            V = AddressMode(desc.EffectiveWrapV, desc.BorderZero),
            W = AddressMode(desc.EffectiveWrapW, desc.BorderZero),
            Comparison = desc.Comparison ? (int)desc.ComparisonFunc : 1,
            Bias = desc.MipBias, Anisotropy = Math.Max(1, desc.Anisotropy),
            MinLod = 0, MaxLod = float.MaxValue
        };

        static int AddressMode(int wrap, bool border) => border ? 4 : wrap switch
        {
            0 => 1, 1 => 3, 2 => 2, 3 => 5,
            _ => throw new NotSupportedException($"Invalid sampler wrap mode {wrap}.")
        };
    }

    public void ClearBindings()
    {
        for (int i = 0; i < BucketCount; i++)
        {
            int max = _slotMaxUsed[i];
            if (max < 0) continue;
            Array.Clear(_slotBindings[i], 0, max + 1);
            _slotMaxUsed[i] = -1;
            _bindingVersions[i]++;
        }
        if (_spacedBindingCount > 0 && _spacedBindings != null)
        {
            foreach (var key in _spacedBindings.Keys)
                _bindingVersions[BucketIndex(key.Stage, key.Kind)]++;
            _spacedBindings.Clear();
            _spacedBindingCount = 0;
        }
        _computeProgram = 0;
        _lastComputeProgramId = 0;
        _lastComputeEntry = default;
        Array.Clear(_pushConstantData);
        _pushConstantVersion++;
    }

    private void Bind(ShaderPreviewProgramKind stage, RangeKind type, int slot, Binding binding)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        int bucketIndex = BucketIndex(stage, type);
        if ((uint)slot < 65536u)
        {
            ref var bucket = ref _slotBindings[bucketIndex];
            if (binding.Id == 0)
            {
                if ((uint)slot >= (uint)bucket.Length || bucket[slot].Id == 0) return;
                bucket[slot] = default;
                if (slot == _slotMaxUsed[bucketIndex])
                {
                    int cursor = slot - 1;
                    while (cursor >= 0 && bucket[cursor].Id == 0) cursor--;
                    _slotMaxUsed[bucketIndex] = cursor;
                }
            }
            else
            {
                if (slot >= bucket.Length)
                {
                    int next = bucket.Length == 0 ? 16 : bucket.Length;
                    while (next <= slot) next = checked(next * 2);
                    Array.Resize(ref bucket, next);
                }
                if (bucket[slot] == binding) return;
                bucket[slot] = binding;
                if (slot > _slotMaxUsed[bucketIndex]) _slotMaxUsed[bucketIndex] = slot;
            }
            _bindingVersions[bucketIndex]++;
            return;
        }

        _spacedBindings ??= [];
        var key = new RegisterKey(stage, type, slot);
        if (binding.Id == 0)
        {
            if (!_spacedBindings.Remove(key)) return;
            _spacedBindingCount--;
        }
        else
        {
            if (_spacedBindings.TryGetValue(key, out var existing) && existing == binding) return;
            bool added = !_spacedBindings.ContainsKey(key);
            _spacedBindings[key] = binding;
            if (added) _spacedBindingCount++;
        }
        _bindingVersions[bucketIndex]++;
    }

    public void SetSampler(ShaderPreviewProgramKind stage, int slot, GpuSamplerHandle sampler) =>
        Bind(stage, RangeKind.Sampler, slot, new(sampler.Id));

    public void SetTexture(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture) =>
        Bind(stage, RangeKind.Srv, slot, new(texture.Id));

    public void SetTextureMip(ShaderPreviewProgramKind stage, int slot, GpuTextureHandle texture, int mipLevel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(mipLevel);
        Bind(stage, RangeKind.Srv, slot, new(texture.Id, mipLevel));
    }

    public void SetConstantBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        Bind(stage, RangeKind.Cbv, slot, new(buffer.Id));

    public void SetConstantBufferRange(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer, int byteOffset, int byteSize)
    {
        uint validatedAlignedSize = 0;
        if (buffer.IsValid)
            validatedAlignedSize = ValidateConstantRange(GetConstantBufferSizeFast(buffer.Id), byteOffset, byteSize);
        Bind(stage, RangeKind.Cbv, slot, new(buffer.Id, Offset: byteOffset, Size: byteSize, ValidatedAlignedSize: validatedAlignedSize));
    }

    internal static uint ValidateConstantRange(long capacity, int offset, int size)
    {
        const int alignment = 256;
        if (offset < 0 || (offset & (alignment - 1)) != 0 || size <= 0 || size > 4096 * 16 || size > capacity - offset)
            throw new ArgumentOutOfRangeException(nameof(size), $"Invalid CBV range {offset}+{size} for {capacity} bytes.");
        return (uint)((size + alignment - 1) & -alignment);
    }

    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuBufferHandle buffer) =>
        Bind(stage, RangeKind.Srv, slot, new(buffer.Id));
    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuComputeBufferHandle buffer) =>
        Bind(stage, RangeKind.Srv, slot, new(buffer.Id));
    public void SetStructuredBuffer(ShaderPreviewProgramKind stage, int slot, GpuAppendBufferHandle buffer) =>
        Bind(stage, RangeKind.Srv, slot, new(buffer.Id));
    public void SetIndirectArgumentsBuffer(ShaderPreviewProgramKind stage, int slot, GpuIndirectBufferHandle argsBuffer) =>
        Bind(stage, RangeKind.Srv, slot, new(argsBuffer.Id));

    public void SetComputeOutput(int slot, GpuComputeBufferHandle buffer) =>
        Bind(ShaderPreviewProgramKind.Compute, RangeKind.Uav, slot, new(buffer.Id));
    public void SetComputeOutput(int slot, GpuTextureHandle texture) => SetComputeOutputMip(slot, texture, 0);
    public void SetComputeOutputMip(int slot, GpuTextureHandle texture, int mipLevel)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(mipLevel);
        Bind(ShaderPreviewProgramKind.Compute, RangeKind.Uav, slot, new(texture.Id, mipLevel));
    }
    public void SetComputeOutputIndirect(int slot, GpuIndirectBufferHandle argsBuffer) =>
        Bind(ShaderPreviewProgramKind.Compute, RangeKind.Uav, slot, new(argsBuffer.Id));
    public void SetComputeOutputWithCounter(int slot, GpuComputeBufferHandle buffer, int initialCounterValue = -1) =>
        BindCounter(slot, buffer.Id, initialCounterValue);
    public void SetComputeOutputAppend(int slot, GpuAppendBufferHandle buffer, int initialCounterValue = -1) =>
        BindCounter(slot, buffer.Id, initialCounterValue);

    private void BindCounter(int slot, int id, int initial)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(slot);
        if (initial < -1) throw new ArgumentOutOfRangeException(nameof(initial));
        if (id != 0)
        {
            var resource = Get(id);
            if (resource.Stride <= 0 || initial > resource.Size / resource.Stride)
                throw new ArgumentOutOfRangeException(nameof(initial));
            if (initial >= 0) ResetCounter(resource, initial);
            else EnsureCounter(resource);
        }
        Bind(ShaderPreviewProgramKind.Compute, RangeKind.Uav, slot, new(id, Counter: true));
    }

    private void ValidateReadAccess(PipelineLayout layout, Binding read)
    {
        if (layout.IsCompute)
        {
            if (!layout.HasUavs) return;
            foreach (var table in layout.Tables)
            {
                if (table.Kind != TableKind.Uav) continue;
                foreach (var range in table.Ranges)
                {
                    for (int element = 0; element < range.Count; element++)
                    {
                        var write = GetBinding(range.Stage, RangeKind.Uav, range.Slot + element);
                        if (write.Id != 0) RejectOverlap(read, write.Id, write.Mip);
                    }
                }
            }
            return;
        }

        int readId = read.Id;
        if (readId < _activePassWriteMinId || readId > _activePassWriteMaxId ||
            (_activePassWriteIdBloom & (1UL << (readId & 63))) == 0UL)
            return;

        // A texture SRV spans all slices of its mip range. The current DSV is writable at mip zero.
        RejectOverlap(read, _pass.ColorTarget.Id, _pass.RenderTargetMipSlice);
        RejectOverlap(read, _pass.SecondaryColorTarget.Id, _pass.RenderTargetMipSlice);
        RejectOverlap(read, _pass.DepthTarget.Id, 0);
        RejectOverlap(read, _pass.AppendTarget.Id, -1);
        if (_pass.AdditionalColorTargets is { } extra)
            for (int i = 0; i < extra.Count; i++) RejectOverlap(read, extra[i].Id, _pass.RenderTargetMipSlice);

        static void RejectOverlap(Binding source, int id, int mip)
        {
            if (source.Id == id && (source.Mip < 0 || mip < 0 || source.Mip == mip))
                throw new InvalidOperationException($"D3D12 resource {id} is bound for both reading and writing at mip {mip}.");
        }
    }

    private static int SrvStateForStage(ShaderPreviewProgramKind stage) =>
        stage == ShaderPreviewProgramKind.Pixel ? 0x80 : 0x40;

    private Binding ResolveEffectiveBinding(in BindingRange range, int slot)
    {
        if (range.Kind == RangeKind.Uav && range.Stage == ShaderPreviewProgramKind.Pixel && _pass.AppendTarget.IsValid)
            return new(_pass.AppendTarget.Id, Counter: true);
        return GetBinding(range.Stage, range.Kind, slot);
    }

    private void TransitionAndValidateBinding(PipelineLayout layout, in BindingRange range, Binding binding, Resource? resource)
    {
        if (range.Kind == RangeKind.Srv && binding.Id != 0) ValidateReadAccess(layout, binding);
        if (resource == null) return;
        if (range.Kind == RangeKind.Cbv)
        {
            if (!resource.IsBuffer || resource.Kind != PreviewBufferKind.Constant)
                throw new InvalidDataException("A non-constant buffer was assigned to a CBV.");
            EnsureArenaResourceValidForCurrentFrame(resource);
            if (binding.ValidatedAlignedSize == 0)
            {
                _ = ValidateConstantRange(resource.Size, binding.Offset,
                    binding.Size == 0 ? checked((int)resource.Size) : binding.Size);
            }
            Transition(resource, 1, allowImplicitPromotion: true);
            return;
        }
        bool uav = range.Kind == RangeKind.Uav;
        bool counter = range.Counter || binding.Counter;
        if (range.Dimension is DxbcResourceDimension.RawBuffer or DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.Buffer)
        {
            if (!resource.IsBuffer) throw new InvalidDataException("Expected a buffer view.");
            Transition(resource, uav ? 8 : SrvStateForStage(range.Stage), allowImplicitPromotion: !uav);
            if (counter)
            {
                if (range.Dimension != DxbcResourceDimension.StructuredBuffer && resource.Stride <= 0)
                    throw new InvalidDataException("A UAV counter needs a structured buffer.");
                EnsureCounter(resource);
            }
            return;
        }
        if (resource.IsBuffer) throw new InvalidDataException("Expected a texture view.");
        int state = uav ? 8 : SrvStateForStage(range.Stage);
        var texture = resource.Texture;
        if (binding.Mip < 0) Transition(resource, state);
        else
        {
            int slices = range.Dimension == DxbcResourceDimension.Texture3D ? 1 : texture.ArraySize;
            for (int slice = 0; slice < slices; ++slice)
                Transition(resource, state, checked(slice * texture.MipLevels + binding.Mip));
        }
    }

    private void MarkActiveComputeUavsDirty()
    {
        if (_lastComputeProgramId == 0 && _computeProgram == 0) return;
        var layout = CurrentCompute().Layout;
        MarkLayoutUavsDirty(layout, ShaderPreviewProgramKind.Compute);
    }

    private void MarkActiveGraphicsUavsDirty()
    {
        if (_pass.AppendTarget.IsValid)
        {
            var append = Get(_pass.AppendTarget.Id);
            MarkResourceUavDirty(append);
            append.CounterUavDirty = true;
            _stateEpoch++;
        }
        if (_lastGraphicsProgram != null && _lastGraphicsProgramId == _pass.Pipeline.Id && _lastGraphicsProgram.Layout.Tables.Length > 0)
            MarkLayoutUavsDirty(_lastGraphicsProgram.Layout, ShaderPreviewProgramKind.Pixel);
    }

    private void MarkLayoutUavsDirty(PipelineLayout layout, ShaderPreviewProgramKind stageFilter)
    {
        if (!layout.HasUavs) return;
        bool any = false;
        foreach (var table in layout.Tables)
        {
            if (table.Kind != TableKind.Uav || table.Stage != stageFilter) continue;
            foreach (var range in table.Ranges)
            {
                for (int element = 0; element < range.Count; element++)
                {
                    var binding = ResolveEffectiveBinding(range, range.Slot + element);
                    if (binding.Id == 0) continue;
                    var r = Get(binding.Id);
                    MarkResourceUavDirty(r, r.IsBuffer ? -1 : binding.Mip);
                    if (range.Counter || binding.Counter) r.CounterUavDirty = true;
                    any = true;
                }
            }
        }
        if (any) _stateEpoch++;
    }

    private void WriteBinding(PipelineLayout layout, BindingRange range, Binding binding, Resource? resource, nuint cpu)
    {
        if (range.Kind == RangeKind.Srv && binding.Id != 0) ValidateReadAccess(layout, binding);
        if (range.Kind == RangeKind.Cbv)
        {
            ConstantView cbv = default;
            if (resource != null)
            {
                if (!resource.IsBuffer || resource.Kind != PreviewBufferKind.Constant)
                    throw new InvalidDataException("A non-constant buffer was assigned to a CBV.");
                EnsureArenaResourceValidForCurrentFrame(resource);
                cbv.Size = binding.ValidatedAlignedSize != 0
                    ? binding.ValidatedAlignedSize
                    : ValidateConstantRange(resource.Size, binding.Offset,
                        binding.Size == 0 ? checked((int)resource.Size) : binding.Size);
                cbv.Address = resource.Address + (uint)binding.Offset;
                Transition(resource, 1, allowImplicitPromotion: true);
            }
            if (cpu != 0)
            {
                if (resource == null)
                    cbv = new ConstantView { Address = EnsureNullConstantBuffer(), Size = 65536u };
                ((delegate* unmanaged[Stdcall]<nint, ConstantView*, nuint, void>)V(_device)[17])
                    (_device, &cbv, cpu);
            }
            return;
        }
        bool uav = range.Kind == RangeKind.Uav;
        var read = new ReadView { Components = 5768 }; // D3D12_DEFAULT_SHADER_4_COMPONENT_MAPPING
        WriteView write = default;
        bool counter = range.Counter || binding.Counter;
        if (range.Dimension is DxbcResourceDimension.RawBuffer or DxbcResourceDimension.StructuredBuffer or DxbcResourceDimension.Buffer)
        {
            PopulateBufferView(range, resource, ref read, ref write);
            if (resource != null)
            {
                Transition(resource, uav ? 8 : SrvStateForStage(range.Stage), allowImplicitPromotion: !uav);
                if (counter)
                {
                    if (write.Stride == 0) throw new InvalidDataException("A UAV counter needs a structured buffer.");
                    EnsureCounter(resource);
                }
            }
        }
        else PopulateTextureView(range, resource, binding.Mip, ref read, ref write);
        if (cpu == 0) return;
        if (uav)
            ((delegate* unmanaged[Stdcall]<nint, nint, nint, WriteView*, nuint, void>)V(_device)[19])
                (_device, resource?.Ptr ?? 0, counter ? resource?.Counter ?? 0 : 0, &write, cpu);
        else
            ((delegate* unmanaged[Stdcall]<nint, nint, ReadView*, nuint, void>)V(_device)[18])
                (_device, resource?.Ptr ?? 0, &read, cpu);
    }

    private readonly HashSet<(int Format, bool Uav)> _typedBufferSupport = [];

    private void PopulateBufferView(BindingRange range, Resource? resource, ref ReadView read, ref WriteView write)
    {
        if (resource is { IsBuffer: false }) throw new InvalidDataException("Expected a buffer view.");
        int size;
        if (range.Dimension == DxbcResourceDimension.StructuredBuffer)
        {
            size = range.Stride > 0 ? range.Stride : resource?.Stride ?? 0;
            if (size <= 0 || (size & 3) != 0 || size > 2048)
                throw new InvalidDataException($"Invalid structured buffer stride {size}.");
            read.Stride = write.Stride = size;
        }
        else if (range.Dimension == DxbcResourceDimension.RawBuffer)
        {
            size = 4;
            read.Raw = write.Raw = 1;
            read.Format = write.Format = 39;
        }
        else
        {
            // Typed views encode element width in the DXGI format. StructureByteStride stays zero.
            size = resource?.Stride ?? (range.Stride != 0 ? range.Stride : sizeof(uint));
            if (range.Stride != 0 && range.Stride != size)
                throw new InvalidDataException($"Typed resource stride {size} disagrees with shader stride {range.Stride}.");
            int format = ElementFormat(range.Return, size);
            bool uav = range.Kind == RangeKind.Uav;
            if (!_typedBufferSupport.Contains((format, uav)))
            {
                int* query = stackalloc int[] { format, 0, 0 };
                Check(Feature(3, query, 12), "FORMAT_SUPPORT for typed buffer");
                if ((query[1] & 1) == 0 || uav && ((query[1] & 0x2000000) == 0 || (query[2] & 0x80) == 0))
                    throw new NotSupportedException($"No {range.Kind} buffer support for DXGI format {format}.");
                _typedBufferSupport.Add((format, uav));
            }
            read.Format = write.Format = format;
        }
        if (resource != null && resource.Size % size != 0)
            throw new InvalidDataException($"Buffer size {resource.Size} is not a multiple of stride {size}.");
        read.Elements = write.Elements = resource == null ? 1 : checked((uint)(resource.Size / size));
        read.Dimension = write.Dimension = 1;
    }

    internal static int ElementFormat(DxbcReturnType type, int stride = sizeof(uint))
    {
        int first = stride switch
        {
            4 => 41, 8 => 16, 12 => 6, 16 => 2,
            _ => throw new NotSupportedException($"No 32-bit typed buffer format for stride {stride}.")
        };
        return type switch
        {
            DxbcReturnType.Float => first,
            DxbcReturnType.UInt => first + 1,
            DxbcReturnType.SInt => first + 2,
            _ => throw new NotSupportedException($"Cannot infer a typed buffer format for {type} and stride {stride}.")
        };
    }

    private void PopulateTextureView(BindingRange range, Resource? resource, int mip, ref ReadView read, ref WriteView write)
    {
        if (resource is { IsBuffer: true }) throw new InvalidDataException("Expected a texture view.");
        bool uav = range.Kind == RangeKind.Uav;
        int dim = range.Dimension switch
        {
            DxbcResourceDimension.Texture2D => 4, DxbcResourceDimension.Texture2DArray => 5,
            DxbcResourceDimension.Texture2DMultisample => 6, DxbcResourceDimension.Texture2DMultisampleArray => 7,
            DxbcResourceDimension.Texture3D => 8,
            DxbcResourceDimension.TextureCube when !uav => 9,
            DxbcResourceDimension.TextureCubeArray when !uav => 10,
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
            int state = uav ? 8 : SrvStateForStage(range.Stage);
            if (mip < 0) Transition(resource, state);
            else
                for (int slice = 0; slice < (dim == 8 ? 1 : texture.ArraySize); ++slice)
                    Transition(resource, state, checked(slice * texture.MipLevels + mip));
        }
        read.Format = write.Format = resource?.Format ?? (range.Return is DxbcReturnType.UInt or DxbcReturnType.SInt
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
}
