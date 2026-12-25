using System;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.IO;
using System.Text;
using AssetStudio.Avalonia.Services.Dxbc;

namespace AssetStudio.Avalonia.Services.Dxil;

/// <summary>
/// Bounds-checked pure-C# parser for DXBC-wrapped DXIL containers (Shader Model 6.x).
/// Parses the DXIL program header, LLVM bitcode slice, ISG1/OSG1/PSG1 signatures,
/// PSV0 Pipeline State Validation metadata, SFI0 feature flags, HASH, RDEF, and STAT chunks.
/// </summary>
internal static class DxilContainerParser
{
    private const uint DxilMagicFourCc = 0x4C495844u; // "DXIL"
    private const uint LlvmBitcodeMagic = 0xDEC04342u; // 'B','C',0xC0,0xDE
    private const uint LlvmBitcodeWrapperMagic = 0x0B17C0DEu;
    private const int MinDxilProgramHeaderBytes = 24;

    /// <summary>
    /// Fast structural check verifying whether a DXBC container holds a non-stub DXIL program header.
    /// Returns false for dummy/placeholder DXIL chunks (e.g. truncated payloads lacking the 24-byte header).
    /// </summary>
    internal static bool TryPeekProgramHeader(ReadOnlySpan<byte> containerBytes, out DxilProgramHeader header)
    {
        header = default;
        if (!TryLocateDxilChunk(containerBytes, out var dxilPayload))
        {
            return false;
        }
        return TryParseProgramHeader(dxilPayload, out header, out _);
    }

    internal static DxilContainer Parse(byte[] containerBytes)
    {
        ArgumentNullException.ThrowIfNull(containerBytes);
        return Parse(containerBytes.AsSpan());
    }

    internal static DxilContainerMetadata InspectMetadata(ReadOnlySpan<byte> containerBytes)
    {
        var container = Parse(containerBytes);
        return new DxilContainerMetadata(
            container.Header,
            container.Psv,
            container.FeatureFlags,
            container.ShaderHash,
            container.InputSignatures.Count,
            container.OutputSignatures.Count,
            container.PatchConstantSignatures.Count,
            container.Header.GetRasterSpirVDiagnostic());
    }

