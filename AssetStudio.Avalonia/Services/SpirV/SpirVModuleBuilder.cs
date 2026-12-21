using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Text;

namespace AssetStudio.Avalonia.Services.SpirV;

/// <summary>
/// Allocation-conscious, section-buffered SPIR-V binary module builder with fixed-arity zero-allocation
/// instruction emission, stackalloc UTF-8 string encoding, and deduplicated type/constant interning.
/// </summary>
internal sealed class SpirVModuleBuilder
{
    private const int StackStringBufferBytes = 256;

    private uint _nextId = 1u;
    private uint _spirvVersion;
    private readonly uint _generatorMagic;

    private readonly HashSet<uint> _capabilitySet = new();
    private readonly HashSet<string> _extensionSet = new(StringComparer.Ordinal);

    private readonly Dictionary<(uint StorageClass, uint Pointee), uint> _pointerTypes = new();
    private readonly Dictionary<(uint ElementType, uint Length, uint ArrayStride), uint> _arrayTypes = new();
    private readonly Dictionary<(uint ElementType, uint ArrayStride), uint> _runtimeArrayTypes = new();
    private readonly Dictionary<(uint SampledType, uint Dim, uint Depth, uint Arrayed, uint Ms, uint Sampled, uint Format), uint> _imageTypes = new();
    private readonly Dictionary<uint, uint> _sampledImageTypes = new();
    private readonly Dictionary<(uint ComponentType, uint ComponentCount), uint> _vectorTypes = new();
    private readonly Dictionary<uint, uint> _constU32 = new();
    private readonly Dictionary<int, uint> _constS32 = new();
    private readonly Dictionary<uint, uint> _constF32Bits = new();

    private uint _tVoid;
    private uint _tBool;
    private uint _tInt;
    private uint _tUint;
    private uint _tFloat;
    private uint _tSampler;

    internal SpirVModuleBuilder(uint initialVersion = SpirVConstants.Version10, uint generatorMagic = 0u)
    {
        _spirvVersion = initialVersion;
        _generatorMagic = generatorMagic;
    }

    internal List<uint> Capabilities { get; } = new(16);
    internal List<uint> Extensions { get; } = new(8);
    internal List<uint> ExtImports { get; } = new(8);
    internal List<uint> MemoryModel { get; } = new(4);
    internal List<uint> EntryPoints { get; } = new(16);
    internal List<uint> ExecutionModes { get; } = new(16);
    internal List<uint> Debug { get; } = new(32);
    internal List<uint> Annotations { get; } = new(64);
    internal List<uint> Types { get; } = new(128);
    internal List<uint> Subroutines { get; } = new(0);
    internal List<uint> FunctionVars { get; } = new(32);
    internal List<uint> FunctionBody { get; } = new(256);

    internal uint Version => _spirvVersion;
    internal uint NextId => _nextId;

    internal uint AllocId() => _nextId++;

    internal void RequireVersion(uint version)
    {
        if (version > _spirvVersion)
        {
            _spirvVersion = version;
        }
    }

    internal bool HasCapability(uint capability) => _capabilitySet.Contains(capability);

    internal void AddCapability(uint capability)
    {
        if (_capabilitySet.Add(capability))
        {
            Emit(Capabilities, SpirVOp.Capability, capability);
        }
    }

    internal bool HasExtension(string extension) => _extensionSet.Contains(extension);

    internal void AddExtension(string extension)
    {
        ArgumentNullException.ThrowIfNull(extension);
        if (_extensionSet.Contains(extension)) return;
        int wordCount = GetEncodedStringWordCount(extension);
        uint header = EncodeInstructionHeader(1L + wordCount, SpirVOp.Extension);
        _extensionSet.Add(extension);
        Extensions.Add(header);
        EncodeStringInto(Extensions, extension);
    }

