using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace AssetStudio.Avalonia.Services.Dxil;

internal enum LlvmTypeKind
{
    Void,
    Half,
    Float,
    Double,
    Label,
    Metadata,
    Integer,
    Pointer,
    Array,
    Vector,
    Struct,
    OpaqueStruct,
    Function,
    Other
}

internal sealed class LlvmType
{
    public LlvmTypeKind Kind { get; init; }
    public int BitWidth { get; init; }
    public ulong ElementCount { get; init; }
    public int ElementTypeId { get; init; } = -1;
    public int AddressSpace { get; init; }
    public string Name { get; init; } = string.Empty;
    public bool IsPacked { get; init; }
    public bool IsVarArg { get; init; }
    public int ReturnTypeId { get; init; } = -1;
    public int[] MemberTypeIds { get; init; } = [];
}

internal enum LlvmValueKind
{
    Placeholder,
    GlobalVar,
    Function,
    Alias,
    Argument,
    ConstantNull,
    ConstantUndef,
    ConstantInt,
    ConstantFloat,
    ConstantAggregate,
    ConstantData,
    ConstantString,
    ConstantExpr,
    Instruction
}

internal class LlvmValue
{
    public int Id { get; set; }
    public LlvmValueKind Kind { get; init; }
    public int TypeId { get; set; } = -1;
    public string Name { get; set; } = string.Empty;
}

internal sealed class LlvmConstantInt : LlvmValue
{
    public long SignedValue { get; init; }
    public ulong UnsignedValue => unchecked((ulong)SignedValue);
}

internal sealed class LlvmConstantFloat : LlvmValue
{
    public ulong RawBits { get; init; }
    public float AsFloat32 => BitConverter.UInt32BitsToSingle(unchecked((uint)RawBits));
    public double AsFloat64 => BitConverter.UInt64BitsToDouble(RawBits);
    public Half AsFloat16 => BitConverter.UInt16BitsToHalf(unchecked((ushort)RawBits));
}

internal sealed class LlvmConstantAggregate : LlvmValue
{
    public int[] ElementValueIds { get; init; } = [];
}

internal sealed class LlvmConstantData : LlvmValue
{
    public ulong[] Elements { get; init; } = [];
}

internal sealed class LlvmConstantString : LlvmValue
{
    public byte[] Bytes { get; init; } = [];
    public string Text => Encoding.UTF8.GetString(Bytes).TrimEnd('\0');
}

internal sealed class LlvmConstantExpr : LlvmValue
{
    public uint ExprKind { get; init; }
    public uint SubOpcode { get; init; }
    public int[] OperandValueIds { get; init; } = [];
}

internal sealed class LlvmGlobalVar : LlvmValue
{
    public int PointeeTypeId { get; init; } = -1;
    public bool IsConstant { get; init; }
    public int AddressSpace { get; init; }
    public int InitializerValueId { get; init; } = -1;
}

internal sealed class LlvmFunction : LlvmValue
{
    public int FunctionTypeId { get; init; } = -1;
    public bool IsDeclaration { get; init; }
    public List<LlvmValue> LocalValues { get; } = [];
    public List<LlvmBasicBlock> BasicBlocks { get; } = [];
}

internal sealed class LlvmBasicBlock
{
    public int Index { get; init; }
    public string Name { get; set; } = string.Empty;
    public List<LlvmInstruction> Instructions { get; } = [];
}

internal enum LlvmInstKind
{
    BinOp,
    Cast,
    Gep,
    Select,
    ExtractElement,
    InsertElement,
    ShuffleVector,
    Cmp,
    Ret,
    Br,
    Switch,
    Unreachable,
    Phi,
    Alloca,
    Load,
    Store,
    ExtractValue,
    InsertValue,
    Call,
    Fence,
    AtomicRmw,
    CmpXchg
}

internal sealed class LlvmInstruction : LlvmValue
{
    public LlvmInstKind InstKind { get; init; }
    public uint SubOpcode { get; init; }
    public uint Flags { get; init; }
    public int CalleeValueId { get; init; } = -1;
    public int[] OperandValueIds { get; init; } = [];
    public int[] Indices { get; init; } = [];
    public int[] TargetBlocks { get; init; } = [];
    public (int ValueId, int BlockIndex)[] PhiIncoming { get; init; } = [];
    public (long CaseValue, int BlockIndex)[] SwitchCases { get; init; } = [];
    public int ExplicitTypeId { get; init; } = -1;
    public int Align { get; init; }
    public bool IsVolatile { get; init; }
    public bool IsConditional { get; init; }
}

internal enum LlvmMetadataKind
{
    Null,
    String,
    Value,
    Node,
    DistinctNode,
    Other
}

internal sealed class LlvmMetadata
{
    public LlvmMetadataKind Kind { get; init; }
    public string StringValue { get; init; } = string.Empty;
    public int ValueTypeId { get; init; } = -1;
    public int ValueId { get; init; } = -1;
    public int[] Operands { get; init; } = [];
}

internal sealed class LlvmModule
{
    public int Version { get; set; }
    public string TargetTriple { get; set; } = string.Empty;
    public string DataLayout { get; set; } = string.Empty;
    public List<LlvmType> Types { get; } = [];
    public List<LlvmValue> Values { get; } = [];
    public List<LlvmGlobalVar> Globals { get; } = [];
    public List<LlvmFunction> Functions { get; } = [];
    public List<LlvmMetadata> Metadata { get; } = [];
    public Dictionary<string, int[]> NamedMetadata { get; } = new(StringComparer.Ordinal);

    internal LlvmType GetType(int typeId)
    {
        if ((uint)typeId >= (uint)Types.Count)
        {
            throw new InvalidDataException($"LLVM bitcode type ID {typeId} out of range [0, {Types.Count}).");
        }
        return Types[typeId];
    }

    internal LlvmValue GetGlobalValue(int valueId)
    {
        if ((uint)valueId >= (uint)Values.Count)
        {
            throw new InvalidDataException($"LLVM bitcode value ID {valueId} out of range [0, {Values.Count}).");
        }
        return Values[valueId];
    }

    internal LlvmMetadata? GetMetadata(int mdId)
    {
        if (mdId < 0)
        {
            return null;
        }
        if ((uint)mdId >= (uint)Metadata.Count)
        {
            throw new InvalidDataException($"LLVM bitcode metadata ID {mdId} out of range [0, {Metadata.Count}).");
        }
        return Metadata[mdId];
    }
}

/// <summary>
/// Bounds-checked pure-C# LLVM 3.7 Bitstream and Bitcode IR Reader for DXIL.
/// Supports VBR, Fixed, Char6, Array, Blob, BLOCKINFO abbreviations, TYPE_BLOCK_ID_NEW,
/// CONSTANTS_BLOCK, MODULE_BLOCK, FUNCTION_BLOCK, METADATA_BLOCK, and VALUE_SYMTAB_BLOCK.
/// </summary>
internal static class LlvmBitcodeReader
{
    private const uint RawBitcodeMagic = 0xDEC04342u;
    private const uint BitcodeWrapperMagic = 0x0B17C0DEu;

    private const uint BlockInfoBlockId = 0;
    private const uint ModuleBlockId = 8;
    private const uint ParamAttrBlockId = 9;
    private const uint ParamAttrGroupBlockId = 10;
    private const uint ConstantsBlockId = 11;
    private const uint FunctionBlockId = 12;
    private const uint ValueSymtabBlockId = 14;
    private const uint MetadataBlockId = 15;
    private const uint MetadataAttachmentBlockId = 16;
    private const uint TypeBlockIdNew = 17;
    private const uint UseListBlockId = 18;

    private const uint EndBlockId = 0;
    private const uint EnterSubBlockId = 1;
    private const uint DefineAbbrevId = 2;
    private const uint UnabbrevRecordId = 3;

    private const string Char6Alphabet = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJKLMNOPQRSTUVWXYZ0123456789._";
    private const int MaxBasicBlocksPerFunction = 65_536;
    private const int MaxRecordOperands = 262_144;

    private static int SafeToInt32(ulong value, string context) =>
        value <= int.MaxValue
            ? (int)value
            : throw new InvalidDataException($"LLVM bitcode {context} value {value} exceeds signed 32-bit range.");

    private static int SafeToInt32(long value, string context) =>
        value is >= int.MinValue and <= int.MaxValue
            ? (int)value
            : throw new InvalidDataException($"LLVM bitcode {context} value {value} exceeds signed 32-bit range.");

    private static uint SafeToUInt32(ulong value, string context) =>
        value <= uint.MaxValue
            ? (uint)value
            : throw new InvalidDataException($"LLVM bitcode {context} value {value} exceeds unsigned 32-bit range.");

    private static int SafeSubInt32(int left, long right, string context)
    {
        long diff = (long)left - right;
        if (diff is < int.MinValue or > int.MaxValue)
        {
            throw new InvalidDataException($"LLVM bitcode {context} relative value ID overflowed ({left} - {right}).");
        }
        return (int)diff;
    }

    private static long SafeAddBitOffset(long bitPos, uint words, string context)
    {
        long delta = (long)words * 32L;
        if (bitPos > long.MaxValue - delta)
        {
            throw new InvalidDataException($"LLVM bitcode {context} block end bit overflow.");
        }
        return bitPos + delta;
    }