    internal static DxilContainer Parse(ReadOnlySpan<byte> containerBytes)
    {
        if (containerBytes.Length < 32 || !containerBytes[..4].SequenceEqual("DXBC"u8))
        {
            throw new InvalidDataException("Invalid DXIL container magic header (expected 'DXBC').");
        }

        uint totalSize = ReadUInt(containerBytes, 24);
        if (totalSize < 32 || totalSize > (uint)containerBytes.Length)
        {
            throw new InvalidDataException($"DXIL container size mismatch: header={totalSize}, actual={containerBytes.Length}.");
        }
        var data = containerBytes[..(int)totalSize];

        uint chunkCount = ReadUInt(data, 28);
        if (chunkCount == 0 || 32UL + (ulong)chunkCount * 4UL > (ulong)data.Length)
        {
            throw new InvalidDataException($"Invalid DXIL container chunk count {chunkCount}.");
        }

        ReadOnlySpan<byte> dxilChunk = default;
        List<DxbcSignatureElement> inputs = [];
        List<DxbcSignatureElement> outputs = [];
        List<DxbcSignatureElement> patchConstants = [];
        DxilPsvInfo? psv = null;
        DxilRdefInfo? rdef = null;
        DxilStatInfo? stat = null;
        ulong featureFlags = 0;
        byte[]? shaderHash = null;

        for (int i = 0; i < chunkCount; i++)
        {
            uint offset = ReadUInt(data, 32 + i * 4);
            if (offset < 32 + chunkCount * 4 || offset > (uint)data.Length - 8)
            {
                throw new InvalidDataException($"Invalid DXIL chunk offset {offset}.");
            }

            uint length = ReadUInt(data, (int)offset + 4);
            if (length > (uint)data.Length - offset - 8)
            {
                throw new InvalidDataException($"Invalid DXIL chunk length {length} at offset {offset}.");
            }

            var fourCc = data.Slice((int)offset, 4);
            var payload = data.Slice((int)offset + 8, (int)length);

            if (fourCc.SequenceEqual("DXIL"u8))
            {
                dxilChunk = payload;
            }
            else if (fourCc.SequenceEqual("ISGN"u8))
            {
                inputs = ParseSignature(payload, entrySize: 24, hasStream: false);
            }
            else if (fourCc.SequenceEqual("ISG1"u8))
            {
                inputs = ParseSignature(payload, entrySize: 32, hasStream: true);
            }
            else if (fourCc.SequenceEqual("OSGN"u8))
            {
                outputs = ParseSignature(payload, entrySize: 24, hasStream: false);
            }
            else if (fourCc.SequenceEqual("OSG5"u8))
            {
                outputs = ParseSignature(payload, entrySize: 28, hasStream: true);
            }
            else if (fourCc.SequenceEqual("OSG1"u8))
            {
                outputs = ParseSignature(payload, entrySize: 32, hasStream: true);
            }
            else if (fourCc.SequenceEqual("PCSG"u8))
            {
                patchConstants = ParseSignature(payload, entrySize: 24, hasStream: false);
            }
            else if (fourCc.SequenceEqual("PSG1"u8))
            {
                patchConstants = ParseSignature(payload, entrySize: 32, hasStream: true);
            }
            else if (fourCc.SequenceEqual("PSV0"u8))
            {
                psv = ParsePsv0(payload);
            }
            else if (fourCc.SequenceEqual("SFI0"u8) && payload.Length >= 8)
            {
                featureFlags = BinaryPrimitives.ReadUInt64LittleEndian(payload);
            }
            else if (fourCc.SequenceEqual("HASH"u8) && payload.Length >= 20)
            {
                shaderHash = payload.Slice(4, 16).ToArray();
            }
            else if (fourCc.SequenceEqual("RDEF"u8))
            {
                rdef = TryParseRdef(payload);
            }
            else if (fourCc.SequenceEqual("STAT"u8))
            {
                stat = TryParseStat(payload);
            }
        }

        if (dxilChunk.IsEmpty)
        {
            throw new InvalidDataException("DXIL container does not contain a 'DXIL' program chunk.");
        }

        if (!TryParseProgramHeader(dxilChunk, out var header, out string? error))
        {
            throw new InvalidDataException(error ?? "Malformed DXIL program header.");
        }

        if (header.ShaderModelMajor != 6 || header.ShaderModelMinor > 8)
        {
            throw new NotSupportedException($"Unsupported DXIL shader model {header.ShaderModelMajor}.{header.ShaderModelMinor} (supported: 6.0-6.8).");
        }

        ulong bitcodeStartU = 8UL + header.BitcodeOffset;
        ulong bitcodeSizeU = header.BitcodeSize;
        if (bitcodeStartU < (ulong)MinDxilProgramHeaderBytes
            || bitcodeSizeU < 4UL
            || bitcodeStartU > (ulong)dxilChunk.Length
            || bitcodeSizeU > (ulong)dxilChunk.Length - bitcodeStartU)
        {
            throw new InvalidDataException($"DXIL bitcode slice [{bitcodeStartU}..{bitcodeStartU + bitcodeSizeU}) exceeds DXIL chunk length {dxilChunk.Length}.");
        }
        int bitcodeStart = (int)bitcodeStartU;
        int bitcodeSize = (int)bitcodeSizeU;

        var bitcodeSpan = dxilChunk.Slice(bitcodeStart, bitcodeSize);
        uint bcMagic = ReadUInt(bitcodeSpan, 0);
        if (bcMagic != LlvmBitcodeMagic && bcMagic != LlvmBitcodeWrapperMagic)
        {
            throw new InvalidDataException($"Invalid DXIL LLVM bitcode magic 0x{bcMagic:X8}.");
        }

        return new DxilContainer(
            header,
            bitcodeSpan.ToArray(),
            inputs,
            outputs,
            patchConstants,
            psv,
            rdef,
            stat,
            featureFlags,
            shaderHash);
    }