    internal void EmitMemoryModel(
        uint addressingModel = SpirVAddressingModel.Logical,
        uint memoryModel = SpirVMemoryModel.Glsl450)
    {
        Emit(MemoryModel, SpirVOp.MemoryModel, addressingModel, memoryModel);
    }

    internal uint EmitExtInstImport(string name)
    {
        uint id = AllocId();
        EmitExtInstImport(id, name);
        return id;
    }

    internal void EmitExtInstImport(uint resultId, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        int nameWords = GetEncodedStringWordCount(name);
        uint header = EncodeInstructionHeader(2L + nameWords, SpirVOp.ExtInstImport);
        ExtImports.Add(header);
        ExtImports.Add(resultId);
        EncodeStringInto(ExtImports, name);
    }

    internal void EmitEntryPoint(uint executionModel, uint functionId, string name, List<uint> interfaces)
    {
        ArgumentNullException.ThrowIfNull(interfaces);
        EmitEntryPoint(executionModel, functionId, name, CollectionsMarshal.AsSpan(interfaces));
    }

    internal void EmitEntryPoint(uint executionModel, uint functionId, string name, ReadOnlySpan<uint> interfaces)
    {
        ArgumentNullException.ThrowIfNull(name);
        int nameWords = GetEncodedStringWordCount(name);
        uint header = EncodeInstructionHeader(3L + nameWords + interfaces.Length, SpirVOp.EntryPoint);
        EntryPoints.Add(header);
        EntryPoints.Add(executionModel);
        EntryPoints.Add(functionId);
        EncodeStringInto(EntryPoints, name);
        for (int i = 0; i < interfaces.Length; i++)
        {
            EntryPoints.Add(interfaces[i]);
        }
    }

    internal void EmitExecutionMode(uint entryPointId, uint mode) =>
        Emit(ExecutionModes, SpirVOp.ExecutionMode, entryPointId, mode);

    internal void EmitExecutionMode(uint entryPointId, uint mode, uint literal0) =>
        Emit(ExecutionModes, SpirVOp.ExecutionMode, entryPointId, mode, literal0);

    internal void EmitExecutionMode(uint entryPointId, uint mode, uint literal0, uint literal1, uint literal2) =>
        Emit(ExecutionModes, SpirVOp.ExecutionMode, entryPointId, mode, literal0, literal1, literal2);

    internal void EmitExecutionMode(uint entryPointId, uint mode, ReadOnlySpan<uint> literals)
    {
        uint header = EncodeInstructionHeader(3L + literals.Length, SpirVOp.ExecutionMode);
        ExecutionModes.Add(header);
        ExecutionModes.Add(entryPointId);
        ExecutionModes.Add(mode);
        for (int i = 0; i < literals.Length; i++)
        {
            ExecutionModes.Add(literals[i]);
        }
    }

    internal void EmitName(uint targetId, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        int nameWords = GetEncodedStringWordCount(name);
        uint header = EncodeInstructionHeader(2L + nameWords, SpirVOp.Name);
        Debug.Add(header);
        Debug.Add(targetId);
        EncodeStringInto(Debug, name);
    }

    internal void EmitMemberName(uint structTypeId, uint memberIndex, string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        int nameWords = GetEncodedStringWordCount(name);
        uint header = EncodeInstructionHeader(3L + nameWords, SpirVOp.MemberName);
        Debug.Add(header);
        Debug.Add(structTypeId);
        Debug.Add(memberIndex);
        EncodeStringInto(Debug, name);
    }

    internal void Decorate(uint targetId, uint decoration) =>
        Emit(Annotations, SpirVOp.Decorate, targetId, decoration);

    internal void Decorate(uint targetId, uint decoration, uint literal0) =>
        Emit(Annotations, SpirVOp.Decorate, targetId, decoration, literal0);

    internal void Decorate(uint targetId, uint decoration, uint literal0, uint literal1) =>
        Emit(Annotations, SpirVOp.Decorate, targetId, decoration, literal0, literal1);