    internal static LlvmModule Read(ReadOnlySpan<byte> bitcodeBytes)
    {
        if (bitcodeBytes.Length < 4)
        {
            throw new InvalidDataException($"Truncated LLVM bitcode payload ({bitcodeBytes.Length} bytes).");
        }

        ReadOnlySpan<byte> payload = bitcodeBytes;
        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        if (magic == BitcodeWrapperMagic)
        {
            if (payload.Length < 20)
            {
                throw new InvalidDataException("Truncated LLVM bitcode wrapper header.");
            }
            uint offset = BinaryPrimitives.ReadUInt32LittleEndian(payload[8..]);
            uint size = BinaryPrimitives.ReadUInt32LittleEndian(payload[12..]);
            if (offset < 20 || size < 4 || (ulong)offset + size > (ulong)payload.Length)
            {
                throw new InvalidDataException($"Invalid LLVM bitcode wrapper slice (offset={offset}, size={size}, total={payload.Length}).");
            }
            payload = payload.Slice((int)offset, (int)size);
            magic = BinaryPrimitives.ReadUInt32LittleEndian(payload);
        }

        if (magic != RawBitcodeMagic)
        {
            throw new InvalidDataException($"Invalid LLVM bitcode magic 0x{magic:X8} (expected 0x{RawBitcodeMagic:X8}).");
        }

        var reader = new BitstreamReader(payload[4..]);
        var module = new LlvmModule();
        var blockInfoAbbrevs = new Dictionary<uint, List<AbbrevDef>>();
        bool foundModule = false;

        while (!reader.AtEnd)
        {
            uint entry = (uint)reader.ReadFixed(2);
            if (entry != EnterSubBlockId)
            {
                throw new InvalidDataException($"Unexpected top-level LLVM bitstream entry {entry} (expected ENTER_SUBBLOCK).");
            }

            uint blockId = (uint)reader.ReadVbr(8);
            int abbrevWidth = (int)reader.ReadVbr(4);
            reader.AlignTo32();
            uint blockWords = (uint)reader.ReadFixed(32);
            long blockEndBit = SafeAddBitOffset(reader.BitPosition, blockWords, "top-level");
            if (abbrevWidth < 2 || abbrevWidth > 32 || blockEndBit > reader.TotalBits)
            {
                throw new InvalidDataException($"Invalid LLVM top-level subblock {blockId} (abbrevWidth={abbrevWidth}, words={blockWords}).");
            }

            if (blockId == ModuleBlockId)
            {
                if (foundModule)
                {
                    throw new NotSupportedException("Multiple LLVM MODULE_BLOCK sections in a single DXIL bitcode stream are not supported.");
                }
                foundModule = true;
                ParseModuleBlock(ref reader, abbrevWidth, blockEndBit, blockInfoAbbrevs, module);
            }
            else if (blockId == BlockInfoBlockId)
            {
                ParseBlockInfoBlock(ref reader, abbrevWidth, blockEndBit, blockInfoAbbrevs);
            }
            else
            {
                reader.SeekBit(blockEndBit);
            }
        }

        if (!foundModule)
        {
            throw new InvalidDataException("LLVM bitcode stream did not contain a MODULE_BLOCK.");
        }

        return module;
    }

    private static void ParseBlockInfoBlock(
        ref BitstreamReader reader,
        int abbrevWidth,
        long blockEndBit,
        Dictionary<uint, List<AbbrevDef>> blockInfoAbbrevs)
    {
        uint currentBid = uint.MaxValue;
        var localAbbrevs = new List<AbbrevDef>();
        var ops = new List<ulong>(32);

        while (reader.BitPosition < blockEndBit)
        {
            uint id = (uint)reader.ReadFixed(abbrevWidth);
            if (id == EndBlockId)
            {
                reader.AlignTo32();
                return;
            }
            if (id == EnterSubBlockId)
            {
                SkipSubBlock(ref reader, blockEndBit);
                continue;
            }
            if (id == DefineAbbrevId)
            {
                var abbrev = ReadAbbrevDef(ref reader);
                if (currentBid == uint.MaxValue)
                {
                    throw new InvalidDataException("LLVM BLOCKINFO DEFINE_ABBREV appeared before SETBID.");
                }
                if (!blockInfoAbbrevs.TryGetValue(currentBid, out var list))
                {
                    list = [];
                    blockInfoAbbrevs[currentBid] = list;
                }
                list.Add(abbrev);
                continue;
            }

            uint code = ReadRecord(ref reader, id, null, localAbbrevs, ops, out _);
            if (code == 1) // BLOCKINFO_CODE_SETBID
            {
                if (ops.Count < 1)
                {
                    throw new InvalidDataException("LLVM BLOCKINFO SETBID missing block ID.");
                }
                currentBid = (uint)ops[0];
            }
        }

        throw new InvalidDataException("Unterminated LLVM BLOCKINFO block.");
    }

    private static void ParseModuleBlock(
        ref BitstreamReader reader,
        int abbrevWidth,
        long blockEndBit,
        Dictionary<uint, List<AbbrevDef>> blockInfoAbbrevs,
        LlvmModule module)
    {
        blockInfoAbbrevs.TryGetValue(ModuleBlockId, out var biAbbrevs);
        var localAbbrevs = new List<AbbrevDef>();
        var ops = new List<ulong>(64);
        var functionBodyQueue = new Queue<LlvmFunction>();

        while (reader.BitPosition < blockEndBit)
        {
            uint id = (uint)reader.ReadFixed(abbrevWidth);
            if (id == EndBlockId)
            {
                reader.AlignTo32();
                return;
            }
            if (id == DefineAbbrevId)
            {
                localAbbrevs.Add(ReadAbbrevDef(ref reader));
                continue;
            }
            if (id == EnterSubBlockId)
            {
                EnterSubBlock(ref reader, blockEndBit, out uint subId, out int subAbbrevWidth, out long subEndBit);
                switch (subId)
                {
                    case BlockInfoBlockId:
                        ParseBlockInfoBlock(ref reader, subAbbrevWidth, subEndBit, blockInfoAbbrevs);
                        blockInfoAbbrevs.TryGetValue(ModuleBlockId, out biAbbrevs);
                        break;
                    case TypeBlockIdNew:
                        ParseTypeBlock(ref reader, subAbbrevWidth, subEndBit, blockInfoAbbrevs, module);
                        break;
                    case ConstantsBlockId:
                        ParseConstantsBlock(ref reader, subAbbrevWidth, subEndBit, blockInfoAbbrevs, module, module.Values);
                        break;
                    case ValueSymtabBlockId:
                        ParseValueSymtabBlock(ref reader, subAbbrevWidth, subEndBit, blockInfoAbbrevs, module.Values, null);
                        break;
                    case MetadataBlockId:
                        ParseMetadataBlock(ref reader, subAbbrevWidth, subEndBit, blockInfoAbbrevs, module);
                        break;
                    case FunctionBlockId:
                        if (functionBodyQueue.Count == 0)
                        {
                            throw new InvalidDataException("LLVM FUNCTION_BLOCK encountered without a matching function definition.");
                        }
                        var fn = functionBodyQueue.Dequeue();
                        ParseFunctionBlock(ref reader, subAbbrevWidth, subEndBit, blockInfoAbbrevs, module, fn);
                        break;
                    case ParamAttrBlockId:
                    case ParamAttrGroupBlockId:
                    case MetadataAttachmentBlockId:
                    case UseListBlockId:
                    default:
                        reader.SeekBit(subEndBit);
                        break;
                }
                continue;
            }

            uint code = ReadRecord(ref reader, id, biAbbrevs, localAbbrevs, ops, out byte[]? blob);
            switch (code)
            {
                case 1: // MODULE_CODE_VERSION
                    if (ops.Count >= 1) module.Version = SafeToInt32(ops[0], "MODULE_CODE_VERSION");
                    break;
                case 2: // MODULE_CODE_TRIPLE
                    module.TargetTriple = ReadAsciiFromOpsOrBlob(ops, blob);
                    break;
                case 3: // MODULE_CODE_DATALAYOUT
                    module.DataLayout = ReadAsciiFromOpsOrBlob(ops, blob);
                    break;
                case 7: // MODULE_CODE_GLOBALVAR
                {
                    if (ops.Count < 2)
                    {
                        throw new InvalidDataException("Truncated LLVM MODULE_CODE_GLOBALVAR record.");
                    }
                    int rawTypeId = SafeToInt32(ops[0], "GLOBALVAR.typeId");
                    ulong flags = ops[1];
                    bool isConst = (flags & 1UL) != 0;
                    bool explicitType = (flags & 2UL) != 0;
                    int addrSpace;
                    int pointeeTypeId;
                    int ptrTypeId;
                    if (explicitType)
                    {
                        addrSpace = SafeToInt32(flags >> 2, "GLOBALVAR.addrSpace");
                        pointeeTypeId = rawTypeId;
                        ptrTypeId = EnsurePointerType(module, pointeeTypeId, addrSpace);
                    }
                    else
                    {
                        var ty = module.GetType(rawTypeId);
                        if (ty.Kind == LlvmTypeKind.Pointer)
                        {
                            ptrTypeId = rawTypeId;
                            pointeeTypeId = ty.ElementTypeId;
                            addrSpace = ty.AddressSpace;
                        }
                        else
                        {
                            addrSpace = SafeToInt32(flags >> 2, "GLOBALVAR.addrSpace");
                            pointeeTypeId = rawTypeId;
                            ptrTypeId = EnsurePointerType(module, pointeeTypeId, addrSpace);
                        }
                    }
                    int initId = ops.Count > 2 && ops[2] > 0 ? SafeToInt32(ops[2] - 1UL, "GLOBALVAR.initId") : -1;
                    var gv = new LlvmGlobalVar
                    {
                        Id = module.Values.Count,
                        Kind = LlvmValueKind.GlobalVar,
                        TypeId = ptrTypeId,
                        PointeeTypeId = pointeeTypeId,
                        IsConstant = isConst,
                        AddressSpace = addrSpace,
                        InitializerValueId = initId
                    };
                    module.Values.Add(gv);
                    module.Globals.Add(gv);
                    break;
                }
                case 8: // MODULE_CODE_FUNCTION
                {
                    if (ops.Count < 3)
                    {
                        throw new InvalidDataException("Truncated LLVM MODULE_CODE_FUNCTION record.");
                    }
                    int rawTypeId = SafeToInt32(ops[0], "FUNCTION.typeId");
                    var rawType = module.GetType(rawTypeId);
                    int fnTypeId;
                    int ptrTypeId;
                    if (rawType.Kind == LlvmTypeKind.Pointer)
                    {
                        ptrTypeId = rawTypeId;
                        fnTypeId = rawType.ElementTypeId;
                    }
                    else if (rawType.Kind == LlvmTypeKind.Function)
                    {
                        fnTypeId = rawTypeId;
                        ptrTypeId = EnsurePointerType(module, fnTypeId, 0);
                    }
                    else
                    {
                        throw new InvalidDataException($"LLVM function type ID {rawTypeId} is neither Function nor Pointer-to-Function ({rawType.Kind}).");
                    }
                    bool isProto = ops[2] != 0;
                    var fn = new LlvmFunction
                    {
                        Id = module.Values.Count,
                        Kind = LlvmValueKind.Function,
                        TypeId = ptrTypeId,
                        FunctionTypeId = fnTypeId,
                        IsDeclaration = isProto
                    };
                    module.Values.Add(fn);
                    module.Functions.Add(fn);
                    if (!isProto)
                    {
                        functionBodyQueue.Enqueue(fn);
                    }
                    break;
                }
                case 9: // MODULE_CODE_ALIAS
                {
                    int tyId = ops.Count > 0 ? SafeToInt32(ops[0], "ALIAS.typeId") : -1;
                    module.Values.Add(new LlvmValue
                    {
                        Id = module.Values.Count,
                        Kind = LlvmValueKind.Alias,
                        TypeId = tyId
                    });
                    break;
                }
            }
        }

        throw new InvalidDataException("Unterminated LLVM MODULE_BLOCK.");
    }