    private static bool TryLocateDxilChunk(ReadOnlySpan<byte> containerBytes, out ReadOnlySpan<byte> dxilPayload)
    {
        dxilPayload = default;
        if (containerBytes.Length < 32 || !containerBytes[..4].SequenceEqual("DXBC"u8))
        {
            return false;
        }
        uint totalSize = ReadUInt(containerBytes, 24);
        if (totalSize < 32 || totalSize > (uint)containerBytes.Length)
        {
            return false;
        }
        var data = containerBytes[..(int)totalSize];
        uint chunkCount = ReadUInt(data, 28);
        if (chunkCount == 0 || 32UL + (ulong)chunkCount * 4UL > (ulong)data.Length)
        {
            return false;
        }
        for (int i = 0; i < chunkCount; i++)
        {
            uint offset = ReadUInt(data, 32 + i * 4);
            if (offset < 32UL + (ulong)chunkCount * 4UL || offset > (uint)data.Length - 8)
            {
                return false;
            }
            uint length = ReadUInt(data, (int)offset + 4);
            if (length > (uint)data.Length - offset - 8)
            {
                return false;
            }
            if (data.Slice((int)offset, 4).SequenceEqual("DXIL"u8))
            {
                dxilPayload = data.Slice((int)offset + 8, (int)length);
                return true;
            }
        }
        return false;
    }

    private static bool TryParseProgramHeader(ReadOnlySpan<byte> dxilPayload, out DxilProgramHeader header, out string? error)
    {
        header = default;
        error = null;
        if (dxilPayload.Length < MinDxilProgramHeaderBytes)
        {
            error = $"Truncated DXIL program header ({dxilPayload.Length} bytes; minimum {MinDxilProgramHeaderBytes}).";
            return false;
        }

        uint programVersion = ReadUInt(dxilPayload, 0);
        uint sizeInUInts = ReadUInt(dxilPayload, 4);
        uint dxilMagic = ReadUInt(dxilPayload, 8);
        uint dxilVersion = ReadUInt(dxilPayload, 12);
        uint bitcodeOffset = ReadUInt(dxilPayload, 16);
        uint bitcodeSize = ReadUInt(dxilPayload, 20);

        if (dxilMagic != DxilMagicFourCc)
        {
            error = $"Invalid DXIL bitcode header magic 0x{dxilMagic:X8} (expected 0x{DxilMagicFourCc:X8}).";
            return false;
        }
        if (sizeInUInts == 0 || (ulong)sizeInUInts * 4 > (ulong)dxilPayload.Length)
        {
            error = $"DXIL program header size {sizeInUInts} words exceeds chunk length {dxilPayload.Length}.";
            return false;
        }

        ulong bitcodeEnd = 8UL + bitcodeOffset + bitcodeSize;
        if (bitcodeOffset < 16 || bitcodeSize < 4 || bitcodeEnd > (ulong)dxilPayload.Length)
        {
            error = $"Invalid DXIL bitcode bounds (offset={bitcodeOffset}, size={bitcodeSize}, chunk={dxilPayload.Length}).";
            return false;
        }

        var kind = (DxilShaderKind)(programVersion >> 16);
        int major = (int)((programVersion >> 4) & 0xFu);
        int minor = (int)(programVersion & 0xFu);
        int dxilMajor = (int)((dxilVersion >> 8) & 0xFFu);
        int dxilMinor = (int)(dxilVersion & 0xFFu);

        header = new DxilProgramHeader(kind, major, minor, sizeInUInts, dxilMajor, dxilMinor, bitcodeOffset, bitcodeSize);
        return true;
    }