    internal void Decorate(uint targetId, uint decoration, ReadOnlySpan<uint> literals)
    {
        uint header = EncodeInstructionHeader(3L + literals.Length, SpirVOp.Decorate);
        Annotations.Add(header);
        Annotations.Add(targetId);
        Annotations.Add(decoration);
        for (int i = 0; i < literals.Length; i++)
        {
            Annotations.Add(literals[i]);
        }
    }

    internal void MemberDecorate(uint structTypeId, uint memberIndex, uint decoration) =>
        Emit(Annotations, SpirVOp.MemberDecorate, structTypeId, memberIndex, decoration);

    internal void MemberDecorate(uint structTypeId, uint memberIndex, uint decoration, uint literal0) =>
        Emit(Annotations, SpirVOp.MemberDecorate, structTypeId, memberIndex, decoration, literal0);

    internal void MemberDecorate(uint structTypeId, uint memberIndex, uint decoration, ReadOnlySpan<uint> literals)
    {
        uint header = EncodeInstructionHeader(4L + literals.Length, SpirVOp.MemberDecorate);
        Annotations.Add(header);
        Annotations.Add(structTypeId);
        Annotations.Add(memberIndex);
        Annotations.Add(decoration);
        for (int i = 0; i < literals.Length; i++)
        {
            Annotations.Add(literals[i]);
        }
    }

    internal static void Emit(List<uint> target, uint opcode)
    {
        target.Add((1u << 16) | opcode);
    }

    internal static void Emit(List<uint> target, uint opcode, uint op0)
    {
        target.Add((2u << 16) | opcode);
        target.Add(op0);
    }

    internal static void Emit(List<uint> target, uint opcode, uint op0, uint op1)
    {
        target.Add((3u << 16) | opcode);
        target.Add(op0);
        target.Add(op1);
    }

    internal static void Emit(List<uint> target, uint opcode, uint op0, uint op1, uint op2)
    {
        target.Add((4u << 16) | opcode);
        target.Add(op0);
        target.Add(op1);
        target.Add(op2);
    }

    internal static void Emit(List<uint> target, uint opcode, uint op0, uint op1, uint op2, uint op3)
    {
        target.Add((5u << 16) | opcode);
        target.Add(op0);
        target.Add(op1);
        target.Add(op2);
        target.Add(op3);
    }

    internal static void Emit(List<uint> target, uint opcode, uint op0, uint op1, uint op2, uint op3, uint op4)
    {
        target.Add((6u << 16) | opcode);
        target.Add(op0);
        target.Add(op1);
        target.Add(op2);
        target.Add(op3);
        target.Add(op4);
    }

    internal static void Emit(List<uint> target, uint opcode, uint op0, uint op1, uint op2, uint op3, uint op4, uint op5)
    {
        target.Add((7u << 16) | opcode);
        target.Add(op0);
        target.Add(op1);
        target.Add(op2);
        target.Add(op3);
        target.Add(op4);
        target.Add(op5);
    }

    internal static void Emit(List<uint> target, uint opcode, uint op0, uint op1, uint op2, uint op3, uint op4, uint op5, uint op6)
    {
        target.Add((8u << 16) | opcode);
        target.Add(op0);
        target.Add(op1);
        target.Add(op2);
        target.Add(op3);
        target.Add(op4);
        target.Add(op5);
        target.Add(op6);
    }

    internal static void Emit(List<uint> target, uint opcode, uint op0, uint op1, uint op2, uint op3, uint op4, uint op5, uint op6, uint op7)
    {
        target.Add((9u << 16) | opcode);
        target.Add(op0);
        target.Add(op1);
        target.Add(op2);
        target.Add(op3);
        target.Add(op4);
        target.Add(op5);
        target.Add(op6);
        target.Add(op7);
    }