    private static void ParseTypeBlock(
        ref BitstreamReader reader,
        int abbrevWidth,
        long blockEndBit,
        Dictionary<uint, List<AbbrevDef>> blockInfoAbbrevs,
        LlvmModule module)
    {
        blockInfoAbbrevs.TryGetValue(TypeBlockIdNew, out var biAbbrevs);
        var localAbbrevs = new List<AbbrevDef>();
        var ops = new List<ulong>(32);
        string pendingStructName = string.Empty;

        while (reader.BitPosition < blockEndBit)
        {
            uint id = (uint)reader.ReadFixed(abbrevWidth);
            if (id == EndBlockId)
            {
                reader.AlignTo32();
                return;
            }
            if (id == DefineAbbrevId)
            {
                localAbbrevs.Add(ReadAbbrevDef(ref reader));
                continue;
            }
            if (id == EnterSubBlockId)
            {
                SkipSubBlock(ref reader, blockEndBit);
                continue;
            }

            uint code = ReadRecord(ref reader, id, biAbbrevs, localAbbrevs, ops, out byte[]? blob);
            switch (code)
            {
                case 1: // TYPE_CODE_NUMENTRY
                    break;
                case 2: // TYPE_CODE_VOID
                    module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Void });
                    break;
                case 3: // TYPE_CODE_FLOAT
                    module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Float, BitWidth = 32 });
                    break;
                case 4: // TYPE_CODE_DOUBLE
                    module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Double, BitWidth = 64 });
                    break;
                case 5: // TYPE_CODE_LABEL
                    module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Label });
                    break;
                case 6: // TYPE_CODE_OPAQUE
                    module.Types.Add(new LlvmType { Kind = LlvmTypeKind.OpaqueStruct, Name = pendingStructName });
                    pendingStructName = string.Empty;
                    break;
                case 7: // TYPE_CODE_INTEGER
                    if (ops.Count < 1) throw new InvalidDataException("Truncated TYPE_CODE_INTEGER.");
                    module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = SafeToInt32(ops[0], "TYPE_CODE_INTEGER.bitWidth") });
                    break;
                case 8: // TYPE_CODE_POINTER
                    if (ops.Count < 1) throw new InvalidDataException("Truncated TYPE_CODE_POINTER.");
                    module.Types.Add(new LlvmType
                    {
                        Kind = LlvmTypeKind.Pointer,
                        ElementTypeId = SafeToInt32(ops[0], "TYPE_CODE_POINTER.elemType"),
                        AddressSpace = ops.Count > 1 ? SafeToInt32(ops[1], "TYPE_CODE_POINTER.addrSpace") : 0
                    });
                    break;
                case 9: // TYPE_CODE_FUNCTION_OLD: [vararg, attrid, retType, paramTypes...]
                {
                    if (ops.Count < 3) throw new InvalidDataException("Truncated TYPE_CODE_FUNCTION_OLD.");
                    int[] paramTypes = new int[ops.Count - 3];
                    for (int i = 0; i < paramTypes.Length; i++) paramTypes[i] = SafeToInt32(ops[3 + i], "TYPE_CODE_FUNCTION_OLD.param");
                    module.Types.Add(new LlvmType
                    {
                        Kind = LlvmTypeKind.Function,
                        IsVarArg = ops[0] != 0,
                        ReturnTypeId = SafeToInt32(ops[2], "TYPE_CODE_FUNCTION_OLD.retType"),
                        MemberTypeIds = paramTypes
                    });
                    break;
                }
                case 10: // TYPE_CODE_HALF
                    module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Half, BitWidth = 16 });
                    break;
                case 11: // TYPE_CODE_ARRAY
                    if (ops.Count < 2) throw new InvalidDataException("Truncated TYPE_CODE_ARRAY.");
                    module.Types.Add(new LlvmType
                    {
                        Kind = LlvmTypeKind.Array,
                        ElementCount = ops[0],
                        ElementTypeId = SafeToInt32(ops[1], "TYPE_CODE_ARRAY.elemType")
                    });
                    break;
                case 12: // TYPE_CODE_VECTOR
                    if (ops.Count < 2) throw new InvalidDataException("Truncated TYPE_CODE_VECTOR.");
                    module.Types.Add(new LlvmType
                    {
                        Kind = LlvmTypeKind.Vector,
                        ElementCount = ops[0],
                        ElementTypeId = SafeToInt32(ops[1], "TYPE_CODE_VECTOR.elemType")
                    });
                    break;
                case 13: // X86_FP80
                case 14: // FP128
                case 15: // PPC_FP128
                case 17: // X86_MMX
                    module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Other });
                    break;
                case 16: // TYPE_CODE_METADATA
                    module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Metadata });
                    break;
                case 18: // TYPE_CODE_STRUCT_ANON
                {
                    if (ops.Count < 1) throw new InvalidDataException("Truncated TYPE_CODE_STRUCT_ANON.");
                    int[] fields = new int[ops.Count - 1];
                    for (int i = 0; i < fields.Length; i++) fields[i] = SafeToInt32(ops[1 + i], "TYPE_CODE_STRUCT_ANON.field");
                    module.Types.Add(new LlvmType
                    {
                        Kind = LlvmTypeKind.Struct,
                        IsPacked = ops[0] != 0,
                        MemberTypeIds = fields
                    });
                    break;
                }
                case 19: // TYPE_CODE_STRUCT_NAME
                    pendingStructName = ReadAsciiFromOpsOrBlob(ops, blob);
                    break;
                case 20: // TYPE_CODE_STRUCT_NAMED
                {
                    if (ops.Count < 1) throw new InvalidDataException("Truncated TYPE_CODE_STRUCT_NAMED.");
                    int[] fields = new int[ops.Count - 1];
                    for (int i = 0; i < fields.Length; i++) fields[i] = SafeToInt32(ops[1 + i], "TYPE_CODE_STRUCT_NAMED.field");
                    module.Types.Add(new LlvmType
                    {
                        Kind = LlvmTypeKind.Struct,
                        Name = pendingStructName,
                        IsPacked = ops[0] != 0,
                        MemberTypeIds = fields
                    });
                    pendingStructName = string.Empty;
                    break;
                }
                case 21: // TYPE_CODE_FUNCTION: [vararg, retType, paramTypes...]
                {
                    if (ops.Count < 2) throw new InvalidDataException("Truncated TYPE_CODE_FUNCTION.");
                    int[] paramTypes = new int[ops.Count - 2];
                    for (int i = 0; i < paramTypes.Length; i++) paramTypes[i] = SafeToInt32(ops[2 + i], "TYPE_CODE_FUNCTION.param");
                    module.Types.Add(new LlvmType
                    {
                        Kind = LlvmTypeKind.Function,
                        IsVarArg = ops[0] != 0,
                        ReturnTypeId = SafeToInt32(ops[1], "TYPE_CODE_FUNCTION.retType"),
                        MemberTypeIds = paramTypes
                    });
                    break;
                }
                default:
                    throw new NotSupportedException($"Unsupported LLVM 3.7 TYPE_BLOCK record code {code}.");
            }
        }

        throw new InvalidDataException("Unterminated LLVM TYPE_BLOCK.");
    }

    private static void ParseConstantsBlock(
        ref BitstreamReader reader,
        int abbrevWidth,
        long blockEndBit,
        Dictionary<uint, List<AbbrevDef>> blockInfoAbbrevs,
        LlvmModule module,
        List<LlvmValue> valueList)
    {
        blockInfoAbbrevs.TryGetValue(ConstantsBlockId, out var biAbbrevs);
        var localAbbrevs = new List<AbbrevDef>();
        var ops = new List<ulong>(32);
        int curTypeId = -1;

        while (reader.BitPosition < blockEndBit)
        {
            uint id = (uint)reader.ReadFixed(abbrevWidth);
            if (id == EndBlockId)
            {
                reader.AlignTo32();
                return;
            }
            if (id == DefineAbbrevId)
            {
                localAbbrevs.Add(ReadAbbrevDef(ref reader));
                continue;
            }
            if (id == EnterSubBlockId)
            {
                SkipSubBlock(ref reader, blockEndBit);
                continue;
            }

            uint code = ReadRecord(ref reader, id, biAbbrevs, localAbbrevs, ops, out byte[]? blob);
            if (code == 1) // CST_CODE_SETTYPE
            {
                if (ops.Count < 1) throw new InvalidDataException("Truncated CST_CODE_SETTYPE.");
                curTypeId = SafeToInt32(ops[0], "CST_CODE_SETTYPE");
                continue;
            }

            int valId = valueList.Count;
            LlvmValue val = code switch
            {
                2 => new LlvmValue { Id = valId, Kind = LlvmValueKind.ConstantNull, TypeId = curTypeId },
                3 => new LlvmValue { Id = valId, Kind = LlvmValueKind.ConstantUndef, TypeId = curTypeId },
                4 => new LlvmConstantInt
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantInt,
                    TypeId = curTypeId,
                    SignedValue = ops.Count > 0 ? DecodeSignRotated(ops[0]) : 0L
                },
                5 => new LlvmConstantInt
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantInt,
                    TypeId = curTypeId,
                    SignedValue = ops.Count > 0 ? DecodeSignRotated(ops[0]) : 0L
                },
                6 => new LlvmConstantFloat
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantFloat,
                    TypeId = curTypeId,
                    RawBits = ops.Count > 0 ? ops[0] : 0UL
                },
                7 => BuildAggregateConstant(valId, curTypeId, ops),
                8 => new LlvmConstantString
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantString,
                    TypeId = curTypeId,
                    Bytes = ReadBytesFromOpsOrBlob(ops, blob, appendNull: false)
                },
                9 => new LlvmConstantString
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantString,
                    TypeId = curTypeId,
                    Bytes = ReadBytesFromOpsOrBlob(ops, blob, appendNull: true)
                },
                10 => new LlvmConstantExpr
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantExpr,
                    TypeId = curTypeId,
                    ExprKind = 10,
                    SubOpcode = ops.Count > 0 ? (uint)ops[0] : 0u,
                    OperandValueIds = ops.Count >= 3 ? [SafeToInt32(ops[1], "CST_CE_BINOP.lhs"), SafeToInt32(ops[2], "CST_CE_BINOP.rhs")] : []
                },
                11 => new LlvmConstantExpr
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantExpr,
                    TypeId = curTypeId,
                    ExprKind = 11,
                    SubOpcode = ops.Count > 0 ? (uint)ops[0] : 0u,
                    OperandValueIds = ops.Count >= 3 ? [SafeToInt32(ops[2], "CST_CE_CAST.val")] : []
                },
                12 or 20 => BuildGepConstantExpr(valId, curTypeId, code, ops),
                13 => new LlvmConstantExpr
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantExpr,
                    TypeId = curTypeId,
                    ExprKind = 13,
                    OperandValueIds = ops.Count >= 3 ? [SafeToInt32(ops[0], "CST_CE_SELECT.op0"), SafeToInt32(ops[1], "CST_CE_SELECT.op1"), SafeToInt32(ops[2], "CST_CE_SELECT.op2")] : []
                },
                14 or 15 or 16 or 17 or 18 or 19 or 21 => new LlvmConstantExpr
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantExpr,
                    TypeId = curTypeId,
                    ExprKind = code,
                    OperandValueIds = CopyInts(ops, 0)
                },
                22 => new LlvmConstantData
                {
                    Id = valId,
                    Kind = LlvmValueKind.ConstantData,
                    TypeId = curTypeId,
                    Elements = ops.ToArray()
                },
                _ => throw new NotSupportedException($"Unsupported LLVM 3.7 CONSTANTS_BLOCK record code {code}.")
            };

            valueList.Add(val);
        }

        throw new InvalidDataException("Unterminated LLVM CONSTANTS_BLOCK.");
    }

    private static void ParseMetadataBlock(
        ref BitstreamReader reader,
        int abbrevWidth,
        long blockEndBit,
        Dictionary<uint, List<AbbrevDef>> blockInfoAbbrevs,
        LlvmModule module)
    {
        blockInfoAbbrevs.TryGetValue(MetadataBlockId, out var biAbbrevs);
        var localAbbrevs = new List<AbbrevDef>();
        var ops = new List<ulong>(32);
        string? pendingNamedMd = null;

        while (reader.BitPosition < blockEndBit)
        {
            uint id = (uint)reader.ReadFixed(abbrevWidth);
            if (id == EndBlockId)
            {
                reader.AlignTo32();
                return;
            }
            if (id == DefineAbbrevId)
            {
                localAbbrevs.Add(ReadAbbrevDef(ref reader));
                continue;
            }
            if (id == EnterSubBlockId)
            {
                SkipSubBlock(ref reader, blockEndBit);
                continue;
            }

            uint code = ReadRecord(ref reader, id, biAbbrevs, localAbbrevs, ops, out byte[]? blob);
            switch (code)
            {
                case 1: // METADATA_STRING
                    module.Metadata.Add(new LlvmMetadata
                    {
                        Kind = LlvmMetadataKind.String,
                        StringValue = ReadUtf8FromOpsOrBlob(ops, blob)
                    });
                    break;
                case 2: // METADATA_VALUE: [typeId, valueId]
                    if (ops.Count < 2) throw new InvalidDataException("Truncated METADATA_VALUE record.");
                    module.Metadata.Add(new LlvmMetadata
                    {
                        Kind = LlvmMetadataKind.Value,
                        ValueTypeId = SafeToInt32(ops[0], "METADATA_VALUE.typeId"),
                        ValueId = SafeToInt32(ops[1], "METADATA_VALUE.valueId")
                    });
                    break;
                case 3: // METADATA_NODE
                {
                    int[] operands = new int[ops.Count];
                    for (int i = 0; i < ops.Count; i++)
                    {
                        operands[i] = ops[i] == 0 ? -1 : SafeToInt32(ops[i] - 1UL, "METADATA_NODE.op");
                    }
                    module.Metadata.Add(new LlvmMetadata { Kind = LlvmMetadataKind.Node, Operands = operands });
                    break;
                }
                case 4: // METADATA_NAME
                    pendingNamedMd = ReadUtf8FromOpsOrBlob(ops, blob);
                    break;
                case 5: // METADATA_DISTINCT_NODE
                {
                    int[] operands = new int[ops.Count];
                    for (int i = 0; i < ops.Count; i++)
                    {
                        operands[i] = ops[i] == 0 ? -1 : SafeToInt32(ops[i] - 1UL, "METADATA_DISTINCT_NODE.op");
                    }
                    module.Metadata.Add(new LlvmMetadata { Kind = LlvmMetadataKind.DistinctNode, Operands = operands });
                    break;
                }
                case 6: // METADATA_KIND (does NOT add to Metadata list)
                case 7: // METADATA_ATTACHMENT
                    break;
                case 8: // METADATA_OLD_NODE
                case 9: // METADATA_OLD_FN_NODE
                    module.Metadata.Add(new LlvmMetadata { Kind = LlvmMetadataKind.Other });
                    break;
                case 10: // METADATA_NAMED_NODE: direct 0-based indices into module.Metadata
                {
                    int[] entries = new int[ops.Count];
                    for (int i = 0; i < ops.Count; i++)
                    {
                        entries[i] = SafeToInt32(ops[i], "METADATA_NAMED_NODE.entry");
                    }
                    if (!string.IsNullOrEmpty(pendingNamedMd))
                    {
                        module.NamedMetadata[pendingNamedMd] = entries;
                        pendingNamedMd = null;
                    }
                    break;
                }
                default:
                    // Debug metadata records (11..25: DI* nodes) each occupy one slot in MetadataList.
                    module.Metadata.Add(new LlvmMetadata { Kind = LlvmMetadataKind.Other });
                    break;
            }
        }

        throw new InvalidDataException("Unterminated LLVM METADATA_BLOCK.");
    }

    private static void ParseValueSymtabBlock(
        ref BitstreamReader reader,
        int abbrevWidth,
        long blockEndBit,
        Dictionary<uint, List<AbbrevDef>> blockInfoAbbrevs,
        List<LlvmValue> values,
        List<LlvmBasicBlock>? basicBlocks)
    {
        blockInfoAbbrevs.TryGetValue(ValueSymtabBlockId, out var biAbbrevs);
        var localAbbrevs = new List<AbbrevDef>();
        var ops = new List<ulong>(32);

        while (reader.BitPosition < blockEndBit)
        {
            uint id = (uint)reader.ReadFixed(abbrevWidth);
            if (id == EndBlockId)
            {
                reader.AlignTo32();
                return;
            }
            if (id == DefineAbbrevId)
            {
                localAbbrevs.Add(ReadAbbrevDef(ref reader));
                continue;
            }
            if (id == EnterSubBlockId)
            {
                SkipSubBlock(ref reader, blockEndBit);
                continue;
            }

            uint code = ReadRecord(ref reader, id, biAbbrevs, localAbbrevs, ops, out byte[]? blob);
            if (code == 1 && ops.Count >= 1) // VST_CODE_ENTRY
            {
                int valId = SafeToInt32(ops[0], "VST_CODE_ENTRY.valId");
                string name = ReadAsciiSliceFromOpsOrBlob(ops, 1, blob);
                if ((uint)valId < (uint)values.Count)
                {
                    values[valId].Name = name;
                }
            }
            else if (code == 2 && ops.Count >= 1 && basicBlocks != null) // VST_CODE_BBENTRY
            {
                int bbId = SafeToInt32(ops[0], "VST_CODE_BBENTRY.bbId");
                string name = ReadAsciiSliceFromOpsOrBlob(ops, 1, blob);
                if ((uint)bbId < (uint)basicBlocks.Count)
                {
                    basicBlocks[bbId].Name = name;
                }
            }
        }

        throw new InvalidDataException("Unterminated LLVM VALUE_SYMTAB_BLOCK.");
    }

    private static void ParseFunctionBlock(
        ref BitstreamReader reader,
        int abbrevWidth,
        long blockEndBit,
        Dictionary<uint, List<AbbrevDef>> blockInfoAbbrevs,
        LlvmModule module,
        LlvmFunction fn)
    {
        blockInfoAbbrevs.TryGetValue(FunctionBlockId, out var biAbbrevs);
        var localAbbrevs = new List<AbbrevDef>();
        var ops = new List<ulong>(64);

        var values = fn.LocalValues;
        values.AddRange(module.Values);

        // Append function arguments to the local value table before any function constants/instructions.
        var fnType = module.GetType(fn.FunctionTypeId);
        for (int p = 0; p < fnType.MemberTypeIds.Length; p++)
        {
            values.Add(new LlvmValue
            {
                Id = values.Count,
                Kind = LlvmValueKind.Argument,
                TypeId = fnType.MemberTypeIds[p]
            });
        }

        bool relativeIds = module.Version >= 1;
        int curBlockIdx = 0;

        int ResolveValueId(ulong raw, int nextValId) =>
            relativeIds ? unchecked(nextValId - (int)raw) : SafeToInt32(raw, "ResolveValueId");

        int ResolveValueTypePair(List<ulong> record, ref int opIdx, int nextValId, out int typeId)
        {
            if (opIdx >= record.Count)
            {
                throw new InvalidDataException("Truncated LLVM instruction value operand.");
            }
            int valId = ResolveValueId(record[opIdx++], nextValId);
            if (valId >= nextValId || valId < 0)
            {
                if (opIdx >= record.Count)
                {
                    throw new InvalidDataException("Truncated LLVM forward-referenced operand type ID.");
                }
                typeId = SafeToInt32(record[opIdx++], "ResolveValueTypePair.typeId");
            }
            else
            {
                typeId = values[valId].TypeId;
            }
            return valId;
        }

        void EnsureCurrentBlock()
        {
            if (fn.BasicBlocks.Count == 0)
            {
                fn.BasicBlocks.Add(new LlvmBasicBlock { Index = 0 });
            }
            if ((uint)curBlockIdx >= (uint)fn.BasicBlocks.Count)
            {
                throw new InvalidDataException($"LLVM instruction outside declared basic block range ({curBlockIdx}/{fn.BasicBlocks.Count}).");
            }
        }

        void AddInst(LlvmInstruction inst, bool producesValue, bool isTerminator)
        {
            EnsureCurrentBlock();
            if (producesValue)
            {
                inst.Id = values.Count;
                values.Add(inst);
            }
            else
            {
                inst.Id = -1;
            }
            fn.BasicBlocks[curBlockIdx].Instructions.Add(inst);
            if (isTerminator)
            {
                curBlockIdx++;
            }
        }

        while (reader.BitPosition < blockEndBit)
        {
            uint id = (uint)reader.ReadFixed(abbrevWidth);
            if (id == EndBlockId)
            {
                reader.AlignTo32();
                return;
            }
            if (id == DefineAbbrevId)
            {
                localAbbrevs.Add(ReadAbbrevDef(ref reader));
                continue;
            }
            if (id == EnterSubBlockId)
            {
                EnterSubBlock(ref reader, blockEndBit, out uint subId, out int subAbbrevWidth, out long subEndBit);
                switch (subId)
                {
                    case ConstantsBlockId:
                        ParseConstantsBlock(ref reader, subAbbrevWidth, subEndBit, blockInfoAbbrevs, module, values);
                        break;
                    case ValueSymtabBlockId:
                        ParseValueSymtabBlock(ref reader, subAbbrevWidth, subEndBit, blockInfoAbbrevs, values, fn.BasicBlocks);
                        break;
                    default:
                        reader.SeekBit(subEndBit);
                        break;
                }
                continue;
            }

            uint code = ReadRecord(ref reader, id, biAbbrevs, localAbbrevs, ops, out _);
            int nextValId = values.Count;
            switch (code)
            {
                case 1: // FUNC_CODE_DECLAREBLOCKS
                {
                    if (ops.Count < 1) throw new InvalidDataException("Truncated FUNC_CODE_DECLAREBLOCKS.");
                    int count = SafeToInt32(ops[0], "FUNC_CODE_DECLAREBLOCKS");
                    if (count <= 0 || count > MaxBasicBlocksPerFunction)
                    {
                        throw new InvalidDataException($"Invalid LLVM basic block count {count}.");
                    }
                    fn.BasicBlocks.Clear();
                    for (int b = 0; b < count; b++)
                    {
                        fn.BasicBlocks.Add(new LlvmBasicBlock { Index = b });
                    }
                    curBlockIdx = 0;
                    break;
                }
                case 2: // FUNC_CODE_INST_BINOP
                {
                    int idx = 0;
                    int lhs = ResolveValueTypePair(ops, ref idx, nextValId, out int tyId);
                    if (idx + 2 > ops.Count) throw new InvalidDataException("Truncated FUNC_CODE_INST_BINOP.");
                    int rhs = ResolveValueId(ops[idx++], nextValId);
                    uint opcode = (uint)ops[idx++];
                    uint flags = idx < ops.Count ? (uint)ops[idx] : 0u;
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.BinOp,
                        TypeId = tyId,
                        SubOpcode = opcode,
                        Flags = flags,
                        OperandValueIds = [lhs, rhs]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 3: // FUNC_CODE_INST_CAST
                {
                    int idx = 0;
                    int src = ResolveValueTypePair(ops, ref idx, nextValId, out _);
                    if (idx + 2 > ops.Count) throw new InvalidDataException("Truncated FUNC_CODE_INST_CAST.");
                    int dstTy = SafeToInt32(ops[idx++], "INST_CAST.dstTy");
                    uint castOp = (uint)ops[idx++];
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Cast,
                        TypeId = dstTy,
                        SubOpcode = castOp,
                        OperandValueIds = [src]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 4: // FUNC_CODE_INST_GEP_OLD
                case 25: // FUNC_CODE_INST_INBOUNDS_GEP_OLD
                case 43: // FUNC_CODE_INST_GEP (explicit element type)
                {
                    int idx = 0;
                    bool isExplicit = code == 43;
                    uint flags = 0;
                    int explicitElemType = -1;
                    if (isExplicit)
                    {
                        if (ops.Count < 3) throw new InvalidDataException("Truncated FUNC_CODE_INST_GEP.");
                        flags = (uint)ops[idx++];
                        explicitElemType = SafeToInt32(ops[idx++], "INST_GEP.explicitElemType");
                    }
                    else
                    {
                        flags = code == 25 ? 1u : 0u;
                    }
                    int ptr = ResolveValueTypePair(ops, ref idx, nextValId, out int ptrTyId);
                    var operands = new List<int> { ptr };
                    while (idx < ops.Count)
                    {
                        operands.Add(ResolveValueTypePair(ops, ref idx, nextValId, out _));
                    }
                    int resultTyId = ComputeGepResultType(module, ptrTyId, explicitElemType, operands, values);
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Gep,
                        TypeId = resultTyId,
                        Flags = flags,
                        ExplicitTypeId = explicitElemType,
                        OperandValueIds = operands.ToArray()
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 5: // FUNC_CODE_INST_SELECT
                {
                    int idx = 0;
                    int trueVal = ResolveValueTypePair(ops, ref idx, nextValId, out int tyId);
                    if (idx + 2 > ops.Count) throw new InvalidDataException("Truncated FUNC_CODE_INST_SELECT.");
                    int falseVal = ResolveValueId(ops[idx++], nextValId);
                    int condVal = ResolveValueId(ops[idx++], nextValId);
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Select,
                        TypeId = tyId,
                        OperandValueIds = [condVal, trueVal, falseVal]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 29: // FUNC_CODE_INST_VSELECT
                {
                    int idx = 0;
                    int trueVal = ResolveValueTypePair(ops, ref idx, nextValId, out int tyId);
                    if (idx + 1 > ops.Count) throw new InvalidDataException("Truncated FUNC_CODE_INST_VSELECT.");
                    int falseVal = ResolveValueId(ops[idx++], nextValId);
                    int condVal = ResolveValueTypePair(ops, ref idx, nextValId, out _);
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Select,
                        TypeId = tyId,
                        OperandValueIds = [condVal, trueVal, falseVal]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 6: // FUNC_CODE_INST_EXTRACTELT
                {
                    int idx = 0;
                    int vec = ResolveValueTypePair(ops, ref idx, nextValId, out int vecTyId);
                    int eltIdx = ResolveValueTypePair(ops, ref idx, nextValId, out _);
                    int elemTyId = module.GetType(vecTyId).ElementTypeId;
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.ExtractElement,
                        TypeId = elemTyId,
                        OperandValueIds = [vec, eltIdx]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 7: // FUNC_CODE_INST_INSERTELT
                {
                    int idx = 0;
                    int vec = ResolveValueTypePair(ops, ref idx, nextValId, out int vecTyId);
                    if (idx >= ops.Count) throw new InvalidDataException("Truncated FUNC_CODE_INST_INSERTELT.");
                    int elt = ResolveValueId(ops[idx++], nextValId);
                    int eltIdx = ResolveValueTypePair(ops, ref idx, nextValId, out _);
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.InsertElement,
                        TypeId = vecTyId,
                        OperandValueIds = [vec, elt, eltIdx]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 8: // FUNC_CODE_INST_SHUFFLEVEC
                {
                    int idx = 0;
                    int v1 = ResolveValueTypePair(ops, ref idx, nextValId, out int v1TyId);
                    if (idx >= ops.Count) throw new InvalidDataException("Truncated FUNC_CODE_INST_SHUFFLEVEC.");
                    int v2 = ResolveValueId(ops[idx++], nextValId);
                    int mask = ResolveValueTypePair(ops, ref idx, nextValId, out int maskTyId);
                    var v1Ty = module.GetType(v1TyId);
                    var maskTy = module.GetType(maskTyId);
                    int resTyId = EnsureVectorType(module, v1Ty.ElementTypeId, maskTy.ElementCount);
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.ShuffleVector,
                        TypeId = resTyId,
                        OperandValueIds = [v1, v2, mask]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 9: // FUNC_CODE_INST_CMP
                case 28: // FUNC_CODE_INST_CMP2
                {
                    int idx = 0;
                    int lhs = ResolveValueTypePair(ops, ref idx, nextValId, out int opTyId);
                    if (idx + 2 > ops.Count) throw new InvalidDataException("Truncated FUNC_CODE_INST_CMP2.");
                    int rhs = ResolveValueId(ops[idx++], nextValId);
                    uint pred = (uint)ops[idx++];
                    var opTy = module.GetType(opTyId);
                    int i1Ty = EnsureIntType(module, 1);
                    int resTy = opTy.Kind == LlvmTypeKind.Vector ? EnsureVectorType(module, i1Ty, opTy.ElementCount) : i1Ty;
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Cmp,
                        TypeId = resTy,
                        SubOpcode = pred,
                        OperandValueIds = [lhs, rhs]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 10: // FUNC_CODE_INST_RET
                {
                    int[] retOps = [];
                    if (ops.Count > 0)
                    {
                        int idx = 0;
                        int retVal = ResolveValueTypePair(ops, ref idx, nextValId, out _);
                        retOps = [retVal];
                    }
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Ret,
                        TypeId = EnsureVoidType(module),
                        OperandValueIds = retOps
                    }, producesValue: false, isTerminator: true);
                    break;
                }
                case 11: // FUNC_CODE_INST_BR
                {
                    if (ops.Count == 1)
                    {
                        AddInst(new LlvmInstruction
                        {
                            Kind = LlvmValueKind.Instruction,
                            InstKind = LlvmInstKind.Br,
                            TypeId = EnsureVoidType(module),
                            IsConditional = false,
                            TargetBlocks = [SafeToInt32(ops[0], "INST_BR.target")]
                        }, producesValue: false, isTerminator: true);
                    }
                    else if (ops.Count >= 3)
                    {
                        int trueBb = SafeToInt32(ops[0], "INST_BR.trueBb");
                        int falseBb = SafeToInt32(ops[1], "INST_BR.falseBb");
                        int condVal = ResolveValueId(ops[2], nextValId);
                        AddInst(new LlvmInstruction
                        {
                            Kind = LlvmValueKind.Instruction,
                            InstKind = LlvmInstKind.Br,
                            TypeId = EnsureVoidType(module),
                            IsConditional = true,
                            OperandValueIds = [condVal],
                            TargetBlocks = [trueBb, falseBb]
                        }, producesValue: false, isTerminator: true);
                    }
                    else
                    {
                        throw new InvalidDataException("Malformed FUNC_CODE_INST_BR.");
                    }
                    break;
                }
                case 12: // FUNC_CODE_INST_SWITCH
                {
                    if (ops.Count < 3) throw new InvalidDataException("Truncated FUNC_CODE_INST_SWITCH.");
                    // LLVM 3.7 standard switch format: [opTy, condVal, defaultBB, (caseValId, caseBB)...]
                    // Note: in LLVM 3.7 bitcode, ops[0] is typeId (or high bits = 0x4B5 for range format).
                    if ((ops[0] >> 16) == 0x4B5u)
                    {
                        throw new NotSupportedException("LLVM range-encoded switch instruction is not supported.");
                    }
                    int condVal = ResolveValueId(ops[1], nextValId);
                    int defaultBb = SafeToInt32(ops[2], "INST_SWITCH.defaultBb");
                    int caseCount = (ops.Count - 3) / 2;
                    var cases = new (long CaseValue, int BlockIndex)[caseCount];
                    for (int c = 0; c < caseCount; c++)
                    {
                        int constId = SafeToInt32(ops[3 + c * 2], "INST_SWITCH.constId");
                        int targetBb = SafeToInt32(ops[3 + c * 2 + 1], "INST_SWITCH.targetBb");
                        long caseVal = 0;
                        if ((uint)constId < (uint)values.Count && values[constId] is LlvmConstantInt ci)
                        {
                            caseVal = ci.SignedValue;
                        }
                        cases[c] = (caseVal, targetBb);
                    }
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Switch,
                        TypeId = EnsureVoidType(module),
                        OperandValueIds = [condVal],
                        TargetBlocks = [defaultBb],
                        SwitchCases = cases
                    }, producesValue: false, isTerminator: true);
                    break;
                }
                case 15: // FUNC_CODE_INST_UNREACHABLE
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Unreachable,
                        TypeId = EnsureVoidType(module)
                    }, producesValue: false, isTerminator: true);
                    break;
                case 16: // FUNC_CODE_INST_PHI
                {
                    if (ops.Count < 1 || ((ops.Count - 1) & 1) != 0)
                    {
                        throw new InvalidDataException("Malformed FUNC_CODE_INST_PHI.");
                    }
                    int tyId = SafeToInt32(ops[0], "INST_PHI.tyId");
                    int pairs = (ops.Count - 1) / 2;
                    var incoming = new (int ValueId, int BlockIndex)[pairs];
                    for (int p = 0; p < pairs; p++)
                    {
                        int valId = relativeIds
                            ? SafeSubInt32(nextValId, DecodeSignRotated(ops[1 + p * 2]), "INST_PHI")
                            : SafeToInt32(ops[1 + p * 2], "INST_PHI.valId");
                        int bbIdx = SafeToInt32(ops[1 + p * 2 + 1], "INST_PHI.bbIdx");
                        incoming[p] = (valId, bbIdx);
                    }
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Phi,
                        TypeId = tyId,
                        PhiIncoming = incoming
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 19: // FUNC_CODE_INST_ALLOCA
                {
                    if (ops.Count < 4) throw new InvalidDataException("Truncated FUNC_CODE_INST_ALLOCA.");
                    int elemTyId = SafeToInt32(ops[0], "INST_ALLOCA.elemTyId");
                    int sizeValId = SafeToInt32(ops[2], "INST_ALLOCA.sizeValId");
                    ulong alignWord = ops[3];
                    bool explicitType = (alignWord & (1UL << 6)) != 0;
                    int ptrTyId = explicitType ? EnsurePointerType(module, elemTyId, 0) : elemTyId;
                    int actualElemTyId = explicitType ? elemTyId : module.GetType(elemTyId).ElementTypeId;
                    int align = (int)(alignWord & 0x1Fu);
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Alloca,
                        TypeId = ptrTyId,
                        ExplicitTypeId = actualElemTyId,
                        OperandValueIds = [sizeValId],
                        Align = align > 0 ? 1 << (align - 1) : 0
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 20: // FUNC_CODE_INST_LOAD
                {
                    int idx = 0;
                    int ptr = ResolveValueTypePair(ops, ref idx, nextValId, out int ptrTyId);
                    int loadedTyId;
                    int align = 0;
                    bool isVol = false;
                    // In LLVM 3.7: [ptr, (explicitType), align, vol] -> if 3 remaining ops: explicitType, align, vol; if 2 remaining ops: align, vol
                    if (ops.Count - idx >= 3)
                    {
                        loadedTyId = SafeToInt32(ops[idx++], "INST_LOAD.loadedTyId");
                        align = SafeToInt32(ops[idx++], "INST_LOAD.align");
                        isVol = ops[idx++] != 0;
                    }
                    else
                    {
                        loadedTyId = module.GetType(ptrTyId).ElementTypeId;
                        if (idx < ops.Count) align = SafeToInt32(ops[idx++], "INST_LOAD.align");
                        if (idx < ops.Count) isVol = ops[idx++] != 0;
                    }
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Load,
                        TypeId = loadedTyId,
                        OperandValueIds = [ptr],
                        Align = align > 0 ? 1 << (align - 1) : 0,
                        IsVolatile = isVol
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 24: // FUNC_CODE_INST_STORE_OLD
                case 44: // FUNC_CODE_INST_STORE
                {
                    int idx = 0;
                    int ptr = ResolveValueTypePair(ops, ref idx, nextValId, out _);
                    int val = code == 44
                        ? ResolveValueTypePair(ops, ref idx, nextValId, out _)
                        : (idx < ops.Count ? ResolveValueId(ops[idx++], nextValId) : throw new InvalidDataException("Truncated STORE."));
                    int align = idx < ops.Count ? SafeToInt32(ops[idx++], "INST_STORE.align") : 0;
                    bool isVol = idx < ops.Count && ops[idx] != 0;
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Store,
                        TypeId = EnsureVoidType(module),
                        OperandValueIds = [val, ptr],
                        Align = align > 0 ? 1 << (align - 1) : 0,
                        IsVolatile = isVol
                    }, producesValue: false, isTerminator: false);
                    break;
                }
                case 26: // FUNC_CODE_INST_EXTRACTVAL
                {
                    int idx = 0;
                    int agg = ResolveValueTypePair(ops, ref idx, nextValId, out int aggTyId);
                    var indices = new int[ops.Count - idx];
                    int curTyId = aggTyId;
                    for (int i = 0; i < indices.Length; i++)
                    {
                        int fieldIdx = SafeToInt32(ops[idx + i], "INST_EXTRACTVAL.fieldIdx");
                        indices[i] = fieldIdx;
                        var curTy = module.GetType(curTyId);
                        if (curTy.Kind == LlvmTypeKind.Struct)
                        {
                            if ((uint)fieldIdx >= (uint)curTy.MemberTypeIds.Length)
                            {
                                throw new InvalidDataException($"LLVM extractvalue struct field index {fieldIdx} out of bounds (fields={curTy.MemberTypeIds.Length}).");
                            }
                            curTyId = curTy.MemberTypeIds[fieldIdx];
                        }
                        else
                        {
                            curTyId = curTy.ElementTypeId;
                        }
                    }
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.ExtractValue,
                        TypeId = curTyId,
                        OperandValueIds = [agg],
                        Indices = indices
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 27: // FUNC_CODE_INST_INSERTVAL
                {
                    int idx = 0;
                    int agg = ResolveValueTypePair(ops, ref idx, nextValId, out int aggTyId);
                    int elt = ResolveValueTypePair(ops, ref idx, nextValId, out _);
                    var indices = new int[ops.Count - idx];
                    for (int i = 0; i < indices.Length; i++)
                    {
                        indices[i] = SafeToInt32(ops[idx + i], "INST_INSERTVAL.index");
                    }
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.InsertValue,
                        TypeId = aggTyId,
                        OperandValueIds = [agg, elt],
                        Indices = indices
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 34: // FUNC_CODE_INST_CALL
                {
                    if (ops.Count < 3) throw new InvalidDataException("Truncated FUNC_CODE_INST_CALL.");
                    int idx = 1; // skip paramAttrs at ops[0]
                    ulong ccInfo = ops[idx++];
                    bool explicitFnTy = ((ccInfo >> 15) & 1UL) != 0;
                    int explicitFnTyId = explicitFnTy
                        ? (idx < ops.Count ? SafeToInt32(ops[idx++], "INST_CALL.explicitFnTyId") : throw new InvalidDataException("Truncated FUNC_CODE_INST_CALL explicit function type."))
                        : -1;
                    int calleeId = ResolveValueTypePair(ops, ref idx, nextValId, out int calleeTyId);

                    int callFnTyId = explicitFnTyId >= 0 ? explicitFnTyId : calleeTyId;
                    var callFnTy = module.GetType(callFnTyId);
                    if (callFnTy.Kind == LlvmTypeKind.Pointer)
                    {
                        callFnTyId = callFnTy.ElementTypeId;
                        callFnTy = module.GetType(callFnTyId);
                    }
                    if (callFnTy.Kind != LlvmTypeKind.Function)
                    {
                        throw new InvalidDataException($"LLVM call target does not have Function type ({callFnTy.Kind}).");
                    }

                    var callArgs = new List<int>(ops.Count - idx);
                    int argSlot = 0;
                    while (idx < ops.Count)
                    {
                        if (argSlot < callFnTy.MemberTypeIds.Length)
                        {
                            var paramTy = module.GetType(callFnTy.MemberTypeIds[argSlot]);
                            if (paramTy.Kind == LlvmTypeKind.Metadata)
                            {
                                callArgs.Add(SafeToInt32(ops[idx++], "INST_CALL.mdArg"));
                            }
                            else
                            {
                                callArgs.Add(ResolveValueId(ops[idx++], nextValId));
                            }
                        }
                        else
                        {
                            callArgs.Add(ResolveValueTypePair(ops, ref idx, nextValId, out _));
                        }
                        argSlot++;
                    }

                    int retTyId = callFnTy.ReturnTypeId;
                    bool isVoid = module.GetType(retTyId).Kind == LlvmTypeKind.Void;
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Call,
                        TypeId = retTyId,
                        CalleeValueId = calleeId,
                        OperandValueIds = callArgs.ToArray()
                    }, producesValue: !isVoid, isTerminator: false);
                    break;
                }
                case 36: // FUNC_CODE_INST_FENCE
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.Fence,
                        TypeId = EnsureVoidType(module),
                        SubOpcode = ops.Count > 0 ? (uint)ops[0] : 0u,
                        Flags = ops.Count > 1 ? (uint)ops[1] : 0u
                    }, producesValue: false, isTerminator: false);
                    break;
                case 38: // FUNC_CODE_INST_ATOMICRMW
                {
                    int idx = 0;
                    int ptr = ResolveValueTypePair(ops, ref idx, nextValId, out _);
                    int val = idx < ops.Count ? ResolveValueId(ops[idx++], nextValId) : throw new InvalidDataException("Truncated ATOMICRMW.");
                    uint binOp = idx < ops.Count ? (uint)ops[idx++] : 0u;
                    int resTyId = (uint)val < (uint)values.Count ? values[val].TypeId : EnsureIntType(module, 32);
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.AtomicRmw,
                        TypeId = resTyId,
                        SubOpcode = binOp,
                        OperandValueIds = [ptr, val]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 37: // FUNC_CODE_INST_CMPXCHG_OLD
                case 46: // FUNC_CODE_INST_CMPXCHG
                {
                    int idx = 0;
                    int ptr = ResolveValueTypePair(ops, ref idx, nextValId, out int ptrTyId);
                    int elemTyId;
                    int cmp;
                    if (code == 46)
                    {
                        cmp = ResolveValueTypePair(ops, ref idx, nextValId, out elemTyId);
                    }
                    else
                    {
                        if (idx >= ops.Count) throw new InvalidDataException("Truncated CMPXCHG_OLD cmp operand.");
                        cmp = ResolveValueId(ops[idx++], nextValId);
                        elemTyId = module.GetType(ptrTyId).ElementTypeId;
                    }
                    int newVal = idx < ops.Count ? ResolveValueId(ops[idx++], nextValId) : throw new InvalidDataException("Truncated CMPXCHG.");
                    int i1Ty = EnsureIntType(module, 1);
                    int pairTy = EnsureAnonStructType(module, [elemTyId, i1Ty]);
                    AddInst(new LlvmInstruction
                    {
                        Kind = LlvmValueKind.Instruction,
                        InstKind = LlvmInstKind.CmpXchg,
                        TypeId = pairTy,
                        OperandValueIds = [ptr, cmp, newVal]
                    }, producesValue: true, isTerminator: false);
                    break;
                }
                case 32: // DEBUG_LOC_OLD
                case 33: // DEBUG_LOC_AGAIN
                case 35: // DEBUG_LOC
                    break;
                default:
                    throw new NotSupportedException($"Unsupported LLVM 3.7 FUNCTION_BLOCK instruction code {code}.");
            }
        }

        throw new InvalidDataException("Unterminated LLVM FUNCTION_BLOCK.");
    }

    private static int ComputeGepResultType(
        LlvmModule module,
        int ptrTyId,
        int explicitElemTypeId,
        List<int> operands,
        List<LlvmValue> values)
    {
        var ptrTy = module.GetType(ptrTyId);
        int addrSpace = ptrTy.AddressSpace;
        int curTyId = explicitElemTypeId >= 0 ? explicitElemTypeId : ptrTy.ElementTypeId;
        // Skip operands[0] (the pointer) and operands[1] (the first pointer dereference index).
        for (int i = 2; i < operands.Count; i++)
        {
            var curTy = module.GetType(curTyId);
            if (curTy.Kind is LlvmTypeKind.Array or LlvmTypeKind.Vector)
            {
                curTyId = curTy.ElementTypeId;
            }
            else if (curTy.Kind == LlvmTypeKind.Struct)
            {
                if (curTy.MemberTypeIds.Length == 0)
                {
                    throw new InvalidDataException("LLVM GEP indexed into empty struct type.");
                }
                int opId = operands[i];
                int fieldIdx = (uint)opId < (uint)values.Count && values[opId] is LlvmConstantInt ci
                    ? SafeToInt32(ci.SignedValue, "GEP.fieldIdx")
                    : 0;
                curTyId = (uint)fieldIdx < (uint)curTy.MemberTypeIds.Length
                    ? curTy.MemberTypeIds[fieldIdx]
                    : curTy.MemberTypeIds[0];
            }
        }
        return EnsurePointerType(module, curTyId, addrSpace);
    }

    private static int EnsurePointerType(LlvmModule module, int pointeeTypeId, int addressSpace)
    {
        for (int i = 0; i < module.Types.Count; i++)
        {
            var t = module.Types[i];
            if (t.Kind == LlvmTypeKind.Pointer && t.ElementTypeId == pointeeTypeId && t.AddressSpace == addressSpace)
            {
                return i;
            }
        }
        int id = module.Types.Count;
        module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Pointer, ElementTypeId = pointeeTypeId, AddressSpace = addressSpace });
        return id;
    }

    private static int EnsureVoidType(LlvmModule module)
    {
        for (int i = 0; i < module.Types.Count; i++)
        {
            if (module.Types[i].Kind == LlvmTypeKind.Void) return i;
        }
        int id = module.Types.Count;
        module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Void });
        return id;
    }

    private static int EnsureIntType(LlvmModule module, int bitWidth)
    {
        for (int i = 0; i < module.Types.Count; i++)
        {
            var t = module.Types[i];
            if (t.Kind == LlvmTypeKind.Integer && t.BitWidth == bitWidth) return i;
        }
        int id = module.Types.Count;
        module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Integer, BitWidth = bitWidth });
        return id;
    }

    private static int EnsureVectorType(LlvmModule module, int elemTypeId, ulong count)
    {
        for (int i = 0; i < module.Types.Count; i++)
        {
            var t = module.Types[i];
            if (t.Kind == LlvmTypeKind.Vector && t.ElementTypeId == elemTypeId && t.ElementCount == count) return i;
        }
        int id = module.Types.Count;
        module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Vector, ElementTypeId = elemTypeId, ElementCount = count });
        return id;
    }

    private static int EnsureAnonStructType(LlvmModule module, int[] members)
    {
        int id = module.Types.Count;
        module.Types.Add(new LlvmType { Kind = LlvmTypeKind.Struct, MemberTypeIds = members });
        return id;
    }

    private static LlvmConstantAggregate BuildAggregateConstant(int valId, int typeId, List<ulong> ops)
    {
        var ids = new int[ops.Count];
        for (int i = 0; i < ops.Count; i++) ids[i] = SafeToInt32(ops[i], "ConstantAggregate.elem");
        return new LlvmConstantAggregate
        {
            Id = valId,
            Kind = LlvmValueKind.ConstantAggregate,
            TypeId = typeId,
            ElementValueIds = ids
        };
    }

    private static LlvmConstantExpr BuildGepConstantExpr(int valId, int typeId, uint code, List<ulong> ops)
    {
        var ids = new List<int>();
        // Pairs of (typeId, valId), possibly prefixed by explicit pointee type when ops.Count is odd.
        int start = (ops.Count & 1) == 1 ? 1 : 0;
        for (int i = start; i + 1 < ops.Count; i += 2)
        {
            ids.Add(SafeToInt32(ops[i + 1], "ConstantExpr.gep"));
        }
        return new LlvmConstantExpr
        {
            Id = valId,
            Kind = LlvmValueKind.ConstantExpr,
            TypeId = typeId,
            ExprKind = code,
            OperandValueIds = ids.ToArray()
        };
    }

    private static int[] CopyInts(List<ulong> ops, int start)
    {
        if (start >= ops.Count) return [];
        int[] res = new int[ops.Count - start];
        for (int i = 0; i < res.Length; i++) res[i] = SafeToInt32(ops[start + i], "ConstantExpr.op");
        return res;
    }

    internal static long DecodeSignRotated(ulong encoded)
    {
        if ((encoded & 1UL) == 0UL)
        {
            return unchecked((long)(encoded >> 1));
        }
        if (encoded == 1UL)
        {
            return long.MinValue;
        }
        return -unchecked((long)(encoded >> 1));
    }

    private static void EnterSubBlock(ref BitstreamReader reader, long parentEndBit, out uint subId, out int subAbbrevWidth, out long subEndBit)
    {
        subId = (uint)reader.ReadVbr(8);
        subAbbrevWidth = (int)reader.ReadVbr(4);
        reader.AlignTo32();
        uint words = (uint)reader.ReadFixed(32);
        subEndBit = SafeAddBitOffset(reader.BitPosition, words, "subblock");
        if (subAbbrevWidth < 2 || subAbbrevWidth > 32 || subEndBit > parentEndBit)
        {
            throw new InvalidDataException($"Invalid LLVM subblock {subId} (abbrevWidth={subAbbrevWidth}, words={words}).");
        }
    }

    private static void SkipSubBlock(ref BitstreamReader reader, long parentEndBit)
    {
        EnterSubBlock(ref reader, parentEndBit, out _, out _, out long subEndBit);
        reader.SeekBit(subEndBit);
    }

    private static AbbrevDef ReadAbbrevDef(ref BitstreamReader reader)
    {
        int numOps = (int)reader.ReadVbr(5);
        if (numOps <= 0 || numOps > 1024)
        {
            throw new InvalidDataException($"Invalid LLVM abbreviation operand count {numOps}.");
        }

        var ops = new List<AbbrevOp>(numOps);
        for (int i = 0; i < numOps; i++)
        {
            bool isLiteral = reader.ReadFixed(1) != 0;
            if (isLiteral)
            {
                ulong lit = reader.ReadVbr(8);
                ops.Add(new AbbrevOp(AbbrevEncoding.Literal, lit, default));
            }
            else
            {
                uint enc = (uint)reader.ReadFixed(3);
                switch (enc)
                {
                    case 1: // Fixed
                    {
                        ulong width = reader.ReadVbr(5);
                        if (width > 64) throw new InvalidDataException($"Invalid Fixed abbrev width {width}.");
                        ops.Add(new AbbrevOp(AbbrevEncoding.Fixed, width, default));
                        break;
                    }
                    case 2: // VBR
                    {
                        ulong width = reader.ReadVbr(5);
                        if (width == 0 || width > 32) throw new InvalidDataException($"Invalid VBR abbrev width {width}.");
                        ops.Add(new AbbrevOp(AbbrevEncoding.Vbr, width, default));
                        break;
                    }
                    case 3: // Array (consumes next operand as element encoding)
                    {
                        if (i + 1 >= numOps) throw new InvalidDataException("LLVM Array abbreviation missing element encoding.");
                        i++;
                        bool eltLit = reader.ReadFixed(1) != 0;
                        AbbrevScalarOp eltOp;
                        if (eltLit)
                        {
                            eltOp = new AbbrevScalarOp(AbbrevEncoding.Literal, reader.ReadVbr(8));
                        }
                        else
                        {
                            uint eltEnc = (uint)reader.ReadFixed(3);
                            eltOp = eltEnc switch
                            {
                                1 => ValidateArrayElementWidth(AbbrevEncoding.Fixed, reader.ReadVbr(5), 0, 64),
                                2 => ValidateArrayElementWidth(AbbrevEncoding.Vbr, reader.ReadVbr(5), 2, 32),
                                4 => new AbbrevScalarOp(AbbrevEncoding.Char6, 6),
                                _ => throw new InvalidDataException($"Unsupported LLVM Array element encoding {eltEnc}.")
                            };
                        }
                        ops.Add(new AbbrevOp(AbbrevEncoding.Array, 0, eltOp));
                        break;
                    }
                    case 4: // Char6
                        ops.Add(new AbbrevOp(AbbrevEncoding.Char6, 6, default));
                        break;
                    case 5: // Blob
                        ops.Add(new AbbrevOp(AbbrevEncoding.Blob, 0, default));
                        break;
                    default:
                        throw new InvalidDataException($"Unknown LLVM abbreviation encoding {enc}.");
                }
            }
        }

        return new AbbrevDef(ops.ToArray());
    }

    private static uint ReadRecord(
        ref BitstreamReader reader,
        uint abbrevId,
        List<AbbrevDef>? biAbbrevs,
        List<AbbrevDef> localAbbrevs,
        List<ulong> ops,
        out byte[]? blob)
    {
        ops.Clear();
        blob = null;

        if (abbrevId == UnabbrevRecordId)
        {
            uint code = SafeToUInt32(reader.ReadVbr(6), "UnabbrevRecord.code");
            ulong rawNumOps = reader.ReadVbr(6);
            if (rawNumOps > MaxRecordOperands)
            {
                throw new InvalidDataException($"LLVM unabbrev record operand count {rawNumOps} exceeds safety limit.");
            }
            int numOps = (int)rawNumOps;
            for (int i = 0; i < numOps; i++)
            {
                ops.Add(reader.ReadVbr(6));
            }
            return code;
        }

        if (abbrevId < 4u || abbrevId > int.MaxValue)
        {
            throw new InvalidDataException($"Invalid LLVM abbreviation ID {abbrevId}.");
        }
        int index = (int)abbrevId - 4;
        int biCount = biAbbrevs?.Count ?? 0;
        AbbrevDef abbrev;
        if (index >= 0 && index < biCount)
        {
            abbrev = biAbbrevs![index];
        }
        else if (index >= biCount && index - biCount < localAbbrevs.Count)
        {
            abbrev = localAbbrevs[index - biCount];
        }
        else
        {
            throw new InvalidDataException($"Invalid LLVM abbreviation ID {abbrevId} (available: {biCount + localAbbrevs.Count}).");
        }

        bool haveCode = false;
        uint recCode = 0;
        foreach (var op in abbrev.Ops)
        {
            switch (op.Encoding)
            {
                case AbbrevEncoding.Literal:
                    EmitScalar(op.Data, ref haveCode, ref recCode, ops);
                    break;
                case AbbrevEncoding.Fixed:
                    EmitScalar(reader.ReadFixed((int)op.Data), ref haveCode, ref recCode, ops);
                    break;
                case AbbrevEncoding.Vbr:
                    EmitScalar(reader.ReadVbr((int)op.Data), ref haveCode, ref recCode, ops);
                    break;
                case AbbrevEncoding.Char6:
                    EmitScalar(DecodeChar6((int)reader.ReadFixed(6)), ref haveCode, ref recCode, ops);
                    break;
                case AbbrevEncoding.Array:
                {
                    ulong count = reader.ReadVbr(6);
                    if (count > MaxRecordOperands)
                    {
                        throw new InvalidDataException($"LLVM abbreviated Array element count {count} exceeds safety limit.");
                    }
                    for (ulong e = 0; e < count; e++)
                    {
                        ulong elem = op.ArrayElement.Encoding switch
                        {
                            AbbrevEncoding.Literal => op.ArrayElement.Data,
                            AbbrevEncoding.Fixed => reader.ReadFixed((int)op.ArrayElement.Data),
                            AbbrevEncoding.Vbr => reader.ReadVbr((int)op.ArrayElement.Data),
                            AbbrevEncoding.Char6 => DecodeChar6((int)reader.ReadFixed(6)),
                            _ => throw new InvalidDataException("Invalid Array element encoding.")
                        };
                        EmitScalar(elem, ref haveCode, ref recCode, ops);
                    }
                    break;
                }
                case AbbrevEncoding.Blob:
                {
                    int len = SafeToInt32(reader.ReadVbr(6), "AbbrevEncoding.Blob.len");
                    reader.AlignTo32();
                    blob = reader.ReadBytesAligned(len);
                    reader.AlignTo32();
                    break;
                }
            }
        }

        if (!haveCode)
        {
            throw new InvalidDataException("LLVM abbreviated record did not produce a record code.");
        }
        return recCode;
    }

    private static AbbrevScalarOp ValidateArrayElementWidth(AbbrevEncoding encoding, ulong width, ulong minWidth, ulong maxWidth)
    {
        if (width < minWidth || width > maxWidth)
        {
            throw new InvalidDataException($"Invalid LLVM Array element {encoding} width {width}.");
        }
        return new AbbrevScalarOp(encoding, width);
    }

    private static void EmitScalar(ulong value, ref bool haveCode, ref uint recCode, List<ulong> ops)
    {
        if (!haveCode)
        {
            recCode = SafeToUInt32(value, "EmitScalar.recCode");
            haveCode = true;
        }
        else
        {
            ops.Add(value);
        }
    }

    private static ulong DecodeChar6(int value)
    {
        if ((uint)value >= (uint)Char6Alphabet.Length)
        {
            throw new InvalidDataException($"Invalid LLVM Char6 value {value}.");
        }
        return Char6Alphabet[value];
    }

    private static byte[] ReadBytesFromOpsOrBlob(List<ulong> ops, byte[]? blob, bool appendNull)
    {
        if (blob != null)
        {
            if (!appendNull) return blob;
            byte[] withNull = new byte[blob.Length + 1];
            blob.CopyTo(withNull, 0);
            return withNull;
        }
        byte[] bytes = new byte[ops.Count + (appendNull ? 1 : 0)];
        for (int i = 0; i < ops.Count; i++) bytes[i] = unchecked((byte)ops[i]);
        return bytes;
    }

    private static string ReadAsciiFromOpsOrBlob(List<ulong> ops, byte[]? blob) =>
        Encoding.ASCII.GetString(ReadBytesFromOpsOrBlob(ops, blob, appendNull: false));

    private static string ReadUtf8FromOpsOrBlob(List<ulong> ops, byte[]? blob) =>
        Encoding.UTF8.GetString(ReadBytesFromOpsOrBlob(ops, blob, appendNull: false));

    private static string ReadAsciiSliceFromOpsOrBlob(List<ulong> ops, int start, byte[]? blob)
    {
        if (blob != null)
        {
            return Encoding.ASCII.GetString(blob);
        }
        int len = Math.Max(0, ops.Count - start);
        byte[] bytes = new byte[len];
        for (int i = 0; i < len; i++) bytes[i] = unchecked((byte)ops[start + i]);
        return Encoding.ASCII.GetString(bytes);
    }

    private enum AbbrevEncoding : byte
    {
        Literal,
        Fixed,
        Vbr,
        Array,
        Char6,
        Blob
    }

    private readonly record struct AbbrevScalarOp(AbbrevEncoding Encoding, ulong Data);
    private readonly record struct AbbrevOp(AbbrevEncoding Encoding, ulong Data, AbbrevScalarOp ArrayElement);
    private sealed record AbbrevDef(AbbrevOp[] Ops);

    private ref struct BitstreamReader
    {
        private readonly ReadOnlySpan<byte> _data;
        private long _bitPos;
        private readonly long _totalBits;

        public BitstreamReader(ReadOnlySpan<byte> data)
        {
            _data = data;
            _bitPos = 0;
            _totalBits = (long)data.Length * 8L;
        }

        public long BitPosition => _bitPos;
        public long TotalBits => _totalBits;
        public bool AtEnd => _bitPos >= _totalBits;

        public void SeekBit(long bitPos)
        {
            if (bitPos < 0 || bitPos > _totalBits)
            {
                throw new InvalidDataException($"LLVM bitstream seek out of bounds ({bitPos}/{_totalBits}).");
            }
            _bitPos = bitPos;
        }

        public void AlignTo32()
        {
            long rem = _bitPos & 31L;
            if (rem != 0)
            {
                long next = _bitPos + (32L - rem);
                if (next > _totalBits)
                {
                    throw new EndOfStreamException("LLVM bitstream truncated during 32-bit alignment.");
                }
                _bitPos = next;
            }
        }

        public ulong ReadFixed(int bitCount)
        {
            if (bitCount == 0) return 0;
            if (bitCount < 0 || bitCount > 64)
            {
                throw new InvalidDataException($"Invalid LLVM fixed bit width {bitCount}.");
            }
            if (_bitPos + bitCount > _totalBits)
            {
                throw new EndOfStreamException($"Unexpected end of LLVM bitstream reading {bitCount} bits at bit {_bitPos}/{_totalBits}.");
            }

            ulong result = 0;
            int shift = 0;
            int remaining = bitCount;
            while (remaining > 0)
            {
                int byteIdx = (int)(_bitPos >> 3);
                int bitInByte = (int)(_bitPos & 7L);
                int take = Math.Min(remaining, 8 - bitInByte);
                uint mask = (1u << take) - 1u;
                uint bits = ((uint)_data[byteIdx] >> bitInByte) & mask;
                result |= (ulong)bits << shift;
                _bitPos += take;
                shift += take;
                remaining -= take;
            }
            return result;
        }

        public ulong ReadVbr(int chunkWidth)
        {
            if (chunkWidth < 2 || chunkWidth > 32)
            {
                throw new InvalidDataException($"Invalid LLVM VBR chunk width {chunkWidth}.");
            }
            ulong result = 0;
            int shift = 0;
            ulong contBit = 1UL << (chunkWidth - 1);
            ulong dataMask = contBit - 1UL;
            for (int iter = 0; iter < 16; iter++)
            {
                ulong chunk = ReadFixed(chunkWidth);
                if (shift < 64)
                {
                    result |= (chunk & dataMask) << shift;
                }
                if ((chunk & contBit) == 0UL)
                {
                    return result;
                }
                shift += chunkWidth - 1;
            }
            throw new InvalidDataException("LLVM VBR integer exceeded 64-bit bounds.");
        }

        public byte[] ReadBytesAligned(int length)
        {
            if (length < 0 || (_bitPos & 7L) != 0)
            {
                throw new InvalidDataException("Invalid LLVM blob read alignment or length.");
            }
            long byteOffset = _bitPos >> 3;
            if (byteOffset + length > _data.Length)
            {
                throw new EndOfStreamException($"Unexpected end of LLVM bitstream reading blob of {length} bytes.");
            }
            byte[] bytes = _data.Slice((int)byteOffset, length).ToArray();
            _bitPos += (long)length * 8L;
            return bytes;
        }
    }
}