    private static List<DxbcSignatureElement> ParseSignature(ReadOnlySpan<byte> payload, int entrySize, bool hasStream)
    {
        if (payload.Length < 8)
        {
            throw new InvalidDataException("Truncated DXIL signature chunk.");
        }

        uint count = ReadUInt(payload, 0);
        if (8UL + (ulong)count * (uint)entrySize > (ulong)payload.Length)
        {
            throw new InvalidDataException($"Invalid DXIL signature element count {count}.");
        }

        var result = new List<DxbcSignatureElement>((int)count);
        int fieldShift = hasStream ? 4 : 0;
        for (int i = 0; i < count; i++)
        {
            int start = 8 + i * entrySize;
            uint stream = hasStream ? ReadUInt(payload, start) : 0;
            uint nameOffset = ReadUInt(payload, start + fieldShift);
            uint semanticIndex = ReadUInt(payload, start + fieldShift + 4);
            var systemValue = (DxbcSystemValue)ReadUInt(payload, start + fieldShift + 8);
            var compType = (DxbcComponentType)ReadUInt(payload, start + fieldShift + 12);
            uint register = ReadUInt(payload, start + fieldShift + 16);
            byte mask = payload[start + fieldShift + 20];
            byte rwMask = payload[start + fieldShift + 21];

            string semantic = ReadNullTerminatedAscii(payload, (int)nameOffset);
            result.Add(new DxbcSignatureElement(semantic, semanticIndex, systemValue, compType, register, mask, rwMask, stream));
        }

        return result;
    }

    private static DxilPsvInfo ParsePsv0(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 28)
        {
            throw new InvalidDataException($"Truncated PSV0 chunk ({payload.Length} bytes).");
        }

        uint runtimeInfoSize = ReadUInt(payload, 0);
        if (runtimeInfoSize < 24 || (ulong)runtimeInfoSize > (ulong)payload.Length - 4UL)
        {
            throw new InvalidDataException($"Invalid PSV0 runtime info size {runtimeInfoSize}.");
        }

        // PSVRuntimeInfo0 (24 bytes at payload[4..28]):
        //   0..15: union stage info (16 bytes)
        //   16..19: MinimumExpectedWaveLaneCount
        //   20..23: MaximumExpectedWaveLaneCount
        int rt = 4;
        uint info0 = ReadUInt(payload, rt + 0);
        uint info1 = ReadUInt(payload, rt + 4);
        uint info2 = ReadUInt(payload, rt + 8);
        uint minWave = ReadUInt(payload, rt + 16);
        uint maxWave = ReadUInt(payload, rt + 20);

        byte shaderStage = 0;
        bool usesViewId = false;
        uint sigIn = 0, sigOut = 0, sigPatch = 0;
        uint threadsX = 0, threadsY = 0, threadsZ = 0;
        bool outPosPresent = false, depthOut = false;
        uint entryFuncNameOffset = 0;

