using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using AssetStudio.Avalonia.Services.Dxbc;
using AssetStudio.Avalonia.Services.Dxil;

namespace AssetStudio.Avalonia.Services;

internal sealed unsafe partial class D3D12PreviewDevice
{
    internal enum RangeKind { Srv, Uav, Cbv, Sampler }

    internal readonly record struct BindingRange(
        ShaderPreviewProgramKind Stage, RangeKind Kind, int Register, int Space, int Count,
        DxbcResourceDimension Dimension = default, DxbcReturnType Return = default,
        int Stride = 0, bool Counter = false, bool Comparison = false,
        int ConstantByteSize = 0)
    {
        internal int Slot => (Space << 16) | Register;
    }

    internal readonly record struct StageReflection(
        BindingRange[] Ranges,
        bool UsesResourceDescriptorHeap,
        bool UsesSamplerDescriptorHeap);

    internal static BindingRange[] ReflectBindings(byte[] bytes, ShaderPreviewProgramKind stage,
        ShaderPreviewComputeKernel? kernel = null) =>
        ReflectStage(bytes, stage, kernel, allowDynamicHeaps: true).Ranges;

    internal static StageReflection ReflectStage(byte[] bytes, ShaderPreviewProgramKind stage,
        ShaderPreviewComputeKernel? kernel = null, bool allowDynamicHeaps = false)
    {
        ReadOnlySpan<byte> data = bytes;
        if (data.Length < 32 || !data[..4].SequenceEqual("DXBC"u8) ||
            BinaryPrimitives.ReadUInt32LittleEndian(data[24..]) != data.Length)
            throw new InvalidDataException($"Invalid Direct3D container for {stage}.");

        uint count = BinaryPrimitives.ReadUInt32LittleEndian(data[28..]);
        if (count == 0 || 32UL + count * 4UL > (ulong)data.Length)
            throw new InvalidDataException("Invalid Direct3D chunk count.");
        ReadOnlySpan<byte> code = default;
        bool dxil = false;
        for (int i = 0; i < count; i++)
        {
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(data[(32 + 4 * i)..]);
            if (offset < 32 + count * 4 || offset > data.Length - 8)
                throw new InvalidDataException("Invalid Direct3D chunk offset.");
            var chunk = data[(int)offset..];
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(chunk[4..]);
            if (size > chunk.Length - 8)
                throw new InvalidDataException("Truncated Direct3D chunk.");
            if (chunk[..4].SequenceEqual("RTS0"u8))
                throw new NotSupportedException("An embedded root signature requires its original binding layout.");
            if (!chunk[..4].SequenceEqual("SHDR"u8) && !chunk[..4].SequenceEqual("SHEX"u8) &&
                !chunk[..4].SequenceEqual("DXIL"u8)) continue;
            if (!code.IsEmpty || size < 8 || size % 4 != 0)
                throw new InvalidDataException("Invalid or ambiguous Direct3D program.");
            code = chunk.Slice(8, (int)size);
            dxil = chunk[..4].SequenceEqual("DXIL"u8);
        }
        if (code.IsEmpty || BinaryPrimitives.ReadUInt32LittleEndian(code) >> 16 != (uint)stage)
            throw new InvalidDataException($"Expected a {stage} program.");

        List<BindingRange> result = [];
        bool usesResourceHeap = false;
        bool usesSamplerHeap = false;
        if (dxil)
        {
            var info = DxilProgramParser.Reflect(bytes);
            if (info.UsesDynamicDescriptorHeaps)
            {
                if (!allowDynamicHeaps)
                    throw new NotSupportedException("Directly indexed descriptor heaps require Shader Model 6.6 with Resource Binding Tier 3 and ASSETSTUDIO_D3D12_BINDLESS enabled.");
                usesResourceHeap = (info.ShaderFlags & DxilShaderFeatureFlags.ResourceDescriptorHeapIndexing) != 0;
                usesSamplerHeap = (info.ShaderFlags & DxilShaderFeatureFlags.SamplerDescriptorHeapIndexing) != 0;
                foreach (var access in info.DynamicHeapAccesses)
                {
                    if (access.IsSamplerHeap) usesSamplerHeap = true;
                    else usesResourceHeap = true;
                }
                if (!usesResourceHeap && !usesSamplerHeap)
                    usesResourceHeap = true;
            }
            VerifyGroup(kernel, info.ThreadsX, info.ThreadsY, info.ThreadsZ);
            Add(info.ConstantBuffers);
            Add(info.ShaderResourceViews);
            Add(info.UnorderedAccessViews);
            Add(info.Samplers);

            void Add(IReadOnlyList<DxilResourceDecl> resources)
            {
                foreach (var r in resources)
                {
                    var dim = r.Kind switch
                    {
                        DxilResourceKind.TypedBuffer => DxbcResourceDimension.Buffer,
                        DxilResourceKind.StructuredBuffer => DxbcResourceDimension.StructuredBuffer,
                        DxilResourceKind.RawBuffer => DxbcResourceDimension.RawBuffer,
                        DxilResourceKind.Texture2D => DxbcResourceDimension.Texture2D,
                        DxilResourceKind.Texture2DArray => DxbcResourceDimension.Texture2DArray,
                        DxilResourceKind.Texture2DMS => DxbcResourceDimension.Texture2DMultisample,
                        DxilResourceKind.Texture2DMSArray => DxbcResourceDimension.Texture2DMultisampleArray,
                        DxilResourceKind.Texture3D => DxbcResourceDimension.Texture3D,
                        DxilResourceKind.TextureCube => DxbcResourceDimension.TextureCube,
                        DxilResourceKind.TextureCubeArray => DxbcResourceDimension.TextureCubeArray,
                        DxilResourceKind.Sampler or DxilResourceKind.CBuffer => DxbcResourceDimension.Unknown,
                        _ => throw new NotSupportedException($"Unsupported DXIL binding {r.Kind}.")
                    };
                    var type = r.ElementType switch
                    {
                        DxilComponentType.U32 => DxbcReturnType.UInt,
                        DxilComponentType.I32 => DxbcReturnType.SInt,
                        DxilComponentType.F32 => DxbcReturnType.Float,
                        _ => DxbcReturnType.Unknown
                    };
                    result.Add(new(stage, (RangeKind)r.ResourceClass, checked((int)r.LowerBound), checked((int)r.Space),
                        checked((int)r.RangeSize), dim, type, checked((int)r.StrideBytes), r.HasCounter,
                        r.SamplerKind == DxilSamplerKind.Comparison,
                        ConstantByteSize: r.ResourceClass == DxilResourceClass.CBuffer ? checked((int)r.SizeBytes) : 0));
                }
            }
        }
        else
        {
            var declarations = ReadDeclarations(MemoryMarshal.Cast<byte, uint>(code));
            VerifyGroup(kernel, declarations.ThreadsX, declarations.ThreadsY, declarations.ThreadsZ);
            foreach (var r in declarations.ConstantBuffers)
                result.Add(new(stage, RangeKind.Cbv, r.Slot, checked((int)r.Space), Length(r.Slot, r.UpperBound),
                    ConstantByteSize: checked(r.Vec4Count * 16)));
            foreach (var r in declarations.Samplers)
                result.Add(new(stage, RangeKind.Sampler, r.Slot, checked((int)r.Space), Length(r.Slot, r.UpperBound),
                    Comparison: r.IsComparison));
            foreach (var r in declarations.Resources)
                result.Add(new(stage, RangeKind.Srv, r.Slot, checked((int)r.Space), Length(r.Slot, r.UpperBound),
                    r.Dimension, r.ReturnType, checked((int)r.Stride)));
            foreach (var r in declarations.Uavs)
                result.Add(new(stage, RangeKind.Uav, r.Slot, checked((int)r.Space), Length(r.Slot, r.UpperBound),
                    r.Dimension, r.ReturnType, checked((int)r.Stride), r.HasCounter));
        }

        result.Sort(static (a, b) => (a.Kind, a.Space, a.Register).CompareTo((b.Kind, b.Space, b.Register)));
        for (int i = 0; i < result.Count; ++i)
        {
            var range = result[i];
            if ((uint)range.Space > short.MaxValue || (uint)range.Register > ushort.MaxValue ||
                range.Count <= 0 || range.Count - 1 > ushort.MaxValue - range.Register)
                throw new NotSupportedException($"Register range is outside the preview binding contract: {range}.");
            if (i > 0 && result[i - 1] is var previous && previous.Kind == range.Kind &&
                previous.Space == range.Space && previous.Register + previous.Count > range.Register)
                throw new InvalidDataException($"Overlapping {stage} bindings at {range}.");
        }
        return new(result.ToArray(), usesResourceHeap, usesSamplerHeap);

        static int Length(int first, uint last) => checked((int)last - first + 1);
        static void VerifyGroup(ShaderPreviewComputeKernel? kernel, uint x, uint y, uint z)
        {
            if (kernel != null && (kernel.ThreadsX != x || kernel.ThreadsY != y || kernel.ThreadsZ != z))
                throw new InvalidDataException($"Kernel {kernel.Name} declares a different group size than {x}x{y}x{z}.");
        }
    }