    internal static void Emit(List<uint> target, uint opcode, ReadOnlySpan<uint> operands)
    {
        target.Add(EncodeInstructionHeader(1L + operands.Length, opcode));
        for (int i = 0; i < operands.Length; i++)
        {
            target.Add(operands[i]);
        }
    }

    internal static void EmitPrefixed(List<uint> target, uint opcode, uint op0, ReadOnlySpan<uint> tail)
    {
        target.Add(EncodeInstructionHeader(2L + tail.Length, opcode));
        target.Add(op0);
        for (int i = 0; i < tail.Length; i++)
        {
            target.Add(tail[i]);
        }
    }

    internal static void EmitPrefixed(List<uint> target, uint opcode, uint op0, uint op1, ReadOnlySpan<uint> tail)
    {
        target.Add(EncodeInstructionHeader(3L + tail.Length, opcode));
        target.Add(op0);
        target.Add(op1);
        for (int i = 0; i < tail.Length; i++)
        {
            target.Add(tail[i]);
        }
    }

    internal static void EmitPrefixed(List<uint> target, uint opcode, uint op0, uint op1, uint op2, ReadOnlySpan<uint> tail)
    {
        target.Add(EncodeInstructionHeader(4L + tail.Length, opcode));
        target.Add(op0);
        target.Add(op1);
        target.Add(op2);
        for (int i = 0; i < tail.Length; i++)
        {
            target.Add(tail[i]);
        }
    }

    private static uint EncodeInstructionHeader(long wordCount, uint opcode)
    {
        if (wordCount <= 0 || wordCount > 0xFFFFL)
        {
            throw new InvalidOperationException(
                $"SPIR-V instruction opcode {opcode} requires {wordCount} words, exceeding the 16-bit SPIR-V instruction word-count limit (65535).");
        }
        if (opcode > 0xFFFFu)
        {
            throw new InvalidOperationException(
                $"SPIR-V instruction opcode {opcode} exceeds the 16-bit SPIR-V opcode range (0..65535).");
        }
        return ((uint)wordCount << 16) | opcode;
    }

    internal static uint[] Prepend(uint first, ReadOnlySpan<uint> tail)
    {
        var result = new uint[1 + tail.Length];
        result[0] = first;
        tail.CopyTo(result.AsSpan(1));
        return result;
    }

    internal static uint[] Prepend(uint first, uint second, ReadOnlySpan<uint> tail)
    {
        var result = new uint[2 + tail.Length];
        result[0] = first;
        result[1] = second;
        tail.CopyTo(result.AsSpan(2));
        return result;
    }

    internal static int GetEncodedStringWordCount(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return (Encoding.UTF8.GetByteCount(value) + 4) / 4;
    }

    /// <summary>
    /// Encodes a NUL-terminated UTF-8 SPIR-V literal string directly into <paramref name="target"/>
    /// using stack storage for typical symbol names to avoid temporary heap allocations.
    /// </summary>
    internal static int EncodeStringInto(List<uint> target, string value)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(value);

        int utf8ByteCount = Encoding.UTF8.GetByteCount(value);
        int wordCount = (utf8ByteCount + 4) / 4;
        int totalBytes = wordCount * 4;

        if (totalBytes <= StackStringBufferBytes)
        {
            Span<byte> buf = stackalloc byte[totalBytes];
            buf.Clear();
            Encoding.UTF8.GetBytes(value, buf);
            AppendLittleEndianWords(target, buf, wordCount);
        }
        else
        {
            byte[] rented = ArrayPool<byte>.Shared.Rent(totalBytes);
            try
            {
                Span<byte> buf = rented.AsSpan(0, totalBytes);
                buf.Clear();
                Encoding.UTF8.GetBytes(value, buf);
                AppendLittleEndianWords(target, buf, wordCount);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(rented);
            }
        }

