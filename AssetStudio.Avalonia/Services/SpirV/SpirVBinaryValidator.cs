using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;

namespace AssetStudio.Avalonia.Services.SpirV;

internal readonly record struct SpirVValidationOptions(
    uint? MaxSpirVVersion = null,
    uint? ExpectedExecutionModel = null,
    string? ExpectedEntryPoint = null,
    bool RequireStrictStringTermination = true)
{
    internal static SpirVValidationOptions Default => new(
        MaxSpirVVersion: null,
        ExpectedExecutionModel: null,
        ExpectedEntryPoint: null,
        RequireStrictStringTermination: true);
}

internal readonly record struct SpirVEntryPointInfo(
    uint ExecutionModel,
    uint FunctionId,
    string Name);

internal readonly record struct SpirVValidationResult(
    uint Version,
    uint Bound,
    int InstructionCount,
    IReadOnlyList<uint> Capabilities)
{
    internal IReadOnlyList<string> Extensions { get; init; } = Array.Empty<string>();
    internal IReadOnlyList<uint> ExecutionModels { get; init; } = Array.Empty<uint>();
    internal IReadOnlyList<uint> ExecutionModes { get; init; } = Array.Empty<uint>();
    internal IReadOnlyList<SpirVEntryPointInfo> EntryPoints { get; init; } = Array.Empty<SpirVEntryPointInfo>();
    internal int FunctionCount { get; init; }
    internal int BasicBlockCount { get; init; }
}

/// <summary>
/// Unified, pure-BCL, span-based SPIR-V structural and stage/entry-point validator covering
/// all core SPIR-V instructions emitted by DXBC and DXIL translators as well as external compilers.
/// </summary>
internal static class SpirVBinaryValidator
{
    private const uint BitsetBoundThreshold = 65536u;

    internal static SpirVValidationResult Validate(byte[] spirvBytes)
    {
        ArgumentNullException.ThrowIfNull(spirvBytes);
        return Validate(spirvBytes.AsSpan(), SpirVValidationOptions.Default);
    }

    internal static SpirVValidationResult Validate(byte[] spirvBytes, SpirVValidationOptions options)
    {
        ArgumentNullException.ThrowIfNull(spirvBytes);
        return Validate(spirvBytes.AsSpan(), options);
    }

    internal static SpirVValidationResult Validate(ReadOnlySpan<byte> spirvBytes) =>
        Validate(spirvBytes, SpirVValidationOptions.Default);

    internal static SpirVValidationResult Validate(ReadOnlySpan<byte> spirvBytes, SpirVValidationOptions options)
    {
        if (!TryValidate(spirvBytes, options, out string? error, out var result))
        {
            throw new InvalidDataException(error);
        }
        return result;
    }

    internal static bool TryValidate(
        ReadOnlySpan<byte> spirvBytes,
        out string? error,
        out SpirVValidationResult result) =>
        TryValidate(spirvBytes, SpirVValidationOptions.Default, out error, out result);

    internal static bool TryValidate(
        ReadOnlySpan<byte> spirvBytes,
        SpirVValidationOptions options,
        out string? error,
        out SpirVValidationResult result)
    {
        error = null;
        result = default;

        if (spirvBytes.Length < SpirVConstants.HeaderByteSize || (spirvBytes.Length & 3) != 0)
        {
            error = $"Invalid SPIR-V byte length {spirvBytes.Length} (must be >= {SpirVConstants.HeaderByteSize} and multiple of 4).";
            return false;
        }

        uint magic = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(0, 4));
        if (magic != SpirVConstants.MagicNumber)
        {
            error = $"Invalid SPIR-V magic 0x{magic:X8} (expected 0x{SpirVConstants.MagicNumber:X8}).";
            return false;
        }