    // Stripped shaders retain executable declarations even when RDEF is absent.
    // Only declarations are decoded. Instruction bodies never enter a translator.
    private static DxbcDeclarationState ReadDeclarations(ReadOnlySpan<uint> words)
    {
        int major = (int)(words[0] >> 4) & 15, minor = (int)words[0] & 15;
        if (words[1] != words.Length || major is not (4 or 5))
            throw new InvalidDataException("Invalid DXBC program length or shader model.");
        DxbcDeclarationState state = new();
        for (int pos = 2; pos < words.Length;)
        {
            uint token = words[pos], op = token & 0x7ffu;
            uint length = op == DxbcOpcode.CustomData && pos + 1 < words.Length
                ? words[pos + 1] : (token >> 24) & 127;
            if (length == 0 || length > words.Length - pos)
                throw new InvalidDataException("Malformed DXBC instruction.");
            var instruction = words.Slice(pos, (int)length);
            pos += (int)length;
            if (op is not (DxbcOpcode.DclResource or DxbcOpcode.DclResourceRaw or DxbcOpcode.DclResourceStructured
                or DxbcOpcode.DclSampler or DxbcOpcode.DclConstantBuffer or DxbcOpcode.DclUavRaw
                or DxbcOpcode.DclUavStructured or DxbcOpcode.DclUavTyped or DxbcOpcode.DclThreadGroup)) continue;
            int cursor = 1;
            while ((instruction[cursor - 1] & 0x80000000u) != 0)
            {
                if (cursor >= instruction.Length)
                    throw new InvalidDataException("Truncated DXBC extended declaration.");
                cursor++;
            }
            var scratch = ArrayPool<uint>.Shared.Rent(instruction.Length);
            try
            {
                instruction.CopyTo(scratch);
                DxbcDeclarationParser.ParseDeclaration(op, (token >> 11) & 0x1fffu,
                    scratch, cursor, instruction.Length, state, major, minor);
            }
            finally { ArrayPool<uint>.Shared.Return(scratch); }
        }
        return state;
    }
}