        if (runtimeInfoSize >= 36)
        {
            // PSVRuntimeInfo1 adds 12 bytes at rt+24..rt+36:
            //   24: ShaderStage (byte)
            //   25: UsesViewID (byte)
            //   26..27: MaxVertexCount / SigInputVectors etc.
            //   28: SigInputElements (byte)
            //   29: SigOutputElements (byte)
            //   30: SigPatchConstOrPrimElements (byte)
            //   31: SigInputVectors (byte)
            shaderStage = payload[rt + 24];
            usesViewId = payload[rt + 25] != 0;
            sigIn = payload[rt + 28];
            sigOut = payload[rt + 29];
            sigPatch = payload[rt + 30];

            // Vertex (1): OutputPositionPresent is byte 0 of union; Pixel (0): DepthOutput is byte 0 of union.
            if (shaderStage == (byte)DxilShaderKind.Vertex)
            {
                outPosPresent = (info0 & 0xFFu) != 0;
            }
            else if (shaderStage == (byte)DxilShaderKind.Pixel)
            {
                depthOut = (info0 & 0xFFu) != 0;
            }
            else if ((shaderStage == (byte)DxilShaderKind.Compute
                    || shaderStage == (byte)DxilShaderKind.Mesh
                    || shaderStage == (byte)DxilShaderKind.Amplification)
                && runtimeInfoSize >= 48)
            {
                // PSVRuntimeInfo2 (offset 36..48): NumThreadsX, NumThreadsY, NumThreadsZ
                threadsX = ReadUInt(payload, rt + 36);
                threadsY = ReadUInt(payload, rt + 40);
                threadsZ = ReadUInt(payload, rt + 44);
            }
            else if (shaderStage == (byte)DxilShaderKind.Compute && runtimeInfoSize >= 40)
            {
                threadsX = info0;
                threadsY = info1;
                threadsZ = info2;
            }
        }
        if (runtimeInfoSize >= 52)
        {
            // PSVRuntimeInfo3 adds EntryFunctionName string-table offset at rt+48
            entryFuncNameOffset = ReadUInt(payload, rt + 48);
        }

        int cursor = (int)(4 + runtimeInfoSize);
        var resources = new List<DxilPsvResourceBinding>();
        if (cursor + 4 <= payload.Length)
        {
            uint resourceCount = ReadUInt(payload, cursor);
            cursor += 4;
            if (resourceCount > 0)
            {
                if (cursor + 4 > payload.Length)
                {
                    throw new InvalidDataException("Truncated PSV0 resource bind info size.");
                }
                uint bindInfoSize = ReadUInt(payload, cursor);
                cursor += 4;
                if (bindInfoSize < 16 || (ulong)cursor + (ulong)resourceCount * bindInfoSize > (ulong)payload.Length)
                {
                    throw new InvalidDataException($"Invalid PSV0 resource binding table (count={resourceCount}, elemSize={bindInfoSize}).");
                }
                for (uint i = 0; i < resourceCount; i++)
                {
                    int entry = cursor + (int)(i * bindInfoSize);
                    uint resType = ReadUInt(payload, entry + 0);
                    uint space = ReadUInt(payload, entry + 4);
                    uint lower = ReadUInt(payload, entry + 8);
                    uint upper = ReadUInt(payload, entry + 12);
                    uint resKind = bindInfoSize >= 24 ? ReadUInt(payload, entry + 16) : 0;
                    uint resFlags = bindInfoSize >= 24 ? ReadUInt(payload, entry + 20) : 0;
                    resources.Add(new DxilPsvResourceBinding(resType, space, lower, upper, resKind, resFlags));
                }
                cursor += (int)(resourceCount * bindInfoSize);
            }
        }

        string? entryFunctionName = null;
        if (runtimeInfoSize >= 36 && cursor + 4 <= payload.Length)
        {
            uint stringTableSize = ReadUInt(payload, cursor);
            cursor += 4;
            if (stringTableSize > 0 && (ulong)cursor + (ulong)stringTableSize <= (ulong)payload.Length)
            {
                var stringTable = payload.Slice(cursor, (int)stringTableSize);
                if (entryFuncNameOffset > 0 && entryFuncNameOffset < stringTableSize)
                {
                    entryFunctionName = TryReadNullTerminatedAscii(stringTable, (int)entryFuncNameOffset);
                }
            }
        }

