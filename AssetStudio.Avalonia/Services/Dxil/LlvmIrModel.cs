using System;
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