        return wordCount;
    }

    /// <summary>
    /// Registers pre-declared 32-bit scalar type IDs so <see cref="ConstS32"/>, <see cref="ConstU32"/>,
    /// and <see cref="ConstF32Bits"/> reuse caller-owned core scalar types.
    /// </summary>
    internal void RegisterCoreScalarTypes(uint intTypeId, uint uintTypeId, uint floatTypeId)
    {
        if (intTypeId != 0) _tInt = intTypeId;
        if (uintTypeId != 0) _tUint = uintTypeId;
        if (floatTypeId != 0) _tFloat = floatTypeId;
    }

    internal uint GetVoidType()
    {
        if (_tVoid != 0) return _tVoid;
        _tVoid = AllocId();
        Emit(Types, SpirVOp.TypeVoid, _tVoid);
        return _tVoid;
    }

    internal uint GetBoolType()
    {
        if (_tBool != 0) return _tBool;
        _tBool = AllocId();
        Emit(Types, SpirVOp.TypeBool, _tBool);
        return _tBool;
    }

    internal uint GetIntType()
    {
        if (_tInt != 0) return _tInt;
        _tInt = AllocId();
        Emit(Types, SpirVOp.TypeInt, _tInt, 32u, 1u);
        return _tInt;
    }

    internal uint GetUintType()
    {
        if (_tUint != 0) return _tUint;
        _tUint = AllocId();
        Emit(Types, SpirVOp.TypeInt, _tUint, 32u, 0u);
        return _tUint;
    }

    internal uint GetFloatType()
    {
        if (_tFloat != 0) return _tFloat;
        _tFloat = AllocId();
        Emit(Types, SpirVOp.TypeFloat, _tFloat, 32u);
        return _tFloat;
    }

    internal uint GetSamplerType()
    {
        if (_tSampler != 0) return _tSampler;
        _tSampler = AllocId();
        Emit(Types, SpirVOp.TypeSampler, _tSampler);
        return _tSampler;
    }

    internal uint GetVectorType(uint componentType, uint componentCount)
    {
        var key = (componentType, componentCount);
        if (_vectorTypes.TryGetValue(key, out uint existing)) return existing;
        uint id = AllocId();
        Emit(Types, SpirVOp.TypeVector, id, componentType, componentCount);
        _vectorTypes[key] = id;
        return id;
    }

    internal uint GetPointerType(uint storageClass, uint pointeeType)
    {
        var key = (storageClass, pointeeType);
        if (_pointerTypes.TryGetValue(key, out uint existing)) return existing;
        uint id = AllocId();
        Emit(Types, SpirVOp.TypePointer, id, storageClass, pointeeType);
        _pointerTypes[key] = id;
        return id;
    }

    internal uint GetArrayType(uint elementType, uint length, uint arrayStride = 0u)
    {
        var key = (elementType, length, arrayStride);
        if (_arrayTypes.TryGetValue(key, out uint existing)) return existing;
        uint lengthConstId = ConstU32(length);
        uint id = AllocId();
        Emit(Types, SpirVOp.TypeArray, id, elementType, lengthConstId);
        if (arrayStride > 0u)
        {
            Decorate(id, SpirVDecoration.ArrayStride, arrayStride);
        }
        _arrayTypes[key] = id;
        return id;
    }

    internal uint GetRuntimeArrayType(uint elementType, uint arrayStride = 0u)
    {
        var key = (elementType, arrayStride);
        if (_runtimeArrayTypes.TryGetValue(key, out uint existing)) return existing;
        uint id = AllocId();
        Emit(Types, SpirVOp.TypeRuntimeArray, id, elementType);
        if (arrayStride > 0u)
        {
            Decorate(id, SpirVDecoration.ArrayStride, arrayStride);
        }
        _runtimeArrayTypes[key] = id;
        return id;
    }

    internal uint GetImageType(
        uint sampledType,
        uint dim,
        uint depth,
        uint arrayed,
        uint ms,
        uint sampled,
        uint format)
    {
        var key = (sampledType, dim, depth, arrayed, ms, sampled, format);
        if (_imageTypes.TryGetValue(key, out uint existing)) return existing;
        uint id = AllocId();
        Emit(Types, SpirVOp.TypeImage, id, sampledType, dim, depth, arrayed, ms, sampled, format);
        _imageTypes[key] = id;
        return id;
    }

    internal uint GetSampledImageType(uint imageType)
    {
        if (_sampledImageTypes.TryGetValue(imageType, out uint existing)) return existing;
        uint id = AllocId();
        Emit(Types, SpirVOp.TypeSampledImage, id, imageType);
        _sampledImageTypes[imageType] = id;
        return id;
    }

    internal uint ConstU32(uint value)
    {
        if (_constU32.TryGetValue(value, out uint id)) return id;
        uint uintType = GetUintType();
        id = AllocId();
        Emit(Types, SpirVOp.Constant, uintType, id, value);
        _constU32[value] = id;
        return id;
    }

    internal uint ConstS32(int value)
    {
        if (_constS32.TryGetValue(value, out uint id)) return id;
        uint intType = GetIntType();
        id = AllocId();
        Emit(Types, SpirVOp.Constant, intType, id, unchecked((uint)value));
        _constS32[value] = id;
        return id;
    }

    internal uint ConstF32(float value) => ConstF32Bits(BitConverter.SingleToUInt32Bits(value));

    internal uint ConstF32Bits(uint bits)
    {
        if (_constF32Bits.TryGetValue(bits, out uint id)) return id;
        uint floatType = GetFloatType();
        id = AllocId();
        Emit(Types, SpirVOp.Constant, floatType, id, bits);
        _constF32Bits[bits] = id;
        return id;
    }

    /// <summary>
    /// Serializes the exact 5-word SPIR-V header followed by all section buffers in specification order.
    /// </summary>
    internal byte[] BuildBytes()
    {
        int totalWords = checked(
            SpirVConstants.HeaderWordCount
            + Capabilities.Count
            + Extensions.Count
            + ExtImports.Count
            + MemoryModel.Count
            + EntryPoints.Count
            + ExecutionModes.Count
            + Debug.Count
            + Annotations.Count
            + Types.Count
            + Subroutines.Count
            + FunctionVars.Count
            + FunctionBody.Count);

        byte[] bytes = new byte[checked(totalWords * sizeof(uint))];
        int wordCursor = 0;

        WriteWord(bytes, ref wordCursor, SpirVConstants.MagicNumber);
        WriteWord(bytes, ref wordCursor, _spirvVersion);
        WriteWord(bytes, ref wordCursor, _generatorMagic);
        WriteWord(bytes, ref wordCursor, _nextId);
        WriteWord(bytes, ref wordCursor, 0u);

        CopySection(bytes, ref wordCursor, Capabilities);
        CopySection(bytes, ref wordCursor, Extensions);
        CopySection(bytes, ref wordCursor, ExtImports);
        CopySection(bytes, ref wordCursor, MemoryModel);
        CopySection(bytes, ref wordCursor, EntryPoints);
        CopySection(bytes, ref wordCursor, ExecutionModes);
        CopySection(bytes, ref wordCursor, Debug);
        CopySection(bytes, ref wordCursor, Annotations);
        CopySection(bytes, ref wordCursor, Types);
        CopySection(bytes, ref wordCursor, Subroutines);
        CopySection(bytes, ref wordCursor, FunctionVars);
        CopySection(bytes, ref wordCursor, FunctionBody);

        return bytes;
    }

    /// <summary>
    /// Serializes the SPIR-V module wrapping <see cref="FunctionVars"/> and <see cref="FunctionBody"/>
    /// inside an entry-point <c>OpFunction</c> / <c>OpLabel</c> / <c>OpFunctionEnd</c> envelope.
    /// </summary>
    internal byte[] BuildBytes(uint mainReturnTypeId, uint mainFunctionId, uint mainFunctionTypeId, uint? entryLabelId = null)
    {
        uint labelId = entryLabelId ?? _nextId;
        uint bound = entryLabelId.HasValue ? Math.Max(_nextId, checked(labelId + 1u)) : checked(_nextId + 1u);

        // OpFunction (5 words) + OpLabel (2 words) + OpFunctionEnd (1 word) = 8 framing words
        const int mainEnvelopeWords = 8;
        int totalWords = checked(
            SpirVConstants.HeaderWordCount
            + Capabilities.Count
            + Extensions.Count
            + ExtImports.Count
            + MemoryModel.Count
            + EntryPoints.Count
            + ExecutionModes.Count
            + Debug.Count
            + Annotations.Count
            + Types.Count
            + Subroutines.Count
            + mainEnvelopeWords
            + FunctionVars.Count
            + FunctionBody.Count);

        byte[] bytes = new byte[checked(totalWords * sizeof(uint))];
        int wordCursor = 0;

        WriteWord(bytes, ref wordCursor, SpirVConstants.MagicNumber);
        WriteWord(bytes, ref wordCursor, _spirvVersion);
        WriteWord(bytes, ref wordCursor, _generatorMagic);
        WriteWord(bytes, ref wordCursor, bound);
        WriteWord(bytes, ref wordCursor, 0u);

        CopySection(bytes, ref wordCursor, Capabilities);
        CopySection(bytes, ref wordCursor, Extensions);
        CopySection(bytes, ref wordCursor, ExtImports);
        CopySection(bytes, ref wordCursor, MemoryModel);
        CopySection(bytes, ref wordCursor, EntryPoints);
        CopySection(bytes, ref wordCursor, ExecutionModes);
        CopySection(bytes, ref wordCursor, Debug);
        CopySection(bytes, ref wordCursor, Annotations);
        CopySection(bytes, ref wordCursor, Types);
        CopySection(bytes, ref wordCursor, Subroutines);

        WriteWord(bytes, ref wordCursor, (5u << 16) | SpirVOp.Function);
        WriteWord(bytes, ref wordCursor, mainReturnTypeId);
        WriteWord(bytes, ref wordCursor, mainFunctionId);
        WriteWord(bytes, ref wordCursor, SpirVFunctionControl.None);
        WriteWord(bytes, ref wordCursor, mainFunctionTypeId);

        WriteWord(bytes, ref wordCursor, (2u << 16) | SpirVOp.Label);
        WriteWord(bytes, ref wordCursor, labelId);

        CopySection(bytes, ref wordCursor, FunctionVars);
        CopySection(bytes, ref wordCursor, FunctionBody);

        WriteWord(bytes, ref wordCursor, (1u << 16) | SpirVOp.FunctionEnd);

        return bytes;
    }

    private static void AppendLittleEndianWords(List<uint> target, ReadOnlySpan<byte> buf, int wordCount)
    {
        for (int i = 0; i < wordCount; i++)
        {
            target.Add(BinaryPrimitives.ReadUInt32LittleEndian(buf.Slice(i * 4, 4)));
        }
    }

    private static void WriteWord(byte[] destination, ref int wordCursor, uint word)
    {
        BinaryPrimitives.WriteUInt32LittleEndian(destination.AsSpan(wordCursor * sizeof(uint), sizeof(uint)), word);
        wordCursor++;
    }

    private static void CopySection(byte[] destination, ref int wordCursor, List<uint> section)
    {
        int count = section.Count;
        if (count == 0) return;

        ReadOnlySpan<uint> src = CollectionsMarshal.AsSpan(section);
        if (BitConverter.IsLittleEndian)
        {
            MemoryMarshal.AsBytes(src).CopyTo(destination.AsSpan(wordCursor * sizeof(uint)));
            wordCursor += count;
        }
        else
        {
            for (int i = 0; i < count; i++)
            {
                WriteWord(destination, ref wordCursor, src[i]);
            }
        }
    }
}