        return new DxilPsvInfo(
            runtimeInfoSize,
            shaderStage,
            sigIn,
            sigOut,
            sigPatch,
            usesViewId,
            threadsX,
            threadsY,
            threadsZ,
            outPosPresent,
            depthOut,
            minWave,
            maxWave,
            entryFunctionName,
            resources);
    }

    private static DxilRdefInfo? TryParseRdef(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < 28)
        {
            return null;
        }

        uint cbCount = ReadUInt(payload, 0);
        uint cbOffset = ReadUInt(payload, 4);
        uint rbCount = ReadUInt(payload, 8);
        uint rbOffset = ReadUInt(payload, 12);
        uint targetVersion = ReadUInt(payload, 16);
        int major = (int)((targetVersion >> 8) & 0xFFu);
        int minor = (int)(targetVersion & 0xFFu);
        uint creatorOffset = ReadUInt(payload, 24);
        string creator = TryReadNullTerminatedAscii(payload, (int)creatorOffset) ?? string.Empty;

        bool isRd11 = payload.Length >= 60 && payload.Slice(28, 4).SequenceEqual("RD11"u8);
        int rbEntrySize = isRd11 ? 40 : 32;

        var cbs = new List<DxilRdefConstantBuffer>();
        if (cbCount <= 4096 && cbOffset + (ulong)cbCount * 24 <= (ulong)payload.Length)
        {
            for (uint i = 0; i < cbCount; i++)
            {
                int entry = (int)(cbOffset + i * 24);
                string name = TryReadNullTerminatedAscii(payload, (int)ReadUInt(payload, entry)) ?? $"cb{i}";
                uint varCount = ReadUInt(payload, entry + 4);
                uint varOffset = ReadUInt(payload, entry + 8);
                uint rawCbSize = ReadUInt(payload, entry + 12);
                int cbSize = rawCbSize <= int.MaxValue ? (int)rawCbSize : throw new InvalidDataException($"Invalid DXIL RDEF constant buffer size {rawCbSize}.");
                var fields = new List<DxilCBufferField>();
                int varEntrySize = isRd11 ? 40 : 24;
                if (varCount <= 4096 && varOffset + (ulong)varCount * (uint)varEntrySize <= (ulong)payload.Length)
                {
                    for (uint v = 0; v < varCount; v++)
                    {
                        int vPos = (int)(varOffset + v * (uint)varEntrySize);
                        string varName = TryReadNullTerminatedAscii(payload, (int)ReadUInt(payload, vPos)) ?? $"var_{v}";
                        uint rawStartOffset = ReadUInt(payload, vPos + 4);
                        uint rawVarSize = ReadUInt(payload, vPos + 8);
                        if (rawStartOffset > int.MaxValue || rawVarSize > int.MaxValue)
                        {
                            throw new InvalidDataException($"Invalid DXIL RDEF variable range (offset={rawStartOffset}, size={rawVarSize}).");
                        }
                        int startOffset = (int)rawStartOffset;
                        int varSize = (int)rawVarSize;
                        uint typeOffset = ReadUInt(payload, vPos + 16);
                        int rows = 1, cols = 4, arraySize = 1, paramType = 0;
                        bool isMatrix = false;
                        if ((ulong)typeOffset + 16UL <= (ulong)payload.Length)
                        {
                            ushort varClass = BinaryPrimitives.ReadUInt16LittleEndian(payload[(int)typeOffset..]);
                            ushort varType = BinaryPrimitives.ReadUInt16LittleEndian(payload[((int)typeOffset + 2)..]);
                            rows = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(payload[((int)typeOffset + 4)..]));
                            cols = Math.Max(1, (int)BinaryPrimitives.ReadUInt16LittleEndian(payload[((int)typeOffset + 6)..]));
                            int elements = BinaryPrimitives.ReadUInt16LittleEndian(payload[((int)typeOffset + 8)..]);
                            arraySize = elements > 0 ? elements : 1;
                            isMatrix = varClass is 2 or 3; // matrix_rows / matrix_columns
                            paramType = varType switch
                            {
                                1 => 2, // bool -> int
                                2 => 2, // int
                                19 => 2, // uint
                                _ => 0 // float
                            };
                        }
                        fields.Add(new DxilCBufferField(varName, startOffset, varSize, rows, cols, isMatrix, arraySize, paramType));
                    }
                }
                cbs.Add(new DxilRdefConstantBuffer(name, cbSize, fields));
            }
        }

        var bindings = new List<DxilRdefResourceBinding>();
        if (rbCount <= 4096 && rbOffset + (ulong)rbCount * (uint)rbEntrySize <= (ulong)payload.Length)
        {
            for (uint i = 0; i < rbCount; i++)
            {
                int pos = (int)(rbOffset + i * (uint)rbEntrySize);
                string name = TryReadNullTerminatedAscii(payload, (int)ReadUInt(payload, pos)) ?? string.Empty;
                uint inputType = ReadUInt(payload, pos + 4);
                uint retType = ReadUInt(payload, pos + 8);
                uint dim = ReadUInt(payload, pos + 12);
                uint numSamples = ReadUInt(payload, pos + 16);
                uint bindPoint = ReadUInt(payload, pos + 20);
                uint bindCount = ReadUInt(payload, pos + 24);
                uint flags = ReadUInt(payload, pos + 28);
                uint space = isRd11 ? ReadUInt(payload, pos + 32) : 0;
                uint rangeId = isRd11 ? ReadUInt(payload, pos + 36) : i;
                bindings.Add(new DxilRdefResourceBinding(name, inputType, retType, dim, numSamples, bindPoint, bindCount, flags, space, rangeId));
            }
        }

        return new DxilRdefInfo(major, minor, creator, cbs, bindings);
    }

    private static DxilStatInfo? TryParseStat(ReadOnlySpan<byte> payload)
    {
        // STAT in DXIL can be either a classic 116+ byte DXBC STAT struct OR a nested DXIL program header (DXIL reflection stats).
        if (payload.Length < 116)
        {
            return null;
        }
        // Check if payload starts with a nested DXIL program header (magic "DXIL" at offset 8).
        if (ReadUInt(payload, 8) == DxilMagicFourCc)
        {
            return null;
        }
        return new DxilStatInfo(
            InstructionCount: ReadUInt(payload, 0),
            TempRegisterCount: ReadUInt(payload, 4),
            DefCount: ReadUInt(payload, 8),
            DclCount: ReadUInt(payload, 12),
            FloatInstructionCount: ReadUInt(payload, 16),
            IntInstructionCount: ReadUInt(payload, 20),
            UintInstructionCount: ReadUInt(payload, 24),
            StaticFlowControlCount: ReadUInt(payload, 28),
            DynamicFlowControlCount: ReadUInt(payload, 32),
            TextureNormalInstructions: ReadUInt(payload, 44),
            TextureLoadInstructions: ReadUInt(payload, 48),
            TextureCompInstructions: ReadUInt(payload, 52),
            TextureBiasInstructions: ReadUInt(payload, 56),
            TextureGradientInstructions: ReadUInt(payload, 60));
    }

    private static string ReadNullTerminatedAscii(ReadOnlySpan<byte> data, int offset) =>
        TryReadNullTerminatedAscii(data, offset)
        ?? throw new InvalidDataException($"Invalid DXIL string offset {offset}.");

    private static string? TryReadNullTerminatedAscii(ReadOnlySpan<byte> data, int offset)
    {
        if ((uint)offset >= (uint)data.Length)
        {
            return null;
        }
        var slice = data[offset..];
        int end = slice.IndexOf((byte)0);
        if (end < 0 || end > 1024)
        {
            return null;
        }
        return Encoding.ASCII.GetString(slice[..end]);
    }

    private static uint ReadUInt(ReadOnlySpan<byte> data, int offset) =>
        data.Length >= 4 && (uint)offset <= (uint)(data.Length - 4)
            ? BinaryPrimitives.ReadUInt32LittleEndian(data[offset..])
            : throw new EndOfStreamException("Truncated DXIL container data.");
}