        uint version = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(4, 4));
        uint versionMajor = (version >> 16) & 0xFFu;
        uint versionMinor = (version >> 8) & 0xFFu;
        if ((version & 0xFF0000FFu) != 0u || versionMajor != 1u || versionMinor > 6u)
        {
            error = $"Unsupported or malformed SPIR-V version 0x{version:X8}.";
            return false;
        }

        if (options.MaxSpirVVersion.HasValue && version > options.MaxSpirVVersion.Value)
        {
            error = $"SPIR-V version 0x{version:X8} exceeds maximum supported version 0x{options.MaxSpirVVersion.Value:X8}.";
            return false;
        }

        uint bound = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(12, 4));
        uint schema = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(16, 4));
        if (bound <= 1u || schema != 0u)
        {
            error = $"Invalid SPIR-V header (bound={bound}, schema={schema}).";
            return false;
        }

        int wordCount = spirvBytes.Length >> 2;
        uint[]? bigEndianWords = null;
        ulong[]? rentedBitset = null;

        try
        {
            ReadOnlySpan<uint> words;
            if (BitConverter.IsLittleEndian)
            {
                words = MemoryMarshal.Cast<byte, uint>(spirvBytes);
            }
            else
            {
                bigEndianWords = ArrayPool<uint>.Shared.Rent(wordCount);
                for (int i = 0; i < wordCount; i++)
                {
                    bigEndianWords[i] = BinaryPrimitives.ReadUInt32LittleEndian(spirvBytes.Slice(i * 4, 4));
                }
                words = bigEndianWords.AsSpan(0, wordCount);
            }

            HashSet<uint>? fallbackDefinedIds = null;
            if (bound <= BitsetBoundThreshold)
            {
                int bitsetLength = (int)((bound + 63u) >> 6);
                rentedBitset = ArrayPool<ulong>.Shared.Rent(bitsetLength);
                rentedBitset.AsSpan(0, bitsetLength).Clear();
            }
            else
            {
                fallbackDefinedIds = new HashSet<uint>();
            }

            int cursor = SpirVConstants.HeaderWordCount;
            int instCount = 0;
            var capabilities = new List<uint>();
            var extensions = new List<string>();
            var execModels = new List<uint>();
            var execModes = new List<uint>();
            var entryPoints = new List<SpirVEntryPointInfo>();
            var definedFunctionIds = new HashSet<uint>();
            List<uint>? entryPointInterfaceIds = null;
            bool hasMemoryModel = false;
            bool inFunction = false;
            bool inBlock = false;
            bool blockTerminated = false;
            bool hasGroupDecorations = false;
            int functionCount = 0;
            int basicBlockCount = 0;
            int blocksInCurrentFunction = 0;
            var structTypes = new Dictionary<uint, uint[]>();
            var matrixTypes = new HashSet<uint>();
            var arrayTypes = new Dictionary<uint, uint>();
            var runtimeArrayTypes = new Dictionary<uint, uint>();
            var pointerTypes = new Dictionary<uint, (uint StorageClass, uint PointeeType)>();
            var blockTypes = new HashSet<uint>();
            var arrayStrideTypes = new HashSet<uint>();
            var memberBuiltIns = new HashSet<(uint StructId, uint MemberIdx)>();
            var memberOffsets = new HashSet<(uint StructId, uint MemberIdx)>();
            var memberMatrixStrides = new HashSet<(uint StructId, uint MemberIdx)>();
            var memberMajorOrder = new HashSet<(uint StructId, uint MemberIdx)>();
            var interfaceBlockVars = new List<(uint PtrTypeId, uint StorageClass)>();

            while (cursor < wordCount)
            {
                uint headerWord = words[cursor];
                int len = (int)(headerWord >> 16);
                uint opcode = headerWord & 0xFFFFu;
                if (len <= 0 || cursor + len > wordCount)
                {
                    error = $"Invalid SPIR-V instruction word count {len} at word {cursor} (opcode {opcode}, total words {wordCount}).";
                    return false;
                }

                switch (opcode)
                {
                    case SpirVOp.Nop:
                        if (len != 1)
                        {
                            error = $"Malformed OpNop word count {len} at word {cursor}.";
                            return false;
                        }
                        if (inFunction && (!inBlock || blockTerminated))
                        {
                            error = $"Instruction opcode {opcode} at word {cursor} appeared outside an active SPIR-V basic block.";
                            return false;
                        }
                        break;

                    case SpirVOp.Undef:
                        if (len != 3)
                        {
                            error = $"Malformed OpUndef word count {len} at word {cursor}.";
                            return false;
                        }
                        if (inFunction && (!inBlock || blockTerminated))
                        {
                            error = $"Instruction opcode {opcode} at word {cursor} appeared outside an active SPIR-V basic block.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpUndef result type ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        if (!ValidateDefinedResultId(words[cursor + 2], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                        {
                            return false;
                        }
                        break;

                    case SpirVOp.SourceContinued:
                    case SpirVOp.SourceExtension:
                    case SpirVOp.ModuleProcessed:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction opcode {opcode} at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 2)
                        {
                            error = $"Malformed debug/source instruction opcode {opcode} word count {len} at word {cursor}.";
                            return false;
                        }
                        if (!TryDecodeSpirVString(words.Slice(cursor + 1, len - 1), options.RequireStrictStringTermination, out _, out _))
                        {
                            error = $"Unterminated SPIR-V debug/source string at word {cursor}.";
                            return false;
                        }
                        break;

                    case SpirVOp.Source:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpSource at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 3)
                        {
                            error = $"Malformed OpSource word count {len} at word {cursor}.";
                            return false;
                        }
                        if (len >= 4 && (words[cursor + 3] == 0u || words[cursor + 3] >= bound))
                        {
                            error = $"OpSource file ID {words[cursor + 3]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        break;

                    case SpirVOp.Line:
                        if (len != 4)
                        {
                            error = $"Malformed OpLine word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpLine file ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        break;

                    case SpirVOp.NoLine:
                        if (len != 1)
                        {
                            error = $"Malformed OpNoLine word count {len} at word {cursor}.";
                            return false;
                        }
                        break;

                    case SpirVOp.Name:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpName at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 3)
                        {
                            error = $"Malformed OpName word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpName target ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        if (!TryDecodeSpirVString(words.Slice(cursor + 2, len - 2), options.RequireStrictStringTermination, out _, out _))
                        {
                            error = $"Unterminated SPIR-V OpName string at word {cursor}.";
                            return false;
                        }
                        break;

                    case SpirVOp.MemberName:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpMemberName at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 4)
                        {
                            error = $"Malformed OpMemberName word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpMemberName target ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        if (!TryDecodeSpirVString(words.Slice(cursor + 3, len - 3), options.RequireStrictStringTermination, out _, out _))
                        {
                            error = $"Unterminated SPIR-V OpMemberName string at word {cursor}.";
                            return false;
                        }
                        break;

                    case SpirVOp.String:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpString at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 3)
                        {
                            error = $"Malformed OpString word count {len} at word {cursor}.";
                            return false;
                        }
                        if (!ValidateDefinedResultId(words[cursor + 1], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                        {
                            return false;
                        }
                        if (!TryDecodeSpirVString(words.Slice(cursor + 2, len - 2), options.RequireStrictStringTermination, out _, out _))
                        {
                            error = $"Unterminated SPIR-V OpString literal at word {cursor}.";
                            return false;
                        }
                        break;

                    case SpirVOp.Extension:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpExtension at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 2)
                        {
                            error = $"Malformed OpExtension word count {len} at word {cursor}.";
                            return false;
                        }
                        if (!TryDecodeSpirVString(words.Slice(cursor + 1, len - 1), options.RequireStrictStringTermination, out string extName, out _))
                        {
                            error = $"Unterminated SPIR-V OpExtension string at word {cursor}.";
                            return false;
                        }
                        extensions.Add(extName);
                        break;

                    case SpirVOp.ExtInstImport:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpExtInstImport at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 3)
                        {
                            error = $"Malformed OpExtInstImport word count {len} at word {cursor}.";
                            return false;
                        }
                        if (!ValidateDefinedResultId(words[cursor + 1], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                        {
                            return false;
                        }
                        if (!TryDecodeSpirVString(words.Slice(cursor + 2, len - 2), options.RequireStrictStringTermination, out _, out _))
                        {
                            error = $"Unterminated SPIR-V OpExtInstImport string at word {cursor}.";
                            return false;
                        }
                        break;

                    case SpirVOp.MemoryModel:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpMemoryModel at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (hasMemoryModel)
                        {
                            error = $"Duplicate SPIR-V OpMemoryModel at word {cursor}.";
                            return false;
                        }
                        if (len != 3)
                        {
                            error = $"Malformed OpMemoryModel word count {len} at word {cursor}.";
                            return false;
                        }
                        hasMemoryModel = true;
                        break;

                    case SpirVOp.EntryPoint:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpEntryPoint at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 4)
                        {
                            error = $"Malformed OpEntryPoint word count {len} at word {cursor}.";
                            return false;
                        }
                        {
                            uint execModel = words[cursor + 1];
                            uint entryFnId = words[cursor + 2];
                            if (entryFnId == 0u || entryFnId >= bound)
                            {
                                error = $"OpEntryPoint target ID {entryFnId} out of bound {bound} at word {cursor}.";
                                return false;
                            }
                            if (!TryDecodeSpirVString(words.Slice(cursor + 3, len - 3), options.RequireStrictStringTermination, out string entryName, out int nameWordCount))
                            {
                                error = $"Unterminated SPIR-V entry point string at word {cursor}.";
                                return false;
                            }
                            int ifaceStart = cursor + 3 + nameWordCount;
                            for (int ifaceIdx = ifaceStart; ifaceIdx < cursor + len; ifaceIdx++)
                            {
                                uint ifaceId = words[ifaceIdx];
                                if (ifaceId == 0u || ifaceId >= bound)
                                {
                                    error = $"OpEntryPoint interface ID {ifaceId} out of bound {bound} at word {cursor}.";
                                    return false;
                                }
                                (entryPointInterfaceIds ??= new List<uint>()).Add(ifaceId);
                            }
                            execModels.Add(execModel);
                            entryPoints.Add(new SpirVEntryPointInfo(execModel, entryFnId, entryName));
                        }
                        break;

                    case SpirVOp.ExecutionMode:
                    case SpirVOp.ExecutionModeId:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction opcode {opcode} at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 3)
                        {
                            error = $"Malformed OpExecutionMode word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpExecutionMode target ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        execModes.Add(words[cursor + 2]);
                        break;

                    case SpirVOp.Capability:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpCapability at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len != 2)
                        {
                            error = $"Malformed OpCapability word count {len} at word {cursor}.";
                            return false;
                        }
                        capabilities.Add(words[cursor + 1]);
                        break;

                    case >= SpirVOp.TypeVoid and <= SpirVOp.TypePipe:
                    case SpirVOp.DecorationGroup:
                    case 322u: // OpTypePipeStorage
                    case 327u: // OpTypeNamedBarrier
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V declaration opcode {opcode} at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 2)
                        {
                            error = $"Malformed type/group declaration opcode {opcode} word count {len} at word {cursor}.";
                            return false;
                        }
                        if (!ValidateDefinedResultId(words[cursor + 1], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                        {
                            return false;
                        }
                        if (opcode == SpirVOp.TypeStruct)
                        {
                            int memberCount = len - 2;
                            var members = memberCount > 0 ? words.Slice(cursor + 2, memberCount).ToArray() : Array.Empty<uint>();
                            structTypes[words[cursor + 1]] = members;
                        }
                        else if (opcode == SpirVOp.TypeMatrix && len >= 4)
                        {
                            matrixTypes.Add(words[cursor + 1]);
                        }
                        else if (opcode == SpirVOp.TypeArray && len >= 4)
                        {
                            arrayTypes[words[cursor + 1]] = words[cursor + 2];
                        }
                        else if (opcode == SpirVOp.TypeRuntimeArray && len == 3)
                        {
                            runtimeArrayTypes[words[cursor + 1]] = words[cursor + 2];
                        }
                        else if (opcode == SpirVOp.TypePointer && len >= 4)
                        {
                            pointerTypes[words[cursor + 1]] = (words[cursor + 2], words[cursor + 3]);
                        }
                        break;

                    case SpirVOp.TypeForwardPointer:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V instruction OpTypeForwardPointer at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len != 3)
                        {
                            error = $"Malformed OpTypeForwardPointer word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpTypeForwardPointer target ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        break;

                    case >= SpirVOp.ConstantTrue and <= SpirVOp.ConstantNull:
                    case >= SpirVOp.SpecConstantTrue and <= SpirVOp.SpecConstantOp:
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V constant declaration opcode {opcode} at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 3)
                        {
                            error = $"Malformed constant declaration opcode {opcode} word count {len} at word {cursor}.";
                            return false;
                        }
                        if (!ValidateDefinedResultId(words[cursor + 2], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                        {
                            return false;
                        }
                        break;

                    case SpirVOp.Function:
                        if (inFunction || len != 5)
                        {
                            error = $"Invalid OpFunction at word {cursor} (nested={inFunction}, len={len}).";
                            return false;
                        }
                        if (!ValidateDefinedResultId(words[cursor + 2], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                        {
                            return false;
                        }
                        definedFunctionIds.Add(words[cursor + 2]);
                        inFunction = true;
                        inBlock = false;
                        blockTerminated = false;
                        blocksInCurrentFunction = 0;
                        functionCount++;
                        break;

                    case SpirVOp.FunctionParameter:
                        if (!inFunction || blocksInCurrentFunction != 0 || len != 3)
                        {
                            error = $"Invalid OpFunctionParameter at word {cursor} (inFunction={inFunction}, blocks={blocksInCurrentFunction}, len={len}).";
                            return false;
                        }
                        if (!ValidateDefinedResultId(words[cursor + 2], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                        {
                            return false;
                        }
                        break;

                    case SpirVOp.FunctionEnd:
                        if (!inFunction || len != 1 || (inBlock && !blockTerminated))
                        {
                            error = $"Invalid OpFunctionEnd at word {cursor} (inFunction={inFunction}, inBlock={inBlock}, blockTerminated={blockTerminated}, len={len}).";
                            return false;
                        }
                        inFunction = false;
                        inBlock = false;
                        blockTerminated = false;
                        break;

                    case SpirVOp.Label:
                        if (!inFunction || len != 2 || (inBlock && !blockTerminated))
                        {
                            error = $"Invalid OpLabel at word {cursor} (inFunction={inFunction}, prevBlockTerminated={blockTerminated}, len={len}).";
                            return false;
                        }
                        if (!ValidateDefinedResultId(words[cursor + 1], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                        {
                            return false;
                        }
                        inBlock = true;
                        blockTerminated = false;
                        blocksInCurrentFunction++;
                        basicBlockCount++;
                        break;

                    case SpirVOp.Branch:
                        if (!inFunction || !inBlock || blockTerminated)
                        {
                            error = $"Invalid SPIR-V block terminator opcode {opcode} at word {cursor}.";
                            return false;
                        }
                        if (len != 2)
                        {
                            error = $"Malformed OpBranch word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpBranch target label ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        blockTerminated = true;
                        break;

                    case SpirVOp.BranchConditional:
                        if (!inFunction || !inBlock || blockTerminated)
                        {
                            error = $"Invalid SPIR-V block terminator opcode {opcode} at word {cursor}.";
                            return false;
                        }
                        if (len < 4)
                        {
                            error = $"Malformed OpBranchConditional word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpBranchConditional condition ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 2] == 0u || words[cursor + 2] >= bound ||
                            words[cursor + 3] == 0u || words[cursor + 3] >= bound)
                        {
                            error = $"OpBranchConditional target label ID out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        blockTerminated = true;
                        break;

                    case SpirVOp.Switch:
                        if (!inFunction || !inBlock || blockTerminated)
                        {
                            error = $"Invalid SPIR-V block terminator opcode {opcode} at word {cursor}.";
                            return false;
                        }
                        if (len < 3 || (len & 1) == 0)
                        {
                            error = $"Malformed OpSwitch word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpSwitch selector ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 2] == 0u || words[cursor + 2] >= bound)
                        {
                            error = $"OpSwitch default target label ID {words[cursor + 2]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        for (int caseIdx = cursor + 4; caseIdx < cursor + len; caseIdx += 2)
                        {
                            uint targetLabel = words[caseIdx];
                            if (targetLabel == 0u || targetLabel >= bound)
                            {
                                error = $"OpSwitch target label ID {targetLabel} out of bound {bound} at word {cursor}.";
                                return false;
                            }
                        }
                        blockTerminated = true;
                        break;

                    case SpirVOp.Kill:
                    case SpirVOp.Return:
                    case SpirVOp.Unreachable:
                    case SpirVOp.TerminateInvocation:
                        if (!inFunction || !inBlock || blockTerminated)
                        {
                            error = $"Invalid SPIR-V block terminator opcode {opcode} at word {cursor}.";
                            return false;
                        }
                        if (len != 1)
                        {
                            error = $"Malformed SPIR-V terminator opcode {opcode} word count {len} at word {cursor}.";
                            return false;
                        }
                        blockTerminated = true;
                        break;

                    case SpirVOp.DemoteToHelperInvocation:
                        if (!inFunction || !inBlock || blockTerminated)
                        {
                            error = $"Invalid OpDemoteToHelperInvocation at word {cursor}.";
                            return false;
                        }
                        if (len != 1)
                        {
                            error = $"Malformed OpDemoteToHelperInvocation word count {len} at word {cursor}.";
                            return false;
                        }
                        break;

                    case SpirVOp.ReturnValue:
                        if (!inFunction || !inBlock || blockTerminated)
                        {
                            error = $"Invalid SPIR-V block terminator opcode {opcode} at word {cursor}.";
                            return false;
                        }
                        if (len != 2)
                        {
                            error = $"Malformed OpReturnValue word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpReturnValue operand ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        blockTerminated = true;
                        break;

                    case SpirVOp.Variable:
                        if (len < 4)
                        {
                            error = $"Malformed OpVariable word count {len} at word {cursor}.";
                            return false;
                        }
                        if (!ValidateDefinedResultId(words[cursor + 2], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                        {
                            return false;
                        }
                        if (words[cursor + 3] == SpirVStorageClass.Function)
                        {
                            if (!inFunction || !inBlock || blocksInCurrentFunction != 1 || blockTerminated)
                            {
                                error = $"Function-scope OpVariable at word {cursor} must appear in the function entry block.";
                                return false;
                            }
                        }
                        else if (inFunction)
                        {
                            error = $"Non-Function OpVariable (storage class {words[cursor + 3]}) at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        else if (words[cursor + 3] is SpirVStorageClass.Uniform or SpirVStorageClass.StorageBuffer or SpirVStorageClass.PushConstant)
                        {
                            interfaceBlockVars.Add((words[cursor + 1], words[cursor + 3]));
                        }
                        break;

                    case SpirVOp.Decorate:
                    case SpirVOp.DecorateId:
                    case 5632u: // OpDecorateString
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V annotation opcode {opcode} at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 3)
                        {
                            error = $"Malformed OpDecorate word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"Decoration target ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        if (opcode == SpirVOp.Decorate)
                        {
                            uint dec = words[cursor + 2];
                            if (dec is SpirVDecoration.Block or SpirVDecoration.BufferBlock)
                            {
                                blockTypes.Add(words[cursor + 1]);
                            }
                            else if (dec == SpirVDecoration.ArrayStride && len >= 4)
                            {
                                arrayStrideTypes.Add(words[cursor + 1]);
                            }
                        }
                        break;

                    case SpirVOp.MemberDecorate:
                    case 5633u: // OpMemberDecorateString
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V annotation opcode {opcode} at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 4)
                        {
                            error = $"Malformed OpMemberDecorate word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"Decoration target ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        if (opcode == SpirVOp.MemberDecorate)
                        {
                            uint dec = words[cursor + 3];
                            if (dec == SpirVDecoration.BuiltIn)
                            {
                                memberBuiltIns.Add((words[cursor + 1], words[cursor + 2]));
                            }
                            else if (dec == SpirVDecoration.Offset && len >= 5)
                            {
                                memberOffsets.Add((words[cursor + 1], words[cursor + 2]));
                            }
                            else if (dec == SpirVDecoration.MatrixStride && len >= 5)
                            {
                                memberMatrixStrides.Add((words[cursor + 1], words[cursor + 2]));
                            }
                            else if (dec is SpirVDecoration.ColMajor or SpirVDecoration.RowMajor)
                            {
                                memberMajorOrder.Add((words[cursor + 1], words[cursor + 2]));
                            }
                        }
                        break;

                    case SpirVOp.GroupDecorate:
                        hasGroupDecorations = true;
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V annotation OpGroupDecorate at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 2)
                        {
                            error = $"Malformed OpGroupDecorate word count {len} at word {cursor}.";
                            return false;
                        }
                        for (int idx = cursor + 1; idx < cursor + len; idx++)
                        {
                            if (words[idx] == 0u || words[idx] >= bound)
                            {
                                error = $"OpGroupDecorate ID {words[idx]} out of bound {bound} at word {cursor}.";
                                return false;
                            }
                        }
                        break;

                    case SpirVOp.GroupMemberDecorate:
                        hasGroupDecorations = true;
                        if (inFunction)
                        {
                            error = $"Module-scope SPIR-V annotation OpGroupMemberDecorate at word {cursor} cannot appear inside a function.";
                            return false;
                        }
                        if (len < 2 || (len & 1) != 0)
                        {
                            error = $"Malformed OpGroupMemberDecorate word count {len} at word {cursor}.";
                            return false;
                        }
                        if (words[cursor + 1] == 0u || words[cursor + 1] >= bound)
                        {
                            error = $"OpGroupMemberDecorate group ID {words[cursor + 1]} out of bound {bound} at word {cursor}.";
                            return false;
                        }
                        for (int idx = cursor + 2; idx < cursor + len; idx += 2)
                        {
                            if (words[idx] == 0u || words[idx] >= bound)
                            {
                                error = $"OpGroupMemberDecorate target ID {words[idx]} out of bound {bound} at word {cursor}.";
                                return false;
                            }
                        }
                        break;

                    default:
                        if (!inFunction)
                        {
                            error = $"Executable SPIR-V instruction opcode {opcode} at word {cursor} cannot appear outside a function.";
                            return false;
                        }
                        if (!inBlock || blockTerminated)
                        {
                            error = $"Instruction opcode {opcode} at word {cursor} appeared outside an active SPIR-V basic block.";
                            return false;
                        }
                        if (TryGetStandardResultIdWord(opcode, len, out int resWordIdx))
                        {
                            if (!ValidateDefinedResultId(words[cursor + resWordIdx], bound, rentedBitset, fallbackDefinedIds, opcode, cursor, out error))
                            {
                                return false;
                            }
                        }
                        break;
                }

                cursor += len;
                instCount++;
            }

            if (inFunction)
            {
                error = "Unterminated SPIR-V OpFunction (missing OpFunctionEnd).";
                return false;
            }
            if (!hasMemoryModel)
            {
                error = "SPIR-V module is missing OpMemoryModel.";
                return false;
            }
            if (entryPoints.Count == 0)
            {
                error = "SPIR-V module is missing OpEntryPoint.";
                return false;
            }

            for (int i = 0; i < entryPoints.Count; i++)
            {
                var ep = entryPoints[i];
                if (!definedFunctionIds.Contains(ep.FunctionId))
                {
                    error = $"SPIR-V OpEntryPoint '{ep.Name}' references undefined OpFunction ID %{ep.FunctionId}.";
                    return false;
                }
            }

            if (entryPointInterfaceIds != null)
            {
                for (int i = 0; i < entryPointInterfaceIds.Count; i++)
                {
                    uint ifaceId = entryPointInterfaceIds[i];
                    if (!IsIdDefined(ifaceId, rentedBitset, fallbackDefinedIds))
                    {
                        error = $"SPIR-V OpEntryPoint references undefined interface ID %{ifaceId}.";
                        return false;
                    }
                }
            }

            if (!hasGroupDecorations && interfaceBlockVars.Count > 0)
            {
                if (!ValidateInterfaceBlockLayouts(
                    interfaceBlockVars,
                    pointerTypes,
                    structTypes,
                    matrixTypes,
                    arrayTypes,
                    runtimeArrayTypes,
                    blockTypes,
                    arrayStrideTypes,
                    memberBuiltIns,
                    memberOffsets,
                    memberMatrixStrides,
                    memberMajorOrder,
                    out error))
                {
                    return false;
                }
            }

            if (!ValidateExpectedEntryPoint(entryPoints, options, out error))
            {
                return false;
            }

            result = new SpirVValidationResult(version, bound, instCount, capabilities)
            {
                Extensions = extensions,
                ExecutionModels = execModels,
                ExecutionModes = execModes,
                EntryPoints = entryPoints,
                FunctionCount = functionCount,
                BasicBlockCount = basicBlockCount
            };
            return true;
        }
        finally
        {
            if (rentedBitset != null)
            {
                ArrayPool<ulong>.Shared.Return(rentedBitset);
            }
            if (bigEndianWords != null)
            {
                ArrayPool<uint>.Shared.Return(bigEndianWords);
            }
        }
    }

    internal static bool TryDecodeSpirVString(
        ReadOnlySpan<uint> words,
        bool requireNulTermination,
        out string value,
        out int consumedWordCount)
    {
        if (words.IsEmpty)
        {
            value = string.Empty;
            consumedWordCount = 0;
            return !requireNulTermination;
        }

        if (BitConverter.IsLittleEndian)
        {
            ReadOnlySpan<byte> bytes = MemoryMarshal.AsBytes(words);
            int nul = bytes.IndexOf((byte)0);
            if (nul < 0)
            {
                if (requireNulTermination)
                {
                    value = string.Empty;
                    consumedWordCount = 0;
                    return false;
                }
                value = Encoding.UTF8.GetString(bytes);
                consumedWordCount = words.Length;
                return true;
            }

            value = Encoding.UTF8.GetString(bytes.Slice(0, nul));
            consumedWordCount = (nul + 4) >> 2;
            return true;
        }

        int totalBytes = words.Length * sizeof(uint);
        byte[] rented = ArrayPool<byte>.Shared.Rent(totalBytes);
        try
        {
            Span<byte> bytes = rented.AsSpan(0, totalBytes);
            for (int i = 0; i < words.Length; i++)
            {
                BinaryPrimitives.WriteUInt32LittleEndian(bytes.Slice(i * 4, 4), words[i]);
            }
            int nul = bytes.IndexOf((byte)0);
            if (nul < 0)
            {
                if (requireNulTermination)
                {
                    value = string.Empty;
                    consumedWordCount = 0;
                    return false;
                }
                value = Encoding.UTF8.GetString(bytes);
                consumedWordCount = words.Length;
                return true;
            }

            value = Encoding.UTF8.GetString(bytes.Slice(0, nul));
            consumedWordCount = (nul + 4) >> 2;
            return true;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static bool ValidateExpectedEntryPoint(
        List<SpirVEntryPointInfo> entryPoints,
        SpirVValidationOptions options,
        out string? error)
    {
        error = null;
        if (!options.ExpectedExecutionModel.HasValue && options.ExpectedEntryPoint == null)
        {
            return true;
        }

        bool foundNameMatch = false;
        bool foundModelMatch = false;
        for (int i = 0; i < entryPoints.Count; i++)
        {
            var ep = entryPoints[i];
            bool nameOk = options.ExpectedEntryPoint == null
                || ep.Name.Equals(options.ExpectedEntryPoint, StringComparison.Ordinal);
            bool modelOk = !options.ExpectedExecutionModel.HasValue
                || ep.ExecutionModel == options.ExpectedExecutionModel.Value;

            if (nameOk && modelOk)
            {
                return true;
            }
            if (nameOk && options.ExpectedEntryPoint != null)
            {
                foundNameMatch = true;
            }
            if (modelOk && options.ExpectedExecutionModel.HasValue)
            {
                foundModelMatch = true;
            }
        }

        if (options.ExpectedEntryPoint != null && options.ExpectedExecutionModel.HasValue)
        {
            error = foundNameMatch
                ? $"SPIR-V entry point '{options.ExpectedEntryPoint}' does not match requested execution model {options.ExpectedExecutionModel.Value}."
                : $"SPIR-V entry point '{options.ExpectedEntryPoint}' for execution model {options.ExpectedExecutionModel.Value} was not found.";
            return false;
        }

        if (options.ExpectedEntryPoint != null)
        {
            error = $"SPIR-V entry point '{options.ExpectedEntryPoint}' was not found.";
            return false;
        }

        if (!foundModelMatch && options.ExpectedExecutionModel.HasValue)
        {
            error = $"SPIR-V module has no entry point matching execution model {options.ExpectedExecutionModel.Value}.";
            return false;
        }

        return true;
    }

    private static bool ValidateDefinedResultId(
        uint id,
        uint bound,
        ulong[]? bitset,
        HashSet<uint>? fallbackSet,
        uint opcode,
        int wordIndex,
        out string? error)
    {
        error = null;
        if (id == 0u || id >= bound)
        {
            error = $"SPIR-V result ID {id} for opcode {opcode} at word {wordIndex} is outside valid range [1, {bound}).";
            return false;
        }

        if (bitset != null)
        {
            int wordIdx = (int)(id >> 6);
            ulong mask = 1UL << (int)(id & 63u);
            if ((bitset[wordIdx] & mask) != 0UL)
            {
                error = $"Duplicate SPIR-V result ID %{id} defined by opcode {opcode} at word {wordIndex}.";
                return false;
            }
            bitset[wordIdx] |= mask;
            return true;
        }

        if (!fallbackSet!.Add(id))
        {
            error = $"Duplicate SPIR-V result ID %{id} defined by opcode {opcode} at word {wordIndex}.";
            return false;
        }
        return true;
    }

    private static bool IsIdDefined(uint id, ulong[]? bitset, HashSet<uint>? fallbackSet)
    {
        if (bitset != null)
        {
            int wordIdx = (int)(id >> 6);
            ulong mask = 1UL << (int)(id & 63u);
            return (bitset[wordIdx] & mask) != 0UL;
        }

        return fallbackSet!.Contains(id);
    }

    private static bool ValidateInterfaceBlockLayouts(
        List<(uint PtrTypeId, uint StorageClass)> interfaceBlockVars,
        Dictionary<uint, (uint StorageClass, uint PointeeType)> pointerTypes,
        Dictionary<uint, uint[]> structTypes,
        HashSet<uint> matrixTypes,
        Dictionary<uint, uint> arrayTypes,
        Dictionary<uint, uint> runtimeArrayTypes,
        HashSet<uint> blockTypes,
        HashSet<uint> arrayStrideTypes,
        HashSet<(uint StructId, uint MemberIdx)> memberBuiltIns,
        HashSet<(uint StructId, uint MemberIdx)> memberOffsets,
        HashSet<(uint StructId, uint MemberIdx)> memberMatrixStrides,
        HashSet<(uint StructId, uint MemberIdx)> memberMajorOrder,
        out string? error)
    {
        error = null;
        var validatedStructs = new HashSet<uint>();
        var visitingStructs = new HashSet<uint>();

        for (int i = 0; i < interfaceBlockVars.Count; i++)
        {
            var (ptrTypeId, storageClass) = interfaceBlockVars[i];
            if (!pointerTypes.TryGetValue(ptrTypeId, out var ptrInfo))
            {
                continue;
            }

            uint baseType = ptrInfo.PointeeType;
            while (arrayTypes.TryGetValue(baseType, out uint arrElem) ||
                   runtimeArrayTypes.TryGetValue(baseType, out arrElem))
            {
                baseType = arrElem;
            }

            if (!structTypes.ContainsKey(baseType))
            {
                continue;
            }

            if (!blockTypes.Contains(baseType))
            {
                error = $"SPIR-V interface block struct %{baseType} (storage class {storageClass}) is missing Block or BufferBlock decoration.";
                return false;
            }

            if (!ValidateLayoutStructRecursive(
                baseType,
                structTypes,
                matrixTypes,
                arrayTypes,
                runtimeArrayTypes,
                arrayStrideTypes,
                memberBuiltIns,
                memberOffsets,
                memberMatrixStrides,
                memberMajorOrder,
                validatedStructs,
                visitingStructs,
                out error))
            {
                return false;
            }
        }

        return true;
    }

    private static bool ValidateLayoutStructRecursive(
        uint structId,
        Dictionary<uint, uint[]> structTypes,
        HashSet<uint> matrixTypes,
        Dictionary<uint, uint> arrayTypes,
        Dictionary<uint, uint> runtimeArrayTypes,
        HashSet<uint> arrayStrideTypes,
        HashSet<(uint StructId, uint MemberIdx)> memberBuiltIns,
        HashSet<(uint StructId, uint MemberIdx)> memberOffsets,
        HashSet<(uint StructId, uint MemberIdx)> memberMatrixStrides,
        HashSet<(uint StructId, uint MemberIdx)> memberMajorOrder,
        HashSet<uint> validatedStructs,
        HashSet<uint> visitingStructs,
        out string? error)
    {
        error = null;
        if (validatedStructs.Contains(structId) || !visitingStructs.Add(structId))
        {
            return true;
        }

        uint[] members = structTypes[structId];
        for (int m = 0; m < members.Length; m++)
        {
            uint memberIdx = (uint)m;
            if (memberBuiltIns.Contains((structId, memberIdx)))
            {
                continue;
            }

            if (!memberOffsets.Contains((structId, memberIdx)))
            {
                error = $"SPIR-V layout struct %{structId} member {memberIdx} is missing required Offset decoration.";
                return false;
            }

            uint memberType = members[m];
            while (true)
            {
                if (arrayTypes.TryGetValue(memberType, out uint elemType) ||
                    runtimeArrayTypes.TryGetValue(memberType, out elemType))
                {
                    if (!arrayStrideTypes.Contains(memberType))
                    {
                        error = $"SPIR-V layout array type %{memberType} referenced by struct %{structId} member {memberIdx} is missing required ArrayStride decoration.";
                        return false;
                    }
                    memberType = elemType;
                    continue;
                }
                break;
            }

            if (matrixTypes.Contains(memberType))
            {
                if (!memberMatrixStrides.Contains((structId, memberIdx)))
                {
                    error = $"SPIR-V layout struct %{structId} matrix member {memberIdx} is missing required MatrixStride decoration.";
                    return false;
                }
                if (!memberMajorOrder.Contains((structId, memberIdx)))
                {
                    error = $"SPIR-V layout struct %{structId} matrix member {memberIdx} is missing required ColMajor or RowMajor decoration.";
                    return false;
                }
            }

            if (structTypes.ContainsKey(memberType))
            {
                if (!ValidateLayoutStructRecursive(
                    memberType,
                    structTypes,
                    matrixTypes,
                    arrayTypes,
                    runtimeArrayTypes,
                    arrayStrideTypes,
                    memberBuiltIns,
                    memberOffsets,
                    memberMatrixStrides,
                    memberMajorOrder,
                    validatedStructs,
                    visitingStructs,
                    out error))
                {
                    return false;
                }
            }
        }

        visitingStructs.Remove(structId);
        validatedStructs.Add(structId);
        return true;
    }

    private static bool TryGetStandardResultIdWord(uint opcode, int len, out int wordIndex)
    {
        wordIndex = 2;
        if (len < 3) return false;

        // Standard SPIR-V instructions with [ResultType, ResultId, ...] layout.
        return opcode is SpirVOp.Undef
            or SpirVOp.ExtInst
            or SpirVOp.FunctionCall
            or SpirVOp.ImageTexelPointer
            or SpirVOp.Load
            or (>= SpirVOp.AccessChain and <= SpirVOp.InBoundsPtrAccessChain)
            or (>= SpirVOp.VectorExtractDynamic and <= SpirVOp.Transpose)
            or (>= SpirVOp.SampledImage and <= SpirVOp.ImageRead)
            or (>= SpirVOp.Image and <= SpirVOp.ImageQuerySamples)
            or (>= SpirVOp.ConvertFToU and <= SpirVOp.Bitcast)
            or (>= SpirVOp.SNegate and <= SpirVOp.SMulExtended)
            or (>= SpirVOp.Any and <= SpirVOp.FUnordGreaterThanEqual)
            or (>= SpirVOp.ShiftRightLogical and <= SpirVOp.BitCount)
            or (>= SpirVOp.DPdx and <= SpirVOp.FwidthCoarse)
            or SpirVOp.AtomicLoad
            or (>= SpirVOp.AtomicExchange and <= SpirVOp.AtomicXor)
            or SpirVOp.Phi
            or 259u // OpGroupAsyncCopy
            or (>= 261u and <= 271u) // OpGroupAll..OpGroupSMax
            or (>= 305u and <= 316u) // OpImageSparse*
            or 318u // OpAtomicFlagTestAndSet
            or 320u // OpImageSparseRead
            or 321u // OpSizeOf
            or (>= SpirVOp.GroupNonUniformElect and <= SpirVOp.GroupNonUniformQuadSwap)
            or 4421u or 4422u or 4428u or 4429u or 4430u or 4432u; // OpSubgroup*KHR
    }
}
